using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Gantry.Core.Abstractions;
using Gantry.Core.Model;

namespace Gantry.Secrets.Passbolt;

public sealed class PassboltSecretProvider : ISecretProvider
{
    private const int MaxStdoutBytes = 1024 * 1024;
    private const int MaxStderrBytes = 64 * 1024;
    private readonly string _cliPath;
    private readonly string _configPath;
    private readonly TimeSpan _timeout;

    public string Id { get; }

    public PassboltSecretProvider(SecretProviderConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(config.Id);
        Id = config.Id;
        var settings = config.Settings;
        if (settings.Keys.Any(name => name is not ("cliPath" or "configPath" or "timeoutSeconds")))
            throw new ArgumentException("Passbolt contains an unknown setting.");

        _cliPath = ReadPath(settings, "cliPath");
        if (OperatingSystem.IsWindows() && !Path.GetExtension(_cliPath).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw InvalidSetting("cliPath");
        _configPath = ReadPath(settings, "configPath");
        _timeout = ReadTimeout(settings);
    }

    public async ValueTask<SecretResolveResult> ResolveAsync(string key, string version, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (version != "latest")
            return new SecretResolveResult.Failure(SecretFailureKind.InvalidConfiguration, "SECRET_PROVIDER_CONFIG",
                "Passbolt secrets do not support version selection.");
        if (key is not { Length: 36 } || !Guid.TryParseExact(key, "D", out var resource) || resource == Guid.Empty)
            return new SecretResolveResult.Failure(SecretFailureKind.InvalidConfiguration, "SECRET_PROVIDER_CONFIG",
                "A Passbolt secret key must be a resource UUID.");
        if (!File.Exists(_cliPath))
            return new SecretResolveResult.Failure(SecretFailureKind.Unavailable, "PASSBOLT_CLI_MISSING",
                "The configured Passbolt CLI executable is missing or inaccessible.");
        if (!File.Exists(_configPath))
            return new SecretResolveResult.Failure(SecretFailureKind.InvalidConfiguration, "PASSBOLT_CLI_MISSING",
                "The configured Passbolt CLI configuration file is missing or inaccessible.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_timeout);
        using var process = new Process { StartInfo = CreateStartInfo(resource) };
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!process.Start())
                throw new InvalidOperationException();
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or IOException or
                                      ArgumentException or NotSupportedException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new SecretResolveResult.Failure(SecretFailureKind.Unavailable, "SECRET_PROVIDER_UNAVAILABLE",
                "The configured Passbolt CLI could not start.");
        }

        var buffer = ArrayPool<byte>.Shared.Rent(MaxStdoutBytes + 1);
        Task? pending = null;
        try
        {
            process.StandardInput.Close();
            using var standardOutput = process.StandardOutput;
            using var standardError = process.StandardError;
            var stdout = ReadStdoutAsync(standardOutput.BaseStream, buffer, deadline.Token);
            var stderr = DrainStderrAsync(standardError.BaseStream, deadline.Token);
            var exit = process.WaitForExitAsync(deadline.Token);
            pending = Task.WhenAll(stdout, stderr, exit);
            await WaitForProcessAsync([stdout, stderr, exit], deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();

            if (process.ExitCode != 0)
                return new SecretResolveResult.Failure(SecretFailureKind.ProviderError, "SECRET_PROVIDER_ERROR",
                    "Passbolt could not retrieve the password.", "Check the resource UUID, access, and controller key configuration.");

            var length = await stdout.ConfigureAwait(false);
            return ParsePassword(buffer.AsSpan(0, length), deadline.Token);
        }
        catch (Exception) when (deadline.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new SecretResolveResult.Failure(SecretFailureKind.Timeout, "SECRET_LOOKUP_TIMEOUT",
                "Passbolt CLI lookup timed out.");
        }
        catch (Exception error) when (error is IOException or Win32Exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new SecretResolveResult.Failure(SecretFailureKind.Unavailable, "SECRET_PROVIDER_UNAVAILABLE",
                "Passbolt CLI input or output failed.");
        }
        catch (OutputLimitException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new SecretResolveResult.Failure(SecretFailureKind.ProviderError, "SECRET_PROVIDER_ERROR",
                "Passbolt CLI output exceeded its size limit.");
        }
        finally
        {
            Terminate(process);
            // A pipe read can still own the memory when the deadline ends the wait.
            _ = ClearOutputAsync(pending, buffer);
        }
    }

    private ProcessStartInfo CreateStartInfo(Guid resource)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = _cliPath,
            WorkingDirectory = Path.GetDirectoryName(_cliPath)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[] { "get", "resource", "--id", resource.ToString("D"), "--json",
                     "--config", _configPath, "--debug=false" })
            startInfo.ArgumentList.Add(argument);
        return startInfo;
    }

    private static async Task WaitForProcessAsync(List<Task> tasks, CancellationToken cancellationToken)
    {
        while (tasks.Count != 0)
        {
            var completed = await Task.WhenAny(tasks).WaitAsync(cancellationToken).ConfigureAwait(false);
            // Stop immediately if a pipe exceeds its limit while the process remains active.
            await completed.ConfigureAwait(false);
            tasks.Remove(completed);
        }
    }

    private static async Task<int> ReadStdoutAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var length = 0;
        while (true)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(length, MaxStdoutBytes + 1 - length), cancellationToken)
                .ConfigureAwait(false);
            if (count == 0)
                return length;
            length += count;
            if (length > MaxStdoutBytes)
                throw new OutputLimitException();
        }
    }

    private static async Task DrainStderrAsync(Stream stream, CancellationToken cancellationToken)
    {
        var scratch = ArrayPool<byte>.Shared.Rent(4096);
        var length = 0;
        try
        {
            while (true)
            {
                var count = await stream.ReadAsync(scratch.AsMemory(0, Math.Min(4096, MaxStderrBytes + 1 - length)),
                    cancellationToken).ConfigureAwait(false);
                if (count == 0)
                    return;
                length += count;
                if (length > MaxStderrBytes)
                    throw new OutputLimitException();
            }
        }
        finally
        {
            ClearAndReturn(scratch);
        }
    }

    private static SecretResolveResult ParsePassword(ReadOnlySpan<byte> json, CancellationToken cancellationToken)
    {
        var reader = new Utf8JsonReader(json);
        Utf8JsonReader password = default;
        byte[]? scratch = null;
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                throw new JsonException();
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName)
                    throw new JsonException();
                var matches = reader.ValueTextEquals("password"u8);
                if (!reader.Read())
                    throw new JsonException();
                if (!matches)
                {
                    reader.Skip();
                    continue;
                }

                if (password.TokenType == JsonTokenType.String || reader.TokenType != JsonTokenType.String)
                    throw new JsonException();
                password = reader;
            }
            if (reader.TokenType != JsonTokenType.EndObject || reader.Read() || password.ValueSpan.IsEmpty)
                throw new JsonException();

            scratch = ArrayPool<byte>.Shared.Rent(password.ValueSpan.Length);
            var length = password.CopyString(scratch.AsSpan());
            cancellationToken.ThrowIfCancellationRequested();
            return new SecretResolveResult.Ok(new SecretLease(scratch.AsSpan(0, length).ToArray()));
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new SecretResolveResult.Failure(SecretFailureKind.ProviderError, "SECRET_PROVIDER_ERROR",
                "Passbolt CLI returned an unreadable or empty password.");
        }
        finally
        {
            if (scratch is not null)
                ClearAndReturn(scratch);
        }
    }

    private static void Terminate(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or AggregateException)
        {
            // The process may exit while it is being terminated.
        }
    }

    private static async Task ClearOutputAsync(Task? pending, byte[] buffer)
    {
        try
        {
            if (pending is not null)
                await pending.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The caller handles the first failure. Observe any other pipe or exit failure here.
        }
        finally
        {
            ClearAndReturn(buffer);
        }
    }

    private static void ClearAndReturn(byte[] buffer)
    {
        CryptographicOperations.ZeroMemory(buffer);
        ArrayPool<byte>.Shared.Return(buffer);
    }

    private static string ReadPath(IReadOnlyDictionary<string, object?> settings, string name) =>
        settings.GetValueOrDefault(name) is string path &&
        Path.IsPathFullyQualified(path) && !path.Any(char.IsControl)
            ? path
            : throw InvalidSetting(name);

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
        new($"Passbolt setting '{name}' is missing or invalid.");

    private sealed class OutputLimitException : Exception;
}
