using System.Buffers;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Gantry.Core.Abstractions;
using Gantry.Core.Model;

namespace Gantry.Secrets.CyberArk;

public sealed class CyberArkSecretProvider : ISecretProvider, IDisposable
{
    private const int MaxResponseBytes = 1024 * 1024;
    private readonly Uri _endpoint;
    private readonly string _appId;
    private readonly TimeSpan _timeout;
    private readonly string? _reason;
    private readonly string? _certificatePath;
    private readonly string? _certificateKeyPath;
    private readonly string? _certificatePassphrase;
    private readonly string? _certificatePassphraseEnv;
    private readonly HttpMessageHandler? _handler;
    private readonly Action<HttpClientHandler>? _configureHandler;
    private bool _disposed;

    public string Id { get; }

    public CyberArkSecretProvider(SecretProviderConfig config) : this(config, null)
    {
    }

    internal CyberArkSecretProvider(SecretProviderConfig config, HttpMessageHandler? handler,
        Action<HttpClientHandler>? configureHandler = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(config.Id);
        if (handler is not null && configureHandler is not null)
            throw new ArgumentException("CyberArk transport test settings are mutually exclusive.");
        Id = config.Id;
        var settings = config.Settings;
        foreach (var name in settings.Keys)
        {
            if (name is not ("appId" or "reason" or "clientCertificatePath" or "clientCertificateKeyPath" or
                "clientCertificatePassphrase" or "clientCertificatePassphraseEnv" or "allowInsecureHttp" or
                "baseUrl" or "timeoutSeconds"))
                throw new ArgumentException("CyberArk CCP contains an unknown setting.");
        }
        _appId = Setting(settings, "appId") ?? throw InvalidSetting("appId");
        _reason = Setting(settings, "reason");
        _certificatePath = Setting(settings, "clientCertificatePath");
        _certificateKeyPath = Setting(settings, "clientCertificateKeyPath");
        _certificatePassphrase = Setting(settings, "clientCertificatePassphrase", allowEmpty: true);
        _certificatePassphraseEnv = Setting(settings, "clientCertificatePassphraseEnv");
        if (_certificatePassphrase is not null && _certificatePassphraseEnv is not null)
            throw new ArgumentException("CyberArk certificate passphrase settings are mutually exclusive.");
        if (_certificatePath is null &&
            (_certificateKeyPath is not null || _certificatePassphrase is not null || _certificatePassphraseEnv is not null))
            throw InvalidSetting("clientCertificatePath");

        var allowInsecureHttp = false;
        if (settings.TryGetValue("allowInsecureHttp", out var insecure))
            allowInsecureHttp = insecure is bool value ? value : throw InvalidSetting("allowInsecureHttp");

        var address = Setting(settings, "baseUrl");
        if (address is null || !Uri.TryCreate(address, UriKind.Absolute, out var baseUri) ||
            baseUri.Host.Length == 0 || baseUri.UserInfo.Length != 0 || !IsAuthorityWithoutUserInfo(address, baseUri) ||
            address.Contains('?') || address.Contains('#') || address.Contains('\\') ||
            address.Any(character => char.IsWhiteSpace(character) || char.IsControl(character)) ||
            (baseUri.Scheme != Uri.UriSchemeHttps &&
                !(allowInsecureHttp && baseUri.Scheme == Uri.UriSchemeHttp && _certificatePath is null)))
            throw InvalidSetting("baseUrl");

        // Append to the configured deployment prefix instead of replacing its path.
        _endpoint = new Uri(baseUri.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/AIMWebService/api/Accounts");
        _timeout = ReadTimeout(settings);
        _handler = handler;
        _configureHandler = configureHandler;
    }

    public async ValueTask<SecretResolveResult> ResolveAsync(string key, string version, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (version != "latest")
            return InvalidConfiguration("CyberArk CCP secrets do not support version selection.");

        Dictionary<string, string> parameters;
        string field;
        try
        {
            (parameters, field) = ParseKey(key);
        }
        catch (ArgumentException)
        {
            return InvalidConfiguration("The CyberArk CCP secret key is invalid.");
        }
        if (_reason is not null)
            parameters.TryAdd("Reason", _reason);
        parameters.Add("AppID", _appId);
        var address = new UriBuilder(_endpoint)
        {
            Query = string.Join("&", parameters.Select(pair =>
                Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value)))
        }.Uri;

        // The host does not dispose its providers. Keep default transport and certificate ownership
        // within each resolution, including the response stream and all failure paths.
        if (!TryLoadCertificate(out var clientCertificate))
            return InvalidConfiguration("CyberArk CCP client certificate could not be loaded.");
        using var certificate = clientCertificate;
        using var client = _handler is null
            ? new HttpClient(CreateHandler(certificate))
            : new HttpClient(_handler, disposeHandler: false);
        client.Timeout = Timeout.InfiniteTimeSpan;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_timeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, address);

        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            if (!response.IsSuccessStatusCode)
                return (int)response.StatusCode switch
                {
                    401 or 403 => new SecretResolveResult.Failure(SecretFailureKind.AccessDenied, "SECRET_ACCESS_DENIED",
                        "CyberArk CCP denied access to the secret."),
                    404 => MissingSecret(),
                    408 or 504 => LookupTimeout(),
                    429 or >= 500 => Unavailable(),
                    _ => new SecretResolveResult.Failure(SecretFailureKind.ProviderError, "SECRET_PROVIDER_ERROR",
                        "CyberArk CCP request failed.")
                };

            var lease = await ReadSecretAsync(response.Content, field, timeout.Token).ConfigureAwait(false);
            if (timeout.IsCancellationRequested)
            {
                lease?.Dispose();
                timeout.Token.ThrowIfCancellationRequested();
            }
            return lease is null ? MissingSecret() : new SecretResolveResult.Ok(lease);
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
        catch (Exception error) when (error is JsonException or IOException or InvalidOperationException)
        {
            return new SecretResolveResult.Failure(SecretFailureKind.ProviderError, "SECRET_PROVIDER_ERROR",
                "CyberArk CCP returned an unreadable secret response.");
        }
    }

    private static SecretResolveResult.Failure InvalidConfiguration(string message) =>
        new(SecretFailureKind.InvalidConfiguration, "SECRET_PROVIDER_CONFIG", message);

    private static SecretResolveResult.Failure MissingSecret() =>
        new(SecretFailureKind.NotFound, "SECRET_NOT_FOUND", "The CyberArk CCP secret or field is missing.");

    private static SecretResolveResult.Failure LookupTimeout() =>
        new(SecretFailureKind.Timeout, "SECRET_LOOKUP_TIMEOUT", "The CyberArk CCP request timed out.");

    private static SecretResolveResult.Failure Unavailable() =>
        new(SecretFailureKind.Unavailable, "SECRET_PROVIDER_UNAVAILABLE", "CyberArk CCP is unavailable.");

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _handler?.Dispose();
    }

    private HttpClientHandler CreateHandler(X509Certificate2? certificate)
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = false };
        try
        {
            if (certificate is not null)
                handler.ClientCertificates.Add(certificate);
            _configureHandler?.Invoke(handler);
            return handler;
        }
        catch
        {
            handler.Dispose();
            throw;
        }
    }

    private static bool IsAuthorityWithoutUserInfo(string address, Uri uri)
    {
        var prefix = uri.Scheme + "://";
        if (!address.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;
        var authority = address.AsSpan(prefix.Length);
        var path = authority.IndexOf('/');
        if (path >= 0)
            authority = authority[..path];
        return !authority.IsEmpty && !authority.Contains('@');
    }

    private bool TryLoadCertificate(out X509Certificate2? certificate)
    {
        certificate = null;
        if (_certificatePath is null)
            return true;

        try
        {
            var passphrase = _certificatePassphrase;
            if (_certificatePassphraseEnv is not null)
                passphrase = Environment.GetEnvironmentVariable(_certificatePassphraseEnv)
                    ?? throw new InvalidOperationException();

            if (_certificateKeyPath is not null ||
                Path.GetExtension(_certificatePath).Equals(".pem", StringComparison.OrdinalIgnoreCase))
            {
                certificate = passphrase is null
                    ? X509Certificate2.CreateFromPemFile(_certificatePath, _certificateKeyPath)
                    : X509Certificate2.CreateFromEncryptedPemFile(_certificatePath, passphrase, _certificateKeyPath);
                if (OperatingSystem.IsWindows())
                {
                    // Schannel needs a private key backed by the Windows key store.
                    using var pemCertificate = certificate;
                    certificate = null;
                    var pkcs12 = pemCertificate.Export(X509ContentType.Pkcs12);
                    try
                    {
                        certificate = X509CertificateLoader.LoadPkcs12(
                            pkcs12, (string?)null, X509KeyStorageFlags.DefaultKeySet);
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(pkcs12);
                    }
                }
            }
            else
            {
                certificate = X509CertificateLoader.LoadPkcs12FromFile(
                    _certificatePath, passphrase, X509KeyStorageFlags.DefaultKeySet);
            }

            if (!certificate.HasPrivateKey)
                throw new InvalidOperationException();
            return true;
        }
        catch (Exception error) when (error is CryptographicException or ArgumentException or IOException or
            UnauthorizedAccessException or InvalidOperationException)
        {
            certificate?.Dispose();
            certificate = null;
            return false;
        }
    }

    private static (Dictionary<string, string> Parameters, string Field) ParseKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            throw InvalidKey();

        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        var slash = key.IndexOf('/');
        var equals = key.IndexOf('=');
        if (!key.StartsWith('?') && slash >= 0 && (equals < 0 || equals > slash))
        {
            if (slash == 0 || slash == key.Length - 1 || key.IndexOf('/', slash + 1) >= 0)
                throw InvalidKey();
            parameters.Add("Safe", key[..slash]);
            parameters.Add("Object", key[(slash + 1)..]);
        }
        else
        {
            var query = key.StartsWith('?') ? key[1..] : key;
            foreach (var part in query.Split('&'))
            {
                var separator = part.IndexOf('=');
                if (separator <= 0)
                    throw InvalidKey();

                var name = Decode(part[..separator]).ToUpperInvariant() switch
                {
                    "SAFE" => "Safe",
                    "FOLDER" => "Folder",
                    "OBJECT" => "Object",
                    "QUERY" => "Query",
                    "REASON" => "Reason",
                    "FIELD" => "field",
                    _ => throw InvalidKey()
                };

                if (!parameters.TryAdd(name, Decode(part[(separator + 1)..])))
                    throw InvalidKey();
            }
        }

        if (parameters.Values.Any(string.IsNullOrWhiteSpace))
            throw InvalidKey();

        var byQuery = parameters.ContainsKey("Query");
        if (byQuery
            ? parameters.ContainsKey("Safe") || parameters.ContainsKey("Folder") || parameters.ContainsKey("Object")
            : !parameters.ContainsKey("Safe") || !parameters.ContainsKey("Object"))
            throw InvalidKey();

        var field = parameters.Remove("field", out var selected) ? selected : "Content";
        return (parameters, field);
    }

    private static string Decode(string value)
    {
        for (var index = 0; index < value.Length; index++)
        {
            if (value[index] != '%')
                continue;
            if (index + 2 >= value.Length || !Uri.IsHexDigit(value[index + 1]) || !Uri.IsHexDigit(value[index + 2]))
                throw InvalidKey();
            index += 2;
        }
        return Uri.UnescapeDataString(value.Replace('+', ' '));
    }

    private static async Task<SecretLease?> ReadSecretAsync(HttpContent content, string field, CancellationToken cancellationToken)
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
                    if (length == MaxResponseBytes)
                    {
                        // Distinguish an exact-limit response from an oversized one.
                        var probe = new byte[1];
                        try
                        {
                            if (await stream.ReadAsync(probe, cancellationToken).ConfigureAwait(false) != 0)
                                throw new InvalidOperationException();
                        }
                        finally
                        {
                            CryptographicOperations.ZeroMemory(probe);
                        }
                        break;
                    }

                    if (length == buffer.Length)
                    {
                        var expanded = ArrayPool<byte>.Shared.Rent(Math.Min(buffer.Length * 2, MaxResponseBytes));
                        buffer.AsSpan(0, length).CopyTo(expanded);
                        ClearAndReturn(buffer);
                        buffer = expanded;
                    }

                    var count = await stream.ReadAsync(
                        buffer.AsMemory(length, Math.Min(buffer.Length, MaxResponseBytes) - length),
                        cancellationToken).ConfigureAwait(false);
                    if (count == 0)
                        break;
                    length += count;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            return ParseSecret(buffer.AsSpan(0, length), field);
        }
        finally
        {
            ClearAndReturn(buffer);
        }
    }

    private static SecretLease? ParseSecret(ReadOnlySpan<byte> json, string field)
    {
        var reader = new Utf8JsonReader(json);
        byte[]? secret = null;
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                throw new JsonException();

            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName)
                    throw new JsonException();

                var matches = reader.ValueTextEquals(field);
                if (!reader.Read())
                    throw new JsonException();

                if (matches)
                {
                    if (secret is not null || reader.TokenType != JsonTokenType.String)
                        throw new JsonException();

                    // Decode the JSON string directly into UTF-8 bytes without a managed secret string.
                    var scratch = ArrayPool<byte>.Shared.Rent(reader.ValueSpan.Length);
                    try
                    {
                        var count = reader.CopyString(scratch.AsSpan());
                        secret = scratch.AsSpan(0, count).ToArray();
                    }
                    finally
                    {
                        ClearAndReturn(scratch);
                    }
                }
                else
                {
                    reader.Skip();
                }
            }

            if (reader.TokenType != JsonTokenType.EndObject || reader.Read())
                throw new JsonException();
            if (secret is null)
                return null;

            var lease = new SecretLease(secret);
            secret = null;
            return lease;
        }
        finally
        {
            if (secret is not null)
                CryptographicOperations.ZeroMemory(secret);
        }
    }

    private static void ClearAndReturn(byte[] buffer)
    {
        CryptographicOperations.ZeroMemory(buffer);
        ArrayPool<byte>.Shared.Return(buffer);
    }

    private static string? Setting(IReadOnlyDictionary<string, object?> settings, string name, bool allowEmpty = false)
    {
        if (!settings.TryGetValue(name, out var value))
            return null;
        return value is string text && (allowEmpty || !string.IsNullOrWhiteSpace(text))
            ? text : throw InvalidSetting(name);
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

    private static ArgumentException InvalidSetting(string name) =>
        new($"CyberArk CCP setting '{name}' is missing or invalid.");

    private static ArgumentException InvalidKey() => new("CyberArk CCP secret key is invalid.");
}
