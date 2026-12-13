using Gantry.Core.Model;
using Xunit;

namespace Gantry.Tests;

// A concurrent fork can inherit the writable script descriptor and cause ETXTBSY on Linux.
[CollectionDefinition(nameof(PassboltCliFixture), DisableParallelization = true)]
public sealed class PassboltCliCollection { }

internal sealed class PassboltCliFixture : IDisposable
{
    internal const string ResourceId = "621cc263-8811-4347-b8f6-dda68770ef03";
    internal const string ProviderId = "controller";
    internal const string PrivateText = "private-passbolt-fixture";
    internal string Root { get; }
    internal string ExecutablePath { get; }
    internal string ConfigPath => ExecutablePath + ".toml";
    internal string InvocationPath => ExecutablePath + ".invoked";

    internal PassboltCliFixture(string? script = null)
    {
        Root = Directory.CreateTempSubdirectory("gantry passbolt ;").FullName;
        ExecutablePath = Path.Combine(Root, OperatingSystem.IsWindows() ? "passbolt.exe" : "passbolt");
        File.WriteAllText(ConfigPath, "# Offline fixture\n");
        if (script is null || OperatingSystem.IsWindows())
            return;

        var main = $$"""
            #!/bin/sh
            set -eu
            test "$#" -eq 8
            test "$1" = get && test "$2" = resource && test "$3" = --id || exit 98
            test "$4" = "{{ResourceId}}" && test "$5" = --json && test "$6" = --config || exit 98
            test "$7" = "$0.toml" && test -f "$7" && test "$8" = --debug=false || exit 98
            if IFS= read -r input; then exit 98; fi
            printf '%s\n' "$$" > "$0.invoked"
            {{script}}
            """;
        File.WriteAllText(ExecutablePath, main.ReplaceLineEndings("\n") + "\n");
        File.SetUnixFileMode(ExecutablePath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    internal SecretProviderConfig Config(params (string Name, object Value)[] overrides)
    {
        var settings = new Dictionary<string, object?>
        {
            ["cliPath"] = ExecutablePath,
            ["configPath"] = ConfigPath
        };
        foreach (var (name, value) in overrides)
            settings[name] = value;
        return new SecretProviderConfig(ProviderId, "passbolt") { Settings = settings };
    }

    internal async Task<int> WaitForInvocationAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            if (File.Exists(InvocationPath) && int.TryParse(await File.ReadAllTextAsync(InvocationPath, deadline.Token), out var pid))
                return pid;
            await Task.Delay(20, deadline.Token);
        }
    }

    public void Dispose() => Directory.Delete(Root, recursive: true);
}

internal sealed class PassboltUnixFactAttribute : FactAttribute
{
    public PassboltUnixFactAttribute()
    {
        if (OperatingSystem.IsWindows())
            Skip = "The offline Passbolt executable fixture uses a POSIX script.";
    }
}

internal sealed class PassboltUnixTheoryAttribute : TheoryAttribute
{
    public PassboltUnixTheoryAttribute()
    {
        if (OperatingSystem.IsWindows())
            Skip = "The offline Passbolt executable fixture uses a POSIX script.";
    }
}
