using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Gantry.Core.Abstractions;
using Gantry.Core.Model;

namespace Gantry.Transport.WinRm;

/// <summary>The HTTP authentication scheme used over the validated TLS connection.</summary>
public enum WinRmAuthentication
{
    /// <summary>Accept either NTLM or Negotiate challenges. Negotiate can select NTLM or Kerberos.</summary>
    Integrated,
    /// <summary>Accept only a bare NTLM challenge.</summary>
    Ntlm,
    /// <summary>Accept only a Negotiate challenge, which can select NTLM or Kerberos.</summary>
    Negotiate,
    /// <summary>Accept only Basic authentication over validated HTTPS.</summary>
    Basic
}

/// <summary>Direct Windows WinRM transport over HTTPS on port 5986.</summary>
public sealed partial class WinRmTargetTransport : IPreflightTargetTransport
{
    private readonly Func<TargetHost, Uri> _endpoint;
    private readonly Func<TargetHost, Uri, (Func<HttpMessageHandler> CreateHandler, ConnectionBinding? Binding)> _resolveHandler;

    /// <summary>Load the Windows user profile for WinRS shells. Defaults to false.</summary>
    public bool LoadUserProfile { get; init; }

    /// <summary>The selectors run once per root session, and their values remain fixed across child sessions and reboot replacements.</summary>
    public WinRmTargetTransport(Func<TargetHost, Uri> endpoint,
        Func<TargetHost, NetworkCredential> credentials,
        WinRmAuthentication authentication = WinRmAuthentication.Integrated,
        Func<TargetHost, string?>? certificateSha256 = null)
        : this(endpoint, credentials, authentication, certificateSha256, handler => handler)
    {
    }

    internal WinRmTargetTransport(Func<TargetHost, Uri> endpoint,
        Func<TargetHost, NetworkCredential> credentials, WinRmAuthentication authentication,
        Func<TargetHost, string?>? certificateSha256, Func<HttpClientHandler, HttpMessageHandler> wrapHandler)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(wrapHandler);
        if (!Enum.IsDefined(authentication))
            throw new ArgumentOutOfRangeException(nameof(authentication));

        _endpoint = endpoint;
        _resolveHandler = (target, uri) =>
        {
            // Every channel and reboot replacement retains the identity and TLS policy
            // selected when the root session opened. A new root resolves them again.
            var credential = SnapshotCredential(credentials(target), authentication);
            var pin = NormalizeCertificatePin(certificateSha256?.Invoke(target));
            return (() => wrapHandler(CreateHandler(uri, credential, authentication, pin)),
                new ConnectionBinding(uri, credential, authentication, pin));
        };
    }

    internal WinRmTargetTransport(Func<TargetHost, Uri> endpoint, Func<TargetHost, HttpMessageHandler> handler)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(handler);
        _endpoint = endpoint;
        _resolveHandler = (target, _) => (() => handler(target), null);
    }

    private static NetworkCredential SnapshotCredential(NetworkCredential credentials, WinRmAuthentication authentication)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        if (ReferenceEquals(credentials, CredentialCache.DefaultNetworkCredentials))
            throw new ArgumentException("WinRM requires explicit credentials.", nameof(credentials));
        var credential = new NetworkCredential(credentials.UserName, credentials.Password, credentials.Domain);
        if (string.IsNullOrWhiteSpace(credential.UserName))
            throw new ArgumentException("WinRM requires explicit credentials.", nameof(credentials));
        if ((authentication is WinRmAuthentication.Integrated or WinRmAuthentication.Ntlm or WinRmAuthentication.Negotiate) && string.IsNullOrWhiteSpace(credential.Password))
            throw new ArgumentException("WinRM integrated authentication requires an explicit password.", nameof(credentials));
        return credential;
    }

    internal static HttpClientHandler CreateHandler(Uri endpoint, NetworkCredential credentials,
        WinRmAuthentication authentication, string? certificateSha256)
    {
        ValidateEndpoint(endpoint);
        var credential = SnapshotCredential(credentials, authentication);
        var scheme = authentication switch
        {
            WinRmAuthentication.Integrated or WinRmAuthentication.Ntlm => "NTLM",
            WinRmAuthentication.Negotiate => "Negotiate",
            WinRmAuthentication.Basic => "Basic",
            _ => throw new ArgumentOutOfRangeException(nameof(authentication))
        };

        if (OperatingSystem.IsLinux() && (authentication is WinRmAuthentication.Integrated or WinRmAuthentication.Ntlm or WinRmAuthentication.Negotiate))
            AppContext.SetSwitch("System.Net.Security.UseManagedNtlm", true);

        var normalizedPin = NormalizeCertificatePin(certificateSha256);
        var pin = normalizedPin is null ? null : Convert.FromHexString(normalizedPin);

        var cache = new CredentialCache();
        cache.Add(endpoint, scheme, credential);
        // Windows WinRM can advertise Negotiate rather than a bare NTLM challenge.
        // The same credential permits NTLM via SPNEGO. No Basic fallback is enabled.
        if (authentication == WinRmAuthentication.Integrated)
            cache.Add(endpoint, "Negotiate", credential);
        var handler = new HttpClientHandler
        {
            Credentials = new EndpointCredentials(endpoint, cache),
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            PreAuthenticate = false
        };

        if (pin is not null)
            handler.ServerCertificateCustomValidationCallback = (_, certificate, chain, errors) =>
                ValidatePinnedCertificate(certificate, chain, errors, pin);

        return handler;
    }

    private static string? NormalizeCertificatePin(string? certificateSha256)
    {
        if (certificateSha256 is null)
            return null;
        var hex = certificateSha256.Replace(":", "", StringComparison.Ordinal);
        if (hex.Length != 64 || !hex.All(Uri.IsHexDigit))
            throw new ArgumentException("WinRM certificate pin must be a SHA-256 hexadecimal digest.", nameof(certificateSha256));
        return hex.ToUpperInvariant();
    }

    // CredentialCache alone matches URI directory prefixes. Restrict the
    // handler's credentials to the precise configured endpoint.
    private sealed class EndpointCredentials(Uri endpoint, CredentialCache cache) : ICredentials
    {
        public NetworkCredential? GetCredential(Uri uri, string authType) =>
            uri == endpoint ? cache.GetCredential(uri, authType) : null;
    }

    internal static bool ValidatePinnedCertificate(X509Certificate2? certificate, X509Chain? chain,
        SslPolicyErrors errors, ReadOnlySpan<byte> pin)
    {
        if (certificate is null || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != 0)
            return false;

        var now = DateTime.UtcNow;
        if (now < certificate.NotBefore.ToUniversalTime() || now > certificate.NotAfter.ToUniversalTime())
            return false;

        // The explicit pin may replace an unknown trust anchor, but does not waive
        // hostname, validity, usage or other certificate errors.
        if ((errors & SslPolicyErrors.RemoteCertificateChainErrors) != 0 &&
            (chain is null || chain.ChainStatus.Length == 0 || chain.ChainStatus.Any(status =>
                (status.Status & ~(X509ChainStatusFlags.UntrustedRoot | X509ChainStatusFlags.PartialChain)) != 0)))
            return false;

        return CryptographicOperations.FixedTimeEquals(certificate.GetCertHash(HashAlgorithmName.SHA256), pin);
    }

    private static void ValidateEndpoint(Uri? endpoint)
    {
        if (endpoint is null || !endpoint.IsAbsoluteUri || endpoint.Scheme != Uri.UriSchemeHttps ||
            endpoint.Port != 5986 || string.IsNullOrEmpty(endpoint.Host) ||
            endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0)
            throw new NotSupportedException("WinRM requires an HTTPS endpoint on port 5986 without URL credentials, query or fragment.");
    }

    public async ValueTask<ITargetSession> OpenSessionAsync(TargetHost target, CancellationToken cancellationToken = default) =>
        (await OpenSessionCoreAsync(target, cancellationToken).ConfigureAwait(false)).Session;

    private async ValueTask<PreflightTargetSession> OpenSessionCoreAsync(TargetHost target, CancellationToken cancellationToken,
        bool retainConnection = false, IAsyncDisposable? previous = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        cancellationToken.ThrowIfCancellationRequested();
        if (target.Os != TargetOs.Windows || target.ResolvedProxy is not null || !string.IsNullOrEmpty(target.Proxy))
            throw new NotSupportedException("WinRM supports direct Windows targets only.");

        Uri endpoint;
        try { endpoint = _endpoint(target); }
        catch (Exception) { throw new IOException("Could not resolve the WinRM endpoint."); }
        ValidateEndpoint(endpoint);

        Func<HttpMessageHandler> createHandler;
        ConnectionBinding? binding;
        try { (createHandler, binding) = _resolveHandler(target, endpoint); }
        catch (Exception) { throw new IOException("Could not configure WinRM authentication or TLS."); }

        HttpClient CreateClient()
        {
            HttpMessageHandler handler;
            try { handler = createHandler(); }
            catch (Exception) { throw new IOException("Could not configure WinRM authentication or TLS."); }
            return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        }

        // Reboot always opens a new connection using the same resolved settings.
        ValueTask<ITargetSession> ReopenAsync(CancellationToken token) => OpenResolvedSessionAsync(token);

        async ValueTask<ITargetSession> OpenResolvedSessionAsync(CancellationToken token,
            IAsyncDisposable? handoff = null, WinRmPreflightConnection? retain = null)
        {
            token.ThrowIfCancellationRequested();
            var client = handoff is WinRmPreflightConnection winrm ? winrm.Take(this, binding) : null;
            if (handoff is not null)
                await handoff.DisposeAsync().ConfigureAwait(false);

            var session = new WinRmTargetSession(target, endpoint, CreateClient, ReopenAsync,
                rootClient: client, retainRootClient: retain is null ? null : retain.TryRetain)
            {
                LoadUserProfile = LoadUserProfile
            };
            try
            {
                await session.InitializeAsync(token).ConfigureAwait(false);
                return session;
            }
            catch
            {
                await session.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        var connection = retainConnection && binding is not null ? new WinRmPreflightConnection(this, binding) : null;
        var session = await OpenResolvedSessionAsync(cancellationToken, previous, connection).ConfigureAwait(false);
        return new(session, connection);
    }
}
