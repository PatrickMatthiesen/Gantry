using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using Gantry.Core.Model;
using Gantry.Engine;
using NuGet.Versioning;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Gantry.Cli;

internal sealed partial class DiagnosticsRuntime
{
    private static SolutionHost FindHost(string path, SolutionManifest solution, IReadOnlyList<ProjectEntry> projects)
    {
        var directory = Directory.Exists(path) ? path : Path.GetDirectoryName(path)!;
        if (solution.Host is { } declared)
            return Describe(Path.GetFullPath(declared, directory));

        var declaredProjects = projects.Where(project => IsExtension(project.FullPath, ".csproj")).ToArray();
        var paths = declaredProjects.Select(project => project.FullPath).Where(File.Exists)
            .Where(project => !CommandRuntime.DeclaresHomelabRegistry(project))
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .ToArray();
        if (paths.Length > 1)
            return new(directory, new("HOST_AMBIGUOUS", "error",
                "Multiple project hosts were discovered. Declare the intended host in the solution manifest."));
        if (paths.Length == 1)
            return Describe(paths[0]);

        var file = Path.Combine(directory, "gantry.cs");
        if (declaredProjects.Length == 0 && File.Exists(file))
            return Describe(file);
        if (declaredProjects.Any(project => !File.Exists(project.FullPath)))
            return new(directory, new("HOST_MISSING", "error", "A declared project file does not exist."));

        return new(directory, new("HOST_UNDECLARED", "info", "No solution host was declared or discovered."));

        SolutionHost Describe(string host)
        {
            if (!IsExtension(host, ".cs") && !IsExtension(host, ".csproj"))
                return new(directory, new("HOST_INVALID", "error", "The host must be a .cs or .csproj file."));
            if (!File.Exists(host))
                return new(directory, new("HOST_MISSING", "error", "The declared host file does not exist."));
            return new(Path.GetDirectoryName(host)!, new("HOST_FOUND", "ok", "The host file exists.", Source: host));
        }

        static bool IsExtension(string path, string extension) =>
            string.Equals(Path.GetExtension(path), extension, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<DiagnosticsCheck> CheckSdkAsync(string directory, CancellationToken cancellationToken)
    {
        var configuredHost = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        var startInfo = new ProcessStartInfo(string.IsNullOrEmpty(configuredHost) ? "dotnet" : configuredHost)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("--version");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using var process = Process.Start(startInfo);
            if (process is null)
                return Unavailable();

            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
                await Task.WhenAll(stdout, stderr);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (Exception exception) when (exception is InvalidOperationException or Win32Exception) { }
                throw;
            }

            if (process.ExitCode != 0 || !NuGetVersion.TryParse(stdout.Result.Trim(), out var version))
                return Unavailable();
            return version.Major >= 11
                ? new("SDK_OK", "ok", $".NET SDK {version.ToNormalizedString()} is available for this solution.")
                : new("SDK_VERSION", "error", "The selected .NET SDK is older than .NET 11. Check global.json and installed SDKs.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new("SDK_TIMEOUT", "error", "The local .NET SDK version check timed out.");
        }
        catch (Exception exception) when (exception is Win32Exception or IOException or UnauthorizedAccessException)
        {
            return Unavailable();
        }

        static DiagnosticsCheck Unavailable() => new("SDK_UNAVAILABLE", "error",
            "Could not select a .NET SDK. Check PATH, DOTNET_HOST_PATH and global.json.");
    }

    private sealed record SolutionHost(string Directory, DiagnosticsCheck Check);
}

internal sealed class SshPrerequisites
{
    private readonly Dictionary<string, bool> _readableKeys = new(StringComparer.Ordinal);

    public IReadOnlyList<DiagnosticsCheck> Check(InventoryConnection connection, bool checkCredentials = true)
    {
        var target = connection.Target;
        var proxy = target.ResolvedProxy;
        var checks = new List<DiagnosticsCheck>();
        if (proxy is null && connection.ProxyId is not null)
        {
            Error("SSH_PROXY_UNKNOWN", "The target selects an SSH proxy that has no definition.");
            return checks;
        }

        if (proxy is not null)
        {
            if (string.IsNullOrWhiteSpace(proxy.Host) || proxy.Port is < 1 or > 65535 ||
                proxy.ConnectTimeoutSeconds <= 0 ||
                (proxy.Kind == SshProxyKind.PamProxy && proxy.Preset == PamProxyPreset.Custom &&
                 PamUsernameFormatter.ValidateTemplate(proxy.UsernameTemplate ?? "").Count > 0))
            {
                Error("SSH_PROXY_INVALID", "Check the SSH proxy host, port, timeout and PAM username template.");
            }

            if (checkCredentials)
            {
                CheckPin(proxy.HostKeySha256, "proxy");
                CheckIdentity(proxy.ResolveIdentityKeyPath(), "proxy");
            }
        }

        if (!checkCredentials)
            return checks;

        if (proxy?.Kind != SshProxyKind.PamProxy)
        {
            CheckPin(connection.TargetPin, "target");
            CheckIdentity(null, "target");
        }

        if (checks.Count == 0)
            checks.Add(connection.Check("SSH_LOCAL_OK", "ok", "The default SSH identity and host key pin prerequisites are available."));
        return checks;

        void Error(string code, string message) => checks.Add(connection.Check(code, "error", message));

        void CheckPin(string? pin, string endpoint)
        {
            if (string.IsNullOrWhiteSpace(pin))
                Error("SSH_HOST_KEY_REQUIRED", $"Configure a verified SHA-256 host key pin for the {endpoint}.");
            else if (!ValidPin(pin))
                Error("SSH_HOST_KEY_INVALID", $"The {endpoint} host key pin is not a SHA-256 fingerprint.");
        }

        void CheckIdentity(string? configuredPath, string endpoint)
        {
            var path = IdentityPath(configuredPath);
            if (path is null)
            {
                Error("SSH_IDENTITY_REQUIRED", $"Configure a private key for the {endpoint}.");
                return;
            }

            if (!_readableKeys.TryGetValue(path, out var readable))
            {
                readable = CanLoadIdentity(path);
                _readableKeys.Add(path, readable);
            }

            if (!readable)
                Error("SSH_IDENTITY_UNREADABLE", $"The {endpoint} private key must be readable by default SSH without a passphrase.");
        }
    }

    private static bool ValidPin(string pin)
    {
        // SSH.NET represents SHA-256 fingerprints as unpadded Base64.
        if (pin.StartsWith("SHA256:", StringComparison.Ordinal))
            pin = pin[7..];
        var unpadded = pin.TrimEnd('=');
        Span<byte> digest = stackalloc byte[32];
        return unpadded.Length == 43 &&
            Convert.TryFromBase64String(unpadded + "=", digest, out var length) && length == digest.Length &&
            Convert.ToBase64String(digest).TrimEnd('=') == unpadded;
    }

    private static string? IdentityPath(string? configuredPath)
    {
        var path = configuredPath ?? Environment.GetEnvironmentVariable("GANTRY_SSH_PRIVATE_KEY");
        if (!string.IsNullOrWhiteSpace(path))
            return path;

        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        return new[] { "id_ed25519", "id_ecdsa", "id_rsa" }
            .Select(file => Path.Combine(directory, file)).FirstOrDefault(File.Exists);
    }

    private static bool CanLoadIdentity(string path)
    {
        try
        {
            using var identity = new PrivateKeyFile(path);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or
            SshException or CryptographicException or NotSupportedException or FormatException or InvalidOperationException)
        {
            return false;
        }
    }
}
