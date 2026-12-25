using System.Buffers;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;

namespace Gantry.Secrets.OpenBao;

public sealed class OpenBaoSecretProvider : ISecretProvider
{
    private const int MaxResponseBytes = 1024 * 1024;
    private readonly string _dataEndpoint;
    private readonly string _tokenEnv;
    private readonly TimeSpan _timeout;
    private readonly HttpMessageHandler? _handler;

    public string Id { get; }

    public OpenBaoSecretProvider(SecretProviderConfig config) : this(config, null)
    {
    }

    // The test caller owns the injected handler.
    internal OpenBaoSecretProvider(SecretProviderConfig config, HttpMessageHandler? handler)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(config.Id);
        Id = config.Id;
        var settings = config.Settings;
        if (settings.Keys.Any(name => name is not ("baseUrl" or "mount" or "tokenEnv" or "timeoutSeconds")))
            throw new ArgumentException("OpenBao contains an unknown setting.");

        var address = ReadString(settings, "baseUrl");
        if (address is null || !address.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            address.IndexOfAny(['?', '#', '\\']) >= 0 || address.Any(IsWhitespaceOrControl) ||
            !Uri.TryCreate(address, UriKind.Absolute, out var baseUri) || baseUri.Host.Length == 0 ||
            address.Split('/', 4)[2] is not { Length: > 0 } authority || authority.Contains('@'))
            throw InvalidSetting("baseUrl");

        var mount = ReadString(settings, "mount");
        if (mount is null || !TryEncodePath(mount, out var encodedMount))
            throw InvalidSetting("mount");
        _dataEndpoint = baseUri.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/v1/" + encodedMount + "/data/";

        _tokenEnv = ReadString(settings, "tokenEnv") ?? "BAO_TOKEN";
        if (!ShellCommand.IsValidEnvironmentName(_tokenEnv))
            throw InvalidSetting("tokenEnv");

        _timeout = TimeSpan.FromSeconds(ReadTimeoutSeconds(settings));
        _handler = handler;
    }

    public async ValueTask<SecretResolveResult> ResolveAsync(string key, string version, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var separator = key?.IndexOf('#') ?? -1;
        if (separator <= 0 || separator == key!.Length - 1 ||
            !TryEncodePath(key[..separator], out var path) || key[(separator + 1)..].Any(IsWhitespaceOrControl))
            return InvalidConfiguration("OpenBao secret keys must use the path#field format.");
        var field = key[(separator + 1)..];

        long? expectedVersion = null;
        var address = _dataEndpoint + path;
        if (version != "latest")
        {
            if (!long.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number <= 0)
                return InvalidConfiguration("OpenBao secret versions must be latest or a positive integer.");
            expectedVersion = number;
            address += "?version=" + number.ToString(CultureInfo.InvariantCulture);
        }
        if (!Uri.TryCreate(address, UriKind.Absolute, out var endpoint))
            return InvalidConfiguration("OpenBao secret request address is invalid.");

        var token = Environment.GetEnvironmentVariable(_tokenEnv);
        if (string.IsNullOrEmpty(token) || token.Any(character => character is < '!' or > '~'))
            return InvalidConfiguration("The OpenBao controller token is missing or invalid.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            request.Headers.Add("X-Vault-Token", token);
            // Gantry does not dispose its providers. Own the production transport for one lookup.
            using var client = _handler is null
                ? new HttpClient(new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    UseCookies = false,
                    ActivityHeadersPropagator = null,
                    MaxResponseDrainSize = 0
                })
                : new HttpClient(_handler, disposeHandler: false);
            client.Timeout = Timeout.InfiniteTimeSpan;
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            if (response.StatusCode == HttpStatusCode.OK)
            {
                var lease = await ReadSecretAsync(response.Content, field, expectedVersion, timeout.Token).ConfigureAwait(false);
                if (timeout.IsCancellationRequested)
                {
                    lease?.Dispose();
                    timeout.Token.ThrowIfCancellationRequested();
                }
                if (lease is not null)
                    return new SecretResolveResult.Ok(lease);
            }

            return (int)response.StatusCode switch
            {
                200 or 404 => new SecretResolveResult.Failure(SecretFailureKind.NotFound, "SECRET_NOT_FOUND",
                    "The OpenBao secret or field is missing."),
                401 or 403 => new SecretResolveResult.Failure(SecretFailureKind.AccessDenied, "SECRET_ACCESS_DENIED",
                    "OpenBao denied the secret request."),
                408 or 504 => LookupTimeout(),
                429 or >= 500 => Unavailable(),
                _ => new SecretResolveResult.Failure(SecretFailureKind.ProviderError, "SECRET_PROVIDER_ERROR",
                    "The OpenBao secret request failed.")
            };
        }
        catch (Exception) when (timeout.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return LookupTimeout();
        }
        catch (HttpRequestException)
        {
            return Unavailable();
        }
        catch (Exception error) when (error is JsonException or IOException or InvalidDataException or InvalidOperationException)
        {
            return new SecretResolveResult.Failure(SecretFailureKind.ProviderError, "SECRET_PROVIDER_ERROR",
                "The OpenBao secret response could not be read.");
        }
    }

    private static SecretResolveResult.Failure InvalidConfiguration(string message) =>
        new(SecretFailureKind.InvalidConfiguration, "SECRET_PROVIDER_CONFIG", message);

    private static SecretResolveResult.Failure LookupTimeout() =>
        new(SecretFailureKind.Timeout, "SECRET_LOOKUP_TIMEOUT", "The OpenBao secret request timed out.");

    private static SecretResolveResult.Failure Unavailable() =>
        new(SecretFailureKind.Unavailable, "SECRET_PROVIDER_UNAVAILABLE", "OpenBao is unavailable.");

    private static async Task<SecretLease?> ReadSecretAsync(HttpContent content, string field, long? expectedVersion,
        CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > MaxResponseBytes)
            throw new InvalidDataException();

        var buffer = ArrayPool<byte>.Shared.Rent(4096);
        var length = 0;
        try
        {
            await using (var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            {
                while (length < MaxResponseBytes)
                {
                    if (length == buffer.Length)
                    {
                        var expanded = ArrayPool<byte>.Shared.Rent(Math.Min(buffer.Length * 2, MaxResponseBytes));
                        buffer.AsSpan(0, length).CopyTo(expanded);
                        ReturnBuffer(buffer);
                        buffer = expanded;
                    }

                    var count = await stream.ReadAsync(
                        buffer.AsMemory(length, Math.Min(buffer.Length, MaxResponseBytes) - length),
                        cancellationToken).ConfigureAwait(false);
                    if (count == 0)
                        break;
                    length += count;
                }

                if (length == MaxResponseBytes)
                {
                    var probe = new byte[1];
                    try
                    {
                        if (await stream.ReadAsync(probe, cancellationToken).ConfigureAwait(false) != 0)
                            throw new InvalidDataException();
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(probe);
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            return ParseSecret(buffer.AsSpan(0, length), field, expectedVersion);
        }
        finally
        {
            ReturnBuffer(buffer);
        }
    }

    private static SecretLease? ParseSecret(ReadOnlySpan<byte> json, string field, long? expectedVersion)
    {
        var root = new Utf8JsonReader(json);
        if (!root.Read() || !TryReadProperty(ref root, "data", out var envelope) || root.Read())
            throw new JsonException();

        var metadata = envelope;
        if (!TryReadProperty(ref envelope, "data", out var data) || data.TokenType == JsonTokenType.Null)
            return null;
        if (!TryReadProperty(ref data, field, out var value) || value.TokenType == JsonTokenType.Null)
            return null;
        if (value.TokenType != JsonTokenType.String)
            throw new JsonException();

        if (expectedVersion is { } expected &&
            (!TryReadProperty(ref metadata, "metadata", out var versionInfo) ||
             !TryReadProperty(ref versionInfo, "version", out var actual) ||
             actual.TokenType != JsonTokenType.Number || !actual.TryGetInt64(out var number) || number != expected))
            throw new JsonException();

        // Decode the JSON string directly into UTF-8 bytes without a managed secret string.
        var scratch = ArrayPool<byte>.Shared.Rent(value.ValueSpan.Length);
        try
        {
            var count = value.CopyString(scratch.AsSpan());
            return new SecretLease(scratch.AsSpan(0, count).ToArray());
        }
        finally
        {
            ReturnBuffer(scratch);
        }
    }

    private static bool TryReadProperty(ref Utf8JsonReader reader, string name, out Utf8JsonReader value)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException();

        var found = false;
        value = default;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var matches = reader.ValueTextEquals(name);
            if (!reader.Read())
                throw new JsonException();
            if (matches)
            {
                if (found)
                    throw new JsonException();
                found = true;
                value = reader;
            }
            reader.Skip();
        }
        if (reader.TokenType != JsonTokenType.EndObject)
            throw new JsonException();
        return found;
    }

    private static void ReturnBuffer(byte[] buffer)
    {
        CryptographicOperations.ZeroMemory(buffer);
        ArrayPool<byte>.Shared.Return(buffer);
    }

    private static bool TryEncodePath(string path, out string encoded)
    {
        var segments = path.Split('/');
        encoded = "";
        if (segments.Any(segment => segment is "" or "." or ".." ||
            segment.IndexOfAny(['\\', '%', '#']) >= 0 || segment.Any(IsWhitespaceOrControl)))
            return false;
        encoded = string.Join('/', segments.Select(Uri.EscapeDataString));
        return true;
    }

    private static bool IsWhitespaceOrControl(char character) =>
        char.IsWhiteSpace(character) || char.IsControl(character);

    private static string? ReadString(IReadOnlyDictionary<string, object?> settings, string name)
    {
        if (!settings.TryGetValue(name, out var value))
            return null;
        return value is string text && !string.IsNullOrWhiteSpace(text) ? text : throw InvalidSetting(name);
    }

    private static int ReadTimeoutSeconds(IReadOnlyDictionary<string, object?> settings)
    {
        if (!settings.TryGetValue("timeoutSeconds", out var value))
            return 30;
        var seconds = value switch
        {
            int number => number,
            long number => number,
            _ => 0
        };
        return seconds is >= 1 and <= 300 ? (int)seconds : throw InvalidSetting("timeoutSeconds");
    }

    private static ArgumentException InvalidSetting(string name) =>
        new($"OpenBao setting '{name}' is missing or invalid.");
}
