using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Modules.Windows;
using Gantry.Testing;
using Gantry.Transport.Ssh;
using Xunit;

namespace Gantry.Tests;

public sealed class WindowsCertificateTests
{
    private const string StepName = "Ensure certificate";
    private const string Kind = "win-certificate";
    private const string LowerThumbprint = "0123456789abcdef0123456789abcdef01234567";
    private const string UpperThumbprint = "0123456789ABCDEF0123456789ABCDEF01234567";

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task PlanAndApplyReconcileDesiredState(bool desired, bool present)
    {
        var cert = new WindowsCertificate(LowerThumbprint, desired)
        {
            SourcePath = desired ? @"C:\Certs\service.cer" : null
        };
        var changed = desired != present;
        var pipeline = Build(cert, new ChangeResult(changed));
        var (probe, mutation) = Commands(pipeline, cert);
        var fixture = Fixture(target => target
            .WithCommandResponse(probe, State(present))
            .WithCommandResponse(mutation, Success("changed")));

        var plan = await fixture.PlanAsync(pipeline);
        plan.AssertSucceeded()
            .AssertStep("windows", StepName, changed ? PlanDisposition.Change : PlanDisposition.NoChange)
            .AssertReconcile("windows", StepName, Kind, changed);
        Assert.Equal(changed
                ? desired ? "Certificate is absent. Import certificate." : "Certificate is present. Remove certificate."
                : present ? "Certificate is present." : "Certificate is absent.",
            Assert.Single(plan.Steps, s => s.Path[^1] == StepName).Summary);

        var apply = await fixture.ApplyAsync(pipeline);
        apply.AssertSucceeded()
            .AssertStep("windows", StepName, changed ? StepOutcome.Changed : StepOutcome.Unchanged)
            .AssertReconcile("windows", StepName, Kind, changed);
        fixture.Target("windows").AssertCommandInvoked(probe, 3);
        fixture.Target("windows").AssertCommandInvoked(mutation, changed ? 1 : 0);
    }

    [Fact]
    public async Task ChangedCertificateIsIdempotentAfterConvergence()
    {
        var cert = new WindowsCertificate(LowerThumbprint) { SourcePath = @"C:\Certs\app.pfx" };
        var pipeline = Build(cert);
        var (probe, mutation) = Commands(pipeline, cert);
        var fixture = Fixture(target => target
            .WithCommandResponses(probe, State(false), State(false), State(true))
            .WithCommandResponse(mutation, Success("changed")));

        (await fixture.AssertIdempotentAsync(pipeline)).AssertReconcile("windows", StepName, Kind, false);
        fixture.Target("windows").AssertCommandInvoked(mutation, 1);
    }

    [Fact]
    public async Task WindowsOnlyProfileAndDefaultNameNormalizesThumbprint()
    {
        var pipeline = PipelineBuilder.Build("cert", graph =>
            graph.EnsureWindowsCertificate(new WindowsCertificate(LowerThumbprint)
            {
                StoreName = WindowsCertificateStoreName.Root,
                SourcePath = @"C:\Certs\root.crt"
            }));
        var node = Assert.IsAssignableFrom<ReconcileNode>(Assert.Single(pipeline.Body));
        Assert.Equal($"Ensure Windows certificate {UpperThumbprint} in LocalMachine\\Root installed", node.Name);
        Assert.True(node.Probe.HasWindows);
        Assert.False(node.Probe.HasLinux);

        var fixture = new PipelineFixture().WithTarget(new TargetHost("linux", "linux", TargetOs.Linux));
        Assert.False((await fixture.PlanAsync(pipeline)).Succeeded);
        Assert.Empty(fixture.Target("linux").Commands);
    }

    [Theory]
    [InlineData(WindowsCertificateStoreName.My, WindowsCertificateStoreLocation.CurrentUser, "My", "CurrentUser")]
    [InlineData(WindowsCertificateStoreName.Root, WindowsCertificateStoreLocation.LocalMachine, "Root", "LocalMachine")]
    [InlineData(WindowsCertificateStoreName.CA, WindowsCertificateStoreLocation.CurrentUser, "CertificateAuthority", "CurrentUser")]
    [InlineData(WindowsCertificateStoreName.TrustedPeople, WindowsCertificateStoreLocation.CurrentUser, "TrustedPeople", "CurrentUser")]
    [InlineData(WindowsCertificateStoreName.TrustedPublisher, WindowsCertificateStoreLocation.CurrentUser, "TrustedPublisher", "CurrentUser")]
    public void ProbeAndRemoveMapStoreNamesCorrectly(WindowsCertificateStoreName storeName,
        WindowsCertificateStoreLocation location, string expectedDotNetEnum, string expectedLocation)
    {
        var cert = new WindowsCertificate(LowerThumbprint, Installed: false)
        {
            StoreName = storeName,
            StoreLocation = location
        };
        var (probe, remove) = Commands(Build(cert), cert);

        Assert.Contains($"[System.Security.Cryptography.X509Certificates.StoreName]::{expectedDotNetEnum}", probe);
        Assert.Contains($"[System.Security.Cryptography.X509Certificates.StoreLocation]::{expectedLocation}", probe);
        Assert.Contains($"$thumbprint = '{UpperThumbprint}'", probe);
        Assert.Contains("FindByThumbprint", probe);
        Assert.Contains("$store.Remove($cert)", remove);
        Assert.Contains($"[System.Security.Cryptography.X509Certificates.StoreName]::{expectedDotNetEnum}", remove);
    }

    [Fact]
    public void RejectsCurrentUserRootStore() =>
        Assert.Throws<ArgumentException>(() => Build(new WindowsCertificate(LowerThumbprint)
        {
            StoreName = WindowsCertificateStoreName.Root,
            StoreLocation = WindowsCertificateStoreLocation.CurrentUser,
            SourcePath = @"C:\certs\ca.cer"
        }));

    [Fact]
    public void PfxProbeAndImportRequirePrivateKeyAndResetCertificate()
    {
        var pfx = new WindowsCertificate(LowerThumbprint)
        {
            StoreName = WindowsCertificateStoreName.My,
            StoreLocation = WindowsCertificateStoreLocation.LocalMachine,
            SourcePath = @"C:\certs\tls.pfx"
        };
        var (probe, import) = Commands(Build(pfx), pfx);
        Assert.Contains("$_.HasPrivateKey", probe);
        Assert.Contains("$cert.HasPrivateKey", import);
        Assert.Contains("$verify = @($verify | Where-Object { $_.HasPrivateKey })", import);
        Assert.Contains("$cert.Reset()", import);
    }

    [Fact]
    public void PfxImportUsesSecureStringPasswordFileAndVerifiesThumbprint()
    {
        var cert = new WindowsCertificate(LowerThumbprint)
        {
            StoreName = WindowsCertificateStoreName.My,
            StoreLocation = WindowsCertificateStoreLocation.LocalMachine,
            SourcePath = @"C:\O'Brien’s Certs\$(app)\tls.pfx",
            PasswordFilePath = @"C:\Secrets\O'Brien’s $(pwd).txt",
            Exportable = true
        };
        var (_, import) = Commands(Build(cert), cert);

        Assert.Contains(@"$sourcePath = 'C:\O''Brien’’s Certs\$(app)\tls.pfx'", import);
        Assert.Contains(@"$passwordFilePath = 'C:\Secrets\O''Brien’’s $(pwd).txt'", import);
        Assert.Contains("[System.Security.SecureString]::new()", import);
        Assert.Contains("$securePassword.MakeReadOnly()", import);
        Assert.Contains("$securePassword.Dispose()", import);
        Assert.Contains("X509KeyStorageFlags]::MachineKeySet", import);
        Assert.Contains("X509KeyStorageFlags]::PersistKeySet", import);
        Assert.Contains("X509KeyStorageFlags]::Exportable", import);
        Assert.Contains("$cert.Thumbprint -ne $thumbprint", import);
        Assert.Contains("$store.Add($cert)", import);
        Assert.Contains("Certificate import verification failed.", import);
    }

    [Fact]
    public void CerImportDoesNotUsePasswordOrExportableFlags()
    {
        var cert = new WindowsCertificate(LowerThumbprint)
        {
            StoreName = WindowsCertificateStoreName.Root,
            SourcePath = @"C:\Certs\root.cer"
        };
        var (_, import) = Commands(Build(cert), cert);

        Assert.Contains("[System.Security.Cryptography.X509Certificates.X509Certificate2]::new($sourcePath)", import);
        Assert.DoesNotContain("SecureString", import);
        Assert.DoesNotContain("X509KeyStorageFlags", import);
        Assert.Contains("$cert.Thumbprint -ne $thumbprint", import);
    }

    [Theory]
    [InlineData(1, "", "Access denied")]
    [InlineData(0, "", "")]
    [InlineData(0, "unknown", "")]
    [InlineData(0, "present", "Unexpected error")]
    [InlineData(0, "present\nabsent", "")]
    public async Task InvalidProbeFailsWithoutMutating(int code, string stdout, string stderr)
    {
        var cert = new WindowsCertificate(LowerThumbprint) { SourcePath = @"C:\Certs\app.cer" };
        var pipeline = Build(cert);
        var (probe, mutation) = Commands(pipeline, cert);
        var fixture = Fixture(target => target.WithCommandResponse(probe, new CommandResult(code, stdout, stderr)));

        Assert.False((await fixture.PlanAsync(pipeline)).Succeeded);
        Assert.False((await fixture.ApplyAsync(pipeline)).Succeeded);
        fixture.Target("windows").AssertCommandInvoked(mutation, 0);
    }

    [Theory]
    [InlineData(1, "", "Import failed")]
    [InlineData(0, "", "")]
    [InlineData(0, "unknown", "")]
    [InlineData(0, "changed", "Unexpected stderr")]
    public async Task InvalidMutationFailsApply(int code, string stdout, string stderr)
    {
        var cert = new WindowsCertificate(LowerThumbprint) { SourcePath = @"C:\Certs\app.cer" };
        var pipeline = Build(cert);
        var (probe, mutation) = Commands(pipeline, cert);
        var fixture = Fixture(target => target
            .WithCommandResponse(probe, State(false))
            .WithCommandResponse(mutation, new CommandResult(code, stdout, stderr)));

        var apply = await fixture.ApplyAsync(pipeline);
        Assert.False(apply.Succeeded);
        apply.AssertStep("windows", StepName, StepOutcome.Failed);
        fixture.Target("windows").AssertCommandInvoked(mutation, 1);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("0123456789ABCDEF")]
    [InlineData("0123456789abcdef0123456789abcdef0123456g")]
    [InlineData("01:23:45:67:89:ab:cd:ef:01:23:45:67:89:ab:cd:ef:01:23:45:67")]
    [InlineData(" 0123456789abcdef0123456789abcdef01234567")]
    public void RejectsInvalidThumbprint(string? thumbprint) =>
        Assert.ThrowsAny<ArgumentException>(() => Build(new WindowsCertificate(thumbprint!) { SourcePath = @"C:\Certs\a.cer" }));

    [Fact]
    public void RejectsIncompatibleOrMalformedOptions()
    {
        // Missing SourcePath when Installed == true
        Assert.Throws<ArgumentException>(() => Build(new WindowsCertificate(LowerThumbprint)));

        // Unsupported extension or non-local path
        Assert.Throws<ArgumentException>(() => Build(new WindowsCertificate(LowerThumbprint) { SourcePath = @"C:\Certs\app.pem" }));
        Assert.Throws<ArgumentException>(() => Build(new WindowsCertificate(LowerThumbprint) { SourcePath = @"\\server\share\app.cer" }));
        Assert.Throws<ArgumentException>(() => Build(new WindowsCertificate(LowerThumbprint) { SourcePath = @"relative\app.cer" }));

        // PasswordFilePath / Exportable with .cer/.crt
        Assert.Throws<ArgumentException>(() => Build(new WindowsCertificate(LowerThumbprint)
        {
            SourcePath = @"C:\Certs\app.cer",
            PasswordFilePath = @"C:\Secrets\pwd.txt"
        }));
        Assert.Throws<ArgumentException>(() => Build(new WindowsCertificate(LowerThumbprint)
        {
            SourcePath = @"C:\Certs\app.crt",
            Exportable = true
        }));

        // Invalid PasswordFilePath
        Assert.Throws<ArgumentException>(() => Build(new WindowsCertificate(LowerThumbprint)
        {
            SourcePath = @"C:\Certs\app.pfx",
            PasswordFilePath = @"relative\pwd.txt"
        }));

        // Install options with Installed == false
        Assert.Throws<ArgumentException>(() => Build(new WindowsCertificate(LowerThumbprint, Installed: false)
        {
            SourcePath = @"C:\Certs\app.cer"
        }));
        Assert.Throws<ArgumentException>(() => Build(new WindowsCertificate(LowerThumbprint, Installed: false)
        {
            PasswordFilePath = @"C:\Secrets\pwd.txt"
        }));
        Assert.Throws<ArgumentException>(() => Build(new WindowsCertificate(LowerThumbprint, Installed: false)
        {
            Exportable = true
        }));

        // Invalid enums and timeout
        Assert.Throws<ArgumentOutOfRangeException>(() => Build(new WindowsCertificate(LowerThumbprint, Installed: false)
        {
            StoreName = (WindowsCertificateStoreName)99
        }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Build(new WindowsCertificate(LowerThumbprint, Installed: false)
        {
            StoreLocation = (WindowsCertificateStoreLocation)99
        }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Build(new WindowsCertificate(LowerThumbprint, Installed: false)
        {
            Timeout = TimeSpan.Zero
        }));
    }

    [Theory]
    [InlineData(true, @"C:\Certs\O'Brien.cer", null, false)]
    [InlineData(true, @"C:\Certs\O'Brien.pfx", null, false)]
    [InlineData(true, @"C:\Certs\O'Brien.pfx", @"C:\Secrets\O'Brien.pwd", true)]
    [InlineData(false, null, null, false)]
    public async Task GeneratedScriptsParseInPowerShell(bool installed, string? sourcePath, string? passwordFilePath, bool exportable)
    {
        if (!PowerShellAvailable())
            return;

        var cert = new WindowsCertificate(LowerThumbprint, installed)
        {
            StoreName = WindowsCertificateStoreName.CA,
            StoreLocation = WindowsCertificateStoreLocation.LocalMachine,
            SourcePath = sourcePath,
            PasswordFilePath = passwordFilePath,
            Exportable = exportable
        };
        var (probe, mutation) = Commands(Build(cert), cert);
        await using var shell = TransportFileRegressionTests.StartShell(ShellKind.Pwsh);

        foreach (var script in new[] { probe, mutation })
        {
            var result = await shell.ExecuteAsync(new ShellCommand(
                $"[void][scriptblock]::Create({ShellProtocol.QuotePowerShell(script)})"));
            Assert.Equal(0, result.ExitCode);
            Assert.Empty(result.StandardError);
        }
    }

    private static Pipeline Build(WindowsCertificate cert, ChangeResult? expected = null) =>
        PipelineBuilder.Build("certificate", graph =>
        {
            var result = graph.EnsureWindowsCertificate(cert, StepName);
            if (expected is not null)
                graph.Assert(graph.Compute(result, value => value == expected));
        });

    private static (string Probe, string Mutation) Commands(Pipeline pipeline, WindowsCertificate cert)
    {
        var node = Assert.IsAssignableFrom<ReconcileNode>(pipeline.Body[0]);
        var values = new NoValues();
        var plan = node.Evaluate(State(!cert.Installed), values);
        Assert.True(plan.Changed);
        return (node.Probe.Windows.Script, node.BuildApply(plan.State, values).Script);
    }

    private static PipelineFixture Fixture(Action<TargetFixture> configure) =>
        new PipelineFixture().WithTarget(new TargetHost("windows", "windows", TargetOs.Windows), configure);

    private static CommandResult State(bool present) => Success(present ? "present" : "absent");

    private static CommandResult Success(string output) => new(0, output + "\r\n", "");

    private static bool PowerShellAvailable() => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
        .Any(directory => File.Exists(Path.Combine(directory, OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh")));

    private sealed class NoValues : IValueReader
    {
        public T Read<T>(ValueRef<T> reference) => throw new InvalidOperationException("Unexpected value dependency.");
    }
}
