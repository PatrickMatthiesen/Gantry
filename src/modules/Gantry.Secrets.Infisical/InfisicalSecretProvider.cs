using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Gantry.Core.Abstractions;
using Gantry.Core.Model;

namespace Gantry.Secrets.Infisical;

public sealed class InfisicalSecretProvider : ISecretProvider
{
    private const int MaxResponseBytes = 1024 * 1024;
    private static readonly HttpClient DefaultClient = new(CreateHandler()) { Timeout = Timeout.InfiniteTimeSpan };

    private readonly string _baseUrl;
    private readonly string _clientIdEnv;
    private readonly string _clientSecretEnv;
    private readonly TimeSpan _timeout;
    private readonly HttpClient _client;
    private readonly Func<string, string?> _readEnvironment;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _loginGate = new(1, 1);
    private AccessToken? _accessToken;

    public string Id { get; }

    public InfisicalSecretProvider(SecretProviderConfig config)
        : this(config, DefaultClient, Environment.GetEnvironmentVariable, TimeProvider.System)
    {
    }

    internal InfisicalSecretProvider(SecretProviderConfig config, HttpClient client,
        Func<string, string?> readEnvironment, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(config.Id);
        Id = config.Id;
        var settings = config.Settings;
        if (settings.Keys.Any(name => name is not ("baseUrl" or "clientIdEnv" or "clientSecretEnv" or "timeoutSeconds")))
            throw new ArgumentException("Infisical contains an unknown setting.");

        _baseUrl = ReadBaseUrl(ReadString(settings, "baseUrl", ""));
        _clientIdEnv = ReadEnvironmentName(settings, "clientIdEnv", "INFISICAL_CLIENT_ID");
        _clientSecretEnv = ReadEnvironmentName(settings, "clientSecretEnv", "INFISICAL_CLIENT_SECRET");
        _timeout = ReadTimeout(settings);
        _client = client;
        _readEnvironment = readEnvironment;
        _clock = clock;
    }

    internal static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        MaxResponseDrainSize = 0,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    };

    public async ValueTask<SecretResolveResult> ResolveAsync(string key, string version, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Uri uri;
        int? requestedVersion;
        try
        {
            (uri, requestedVersion) = BuildSecretLookup(key, version);
        }
        catch (ArgumentException)
        {
            return InvalidConfiguration("The Infisical secret key or version is invalid.");
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_timeout);
        try
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var (token, failure) = await GetAccessTokenAsync(deadline.Token).ConfigureAwait(false);
                if (failure is not null)
                    return failure;
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token!.Value);
                using var response = await SendAsync(request, deadline.Token).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    Interlocked.CompareExchange(ref _accessToken, null, token);
                    continue;
                }

                if (response.StatusCode == HttpStatusCode.Forbidden)
                    return AccessDenied();
                if (response.StatusCode == HttpStatusCode.NotFound)
                    return new SecretResolveResult.Failure(SecretFailureKind.NotFound, "SECRET_NOT_FOUND",
                        "The Infisical secret is missing.");
                if (!response.IsSuccessStatusCode)
                    return HttpFailure(response.StatusCode, "Infisical secret lookup failed.");

                return await ReadSecretAsync(response.Content, requestedVersion, deadline.Token).ConfigureAwait(false);
            }

            return AccessDenied();
        }
        catch (Exception) when (deadline.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return LookupTimeout();
        }
        catch (HttpRequestException)
        {
            return Unavailable();
        }
    }

    private async Task<(AccessToken? Token, SecretResolveResult.Failure? Failure)> GetAccessTokenAsync(
        CancellationToken cancellationToken)
    {
        await _loginGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var token = Volatile.Read(ref _accessToken);
            if (token is not null && _clock.GetElapsedTime(token.RequestStart) < token.CacheDuration)
                return (token, null);

            Volatile.Write(ref _accessToken, null);
            var fresh = await LoginAsync(cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _accessToken, fresh.Token);
            return fresh;
        }
        finally
        {
            _loginGate.Release();
        }
    }

    private async Task<(AccessToken? Token, SecretResolveResult.Failure? Failure)> LoginAsync(
        CancellationToken cancellationToken)
    {
        var clientId = _readEnvironment(_clientIdEnv);
        var clientSecret = _readEnvironment(_clientSecretEnv);
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
            return (null, InvalidConfiguration("Infisical Universal Auth credentials are missing from the controller environment."));

        var payload = JsonSerializer.SerializeToUtf8Bytes(new { clientId, clientSecret });
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _baseUrl + "/api/v1/auth/universal-auth/login");
            request.Content = new ByteArrayContent(payload);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            var startedAt = _clock.GetTimestamp();
            using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return (null, new SecretResolveResult.Failure(SecretFailureKind.AccessDenied, "SECRET_ACCESS_DENIED",
                    "Infisical Universal Auth was denied."));
            if (!response.IsSuccessStatusCode)
                return (null, HttpFailure(response.StatusCode, "Infisical Universal Auth failed."));

            try
            {
                return (await ReadBodyAsync(response.Content, json => ParseToken(json, startedAt), cancellationToken)
                    .ConfigureAwait(false), null);
            }
            catch (Exception error) when (IsUnreadableResponse(error))
            {
                cancellationToken.ThrowIfCancellationRequested();
                return (null, ProviderError("Infisical returned an unreadable Universal Auth response."));
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(payload);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (cancellationToken.IsCancellationRequested)
        {
            response.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
        }
        return response;
    }

    private static AccessToken ParseToken(ReadOnlyMemory<byte> json, long startedAt)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var value = root.GetProperty("accessToken").GetString();
        var seconds = root.GetProperty("expiresIn").GetInt32();
        if (string.IsNullOrEmpty(value) || seconds <= 0 ||
            value.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '.' or '_' or '~' or '+' or '/' or '=')))
            throw new JsonException();

        // Refresh a little early, including when a token has a short lifetime.
        return new AccessToken(value, startedAt, TimeSpan.FromSeconds(seconds - Math.Min(30, seconds / 10d)));
    }

    private static async Task<SecretResolveResult> ReadSecretAsync(HttpContent content, int? requestedVersion,
        CancellationToken cancellationToken)
    {
        byte[]? secret;
        try
        {
            secret = await ReadBodyAsync(content, json => ParseSecret(json, requestedVersion), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception error) when (IsUnreadableResponse(error))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ProviderError("Infisical returned an unreadable secret response.");
        }

        if (cancellationToken.IsCancellationRequested)
        {
            if (secret is not null)
                CryptographicOperations.ZeroMemory(secret);
            cancellationToken.ThrowIfCancellationRequested();
        }
        return secret is null ? AccessDenied() : new SecretResolveResult.Ok(new SecretLease(secret));
    }

    private static async Task<T> ReadBodyAsync<T>(HttpContent content, Func<ReadOnlyMemory<byte>, T> parse,
        CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > MaxResponseBytes)
            throw new InvalidOperationException();

        var buffer = ArrayPool<byte>.Shared.Rent(4096);
        var length = 0;
        try
        {
            await using (var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            {
                while (true)
                {
                    if (length == buffer.Length)
                    {
                        var expanded = ArrayPool<byte>.Shared.Rent(Math.Min(buffer.Length * 2, MaxResponseBytes + 1));
                        buffer.AsSpan(0, length).CopyTo(expanded);
                        ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
                        buffer = expanded;
                    }

                    var count = await stream.ReadAsync(
                        buffer.AsMemory(length, Math.Min(buffer.Length, MaxResponseBytes + 1) - length),
                        cancellationToken).ConfigureAwait(false);
                    if (count == 0)
                        break;

                    length += count;
                    if (length > MaxResponseBytes)
                        throw new InvalidOperationException();
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            return parse(buffer.AsMemory(0, length));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static byte[]? ParseSecret(ReadOnlyMemory<byte> json, int? requestedVersion)
    {
        var root = new Utf8JsonReader(json.Span);
        if (!root.Read() || !ReadProperty(ref root, "secret"u8, out var secret) || root.Read())
            throw new JsonException();

        var metadata = secret;
        if (ReadProperty(ref metadata, "secretValueHidden"u8, out var hidden) && hidden.GetBoolean())
            return null;

        metadata = secret;
        if (ReadProperty(ref metadata, "isRedacted"u8, out var redacted) && redacted.GetBoolean())
            return null;

        if (requestedVersion is int expectedVersion)
        {
            metadata = secret;
            if (!ReadProperty(ref metadata, "version"u8, out var version) || version.TokenType != JsonTokenType.Number ||
                !version.TryGetInt32(out var returnedVersion) || returnedVersion != expectedVersion)
                throw new JsonException();
        }

        if (!ReadProperty(ref secret, "secretValue"u8, out var value) || value.TokenType != JsonTokenType.String)
            throw new JsonException();

        // Infisical can redact a historical value to an empty string without returning a flag.
        if (requestedVersion.HasValue && value.ValueSpan.IsEmpty)
            return null;

        // Keep the secret value in the cleared response buffer until copying it into the lease.
        var scratch = ArrayPool<byte>.Shared.Rent(value.ValueSpan.Length);
        try
        {
            var count = value.CopyString(scratch.AsSpan());
            return scratch.AsSpan(0, count).ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch, clearArray: true);
        }
    }

    private static bool ReadProperty(ref Utf8JsonReader reader, ReadOnlySpan<byte> name, out Utf8JsonReader property)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException();

        property = default;
        var found = false;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var matches = reader.ValueTextEquals(name);
            if (!reader.Read())
                throw new JsonException();
            if (matches)
            {
                if (found)
                    throw new JsonException();
                property = reader;
                found = true;
            }
            reader.Skip();
        }

        if (reader.TokenType != JsonTokenType.EndObject)
            throw new JsonException();
        return found;
    }

    private (Uri Uri, int? Version) BuildSecretLookup(string key, string version)
    {
        if (string.IsNullOrWhiteSpace(key))
            throw InvalidKey();

        var parts = key.Split('/');
        if (parts.Length < 3)
            throw InvalidKey();
        for (var index = 0; index < parts.Length; index++)
            parts[index] = DecodeSegment(parts[index]);

        var folder = "/" + string.Join('/', parts[2..^1]);
        var query = $"projectId={Uri.EscapeDataString(parts[0])}&environment={Uri.EscapeDataString(parts[1])}" +
            $"&secretPath={Uri.EscapeDataString(folder)}&includeImports=false&expandSecretReferences=false";
        int? requestedVersion = null;
        if (version != "latest")
        {
            if (!int.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number <= 0)
                throw new ArgumentException("The Infisical secret version must be 'latest' or a positive integer.");
            requestedVersion = number;
            query += "&version=" + number.ToString(CultureInfo.InvariantCulture);
        }

        if (!Uri.TryCreate(_baseUrl + "/api/v4/secrets/" + Uri.EscapeDataString(parts[^1]) + "?" + query,
                UriKind.Absolute, out var uri))
            throw InvalidKey();
        return (uri, requestedVersion);
    }

    private static string DecodeSegment(string segment)
    {
        for (var index = 0; index < segment.Length; index++)
        {
            if (segment[index] != '%')
                continue;
            if (index + 2 >= segment.Length || !Uri.IsHexDigit(segment[index + 1]) || !Uri.IsHexDigit(segment[index + 2]))
                throw InvalidKey();
            index += 2;
        }

        var value = Uri.UnescapeDataString(segment);
        if (value.Length == 0 || value is "." or ".." || char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1]) ||
            value.Any(character => character is '/' or '\\' || char.IsControl(character)))
            throw InvalidKey();
        return value;
    }

    private static string ReadBaseUrl(string address)
    {
        const string prefix = "https://";
        if (!address.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            address.Any(character => char.IsWhiteSpace(character) || char.IsControl(character) || character is '?' or '#' or '\\') ||
            !Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Host.Length == 0 || uri.UserInfo.Length != 0 ||
            address[prefix.Length..].Split('/', 2)[0].Contains('@'))
            throw InvalidSetting("baseUrl");

        return uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }

    private static string ReadEnvironmentName(IReadOnlyDictionary<string, object?> settings, string key, string fallback)
    {
        var name = ReadString(settings, key, fallback);
        if (name.Any(character => char.IsControl(character) || char.IsWhiteSpace(character) || character == '='))
            throw InvalidSetting(key);
        return name;
    }

    private static string ReadString(IReadOnlyDictionary<string, object?> settings, string key, string fallback)
    {
        if (!settings.TryGetValue(key, out var value))
            return fallback;
        return value is string text && !string.IsNullOrWhiteSpace(text) ? text : throw InvalidSetting(key);
    }

    private static TimeSpan ReadTimeout(IReadOnlyDictionary<string, object?> settings)
    {
        if (!settings.TryGetValue("timeoutSeconds", out var value))
            return TimeSpan.FromSeconds(30);

        var seconds = value switch
        {
            byte number => number,
            sbyte number => number,
            short number => number,
            ushort number => number,
            int number => number,
            uint number => number,
            long number => number,
            ulong number => number,
            float number => number,
            double number => number,
            decimal number => (double)number,
            _ => double.NaN
        };
        if (!double.IsFinite(seconds) || seconds <= 0 || seconds > (uint.MaxValue - 1) / 1000d)
            throw InvalidSetting("timeoutSeconds");
        return TimeSpan.FromMilliseconds(Math.Max(1, seconds * 1000));
    }

    private static ArgumentException InvalidKey() => new("The Infisical secret key is invalid.");

    private static ArgumentException InvalidSetting(string key) => new($"Infisical setting '{key}' is missing or invalid.");

    private static bool IsUnreadableResponse(Exception error) =>
        error is JsonException or IOException or InvalidOperationException or ArgumentException or
            KeyNotFoundException or FormatException;

    private static SecretResolveResult.Failure InvalidConfiguration(string message) =>
        new(SecretFailureKind.InvalidConfiguration, "SECRET_PROVIDER_CONFIG", message);

    private static SecretResolveResult.Failure AccessDenied() =>
        new(SecretFailureKind.AccessDenied, "SECRET_ACCESS_DENIED", "Infisical secret access was denied.");

    private static SecretResolveResult.Failure LookupTimeout() =>
        new(SecretFailureKind.Timeout, "SECRET_LOOKUP_TIMEOUT", "The Infisical request timed out.");

    private static SecretResolveResult.Failure Unavailable() =>
        new(SecretFailureKind.Unavailable, "SECRET_PROVIDER_UNAVAILABLE", "Infisical request failed.");

    private static SecretResolveResult.Failure ProviderError(string message) =>
        new(SecretFailureKind.ProviderError, "SECRET_PROVIDER_ERROR", message);

    private static SecretResolveResult.Failure HttpFailure(HttpStatusCode status, string message) =>
        (int)status switch
        {
            408 or 504 => LookupTimeout(),
            429 or >= 500 => Unavailable(),
            _ => ProviderError(message)
        };

    private sealed class AccessToken(string value, long requestStart, TimeSpan cacheDuration)
    {
        public string Value { get; } = value;
        public long RequestStart { get; } = requestStart;
        public TimeSpan CacheDuration { get; } = cacheDuration;
    }
}
