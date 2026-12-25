using System.Text;
using System.Text.RegularExpressions;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Transport.Ssh;
using Gantry.Transport.Shared;
using Xunit;

namespace Gantry.Tests;

public sealed class TransportSshTests
{
    [Theory]
    [InlineData(ShellKind.Sh)]
    [InlineData(ShellKind.Pwsh)]
    public async Task ShellReadsSplitFramesAndPreservesOutput(ShellKind kind)
    {
        var stream = new ScriptedStream(nonce =>
            $"login banner\r\n\u001e{nonce}:out\u001fα\r\nsecond line\u001e{nonce}:unexpected\u001e{nonce}:err\u001ferr\u001e{nonce}:exit:23\u001f");
        await using var channel = new PersistentShellChannel(stream, kind);

        var first = await channel.ExecuteAsync(new ShellCommand("first"));
        var second = await channel.ExecuteAsync(new ShellCommand("second"));

        Assert.Equal(23, first.ExitCode);
        Assert.Matches("^α\\r\\nsecond line\u001e[0-9A-F]{32}:unexpected$", first.StandardOutput);
        Assert.Equal("err", first.StandardError);
        Assert.Equal(23, second.ExitCode);
        Assert.NotEqual(stream.Nonces[0], stream.Nonces[1]);
    }

    [Fact]
    public async Task ShellClosesAfterMalformedExitStatus()
    {
        var stream = new ScriptedStream(nonce => $"\u001e{nonce}:out\u001f\u001e{nonce}:err\u001f\u001e{nonce}:exit:no\u001f");
        await using var channel = new PersistentShellChannel(stream, ShellKind.Sh);

        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await channel.ExecuteAsync(new ShellCommand("true")));
        Assert.True(stream.IsDisposed);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await channel.ExecuteAsync(new ShellCommand("true")));
    }

    [Fact]
    public async Task ShellReportsPrematureEof()
    {
        var stream = new ScriptedStream(nonce => $"\u001e{nonce}:out\u001fpartial");
        await using var channel = new PersistentShellChannel(stream, ShellKind.Sh);

        await Assert.ThrowsAsync<EndOfStreamException>(async () =>
            await channel.ExecuteAsync(new ShellCommand("true")));
    }

    [Theory]
    [InlineData(ShellKind.Sh)]
    [InlineData(ShellKind.Pwsh)]
    public async Task ShellRejectsEnvironmentNamesBeforeWriting(ShellKind kind)
    {
        var stream = new ScriptedStream(EmptyFrame);
        await using var channel = new PersistentShellChannel(stream, kind);

        await Assert.ThrowsAsync<ArgumentException>(async () => await channel.ExecuteAsync(
            new ShellCommand("true", new Dictionary<string, string> { ["BAD; command"] = "x" })));
        Assert.Empty(stream.Nonces);
        Assert.False(stream.IsDisposed);
    }

    [Fact]
    public async Task LinuxErrexitStopsTheScriptAndKeepsTheChannelUsable()
    {
        if (!OperatingSystem.IsLinux())
            return;

        await using var channel = TransportFileRegressionTests.StartShell(ShellKind.Sh);
        var result = await channel.ExecuteAsync(new ShellCommand("set -e\nfalse\necho should-not-run"));
        Assert.Equal(1, result.ExitCode);
        Assert.DoesNotContain("should-not-run", result.StandardOutput);

        var next = await channel.ExecuteAsync(new ShellCommand("false; echo still-connected"));
        Assert.Equal(0, next.ExitCode);
        Assert.Equal("still-connected", next.StandardOutput.Trim());
    }

    [Fact]
    public async Task LinuxChildSessionPreservesExportedState()
    {
        if (!OperatingSystem.IsLinux())
            return;

        await using var parent = new SshTargetSession(new TargetHost("host", "localhost", TargetOs.Linux),
            TransportFileRegressionTests.StartShell(ShellKind.Sh),
            (shell, _) => ValueTask.FromResult(TransportFileRegressionTests.StartShell(shell)));
        await using var child = await parent.OpenChildSessionAsync("stateful");
        Assert.Equal(0, (await child.ExecuteAsync(new ShellCommand("export gantry_state=initialized"))).ExitCode);
        var result = await child.ExecuteAsync(new ShellCommand("printf '%s' \"$gantry_state\""));
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("initialized", result.StandardOutput);
    }

    [Fact]
    public async Task ShellQuotesLinuxEnvironmentAndWorkingDirectory()
    {
        var stream = new ScriptedStream(EmptyFrame);
        await using var channel = new PersistentShellChannel(stream, ShellKind.Sh);

        await channel.ExecuteAsync(new ShellCommand("printf '%s' \"$VALUE\"",
            new Dictionary<string, string> { ["VALUE"] = "'; $(unexpected)" }), "/path 'quoted'");

        Assert.Contains("export VALUE=''\"'\"'; $(unexpected)'", stream.LastCommand, StringComparison.Ordinal);
        Assert.Contains("cd -- '/path '\"'\"'quoted'\"'\"''", stream.LastCommand, StringComparison.Ordinal);
        Assert.Contains("eval 'printf", stream.LastCommand, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LinuxShellFrameUsesLfAndPreservesCallerLineEndings(bool input)
    {
        const string nonce = "nonce";
        var command = new ShellCommand("before\r\nafter", new Dictionary<string, string> { ["VALUE"] = "first\r\nsecond" });

        var frame = ShellProtocol.Build(ShellKind.Sh, command, "/path\r\nname", nonce, input);

        Assert.StartsWith("{\n", frame, StringComparison.Ordinal);
        Assert.Contains("cd -- '/path\r\nname' || exit $?\n", frame, StringComparison.Ordinal);
        Assert.Contains("export VALUE='first\r\nsecond' || exit $?\n", frame, StringComparison.Ordinal);
        Assert.Contains("eval 'before\r\nafter'\n", frame, StringComparison.Ordinal);
        Assert.Equal(3, frame.Count(character => character == '\r'));
        Assert.EndsWith("}\n", frame, StringComparison.Ordinal);
        if (input)
            Assert.Contains($"\n{ShellProtocol.PayloadDelimiter(nonce)}\n", frame, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShellQuotesPowerShellEnvironmentAndWorkingDirectory()
    {
        var stream = new ScriptedStream(EmptyFrame);
        await using var channel = new PersistentShellChannel(stream, ShellKind.Pwsh);

        await channel.ExecuteAsync(new ShellCommand("Get-Location\n$env:VALUE",
            new Dictionary<string, string> { ["VALUE"] = "’'; $(unexpected)\nend" }), "C:\\path'quoted");

        Assert.Contains("'’’''; $(unexpected)' + [char]10 + 'end'", stream.LastCommand, StringComparison.Ordinal);
        Assert.Contains("Set-Location -LiteralPath ('C:\\path''quoted')", stream.LastCommand, StringComparison.Ordinal);
        Assert.Contains("Get-Location' + [char]10 + '$env:VALUE", stream.LastCommand, StringComparison.Ordinal);
        Assert.DoesNotContain("-EncodedCommand", stream.LastCommand, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ChildSessionOwnsItsStreamAndParentClosesRemainingChildren()
    {
        var parentStream = new ScriptedStream(EmptyFrame);
        var childStreams = new List<ScriptedStream>();
        var parent = new SshTargetSession(new TargetHost("host", "localhost", TargetOs.Linux),
            new PersistentShellChannel(parentStream, ShellKind.Sh), (kind, _) =>
            {
                var stream = new ScriptedStream(EmptyFrame);
                childStreams.Add(stream);
                return ValueTask.FromResult(new PersistentShellChannel(stream, kind));
            });
        await using var parentLifetime = parent;

        var child = await parent.OpenChildSessionAsync("pnp", ShellKind.Pwsh);
        await child.ExecuteAsync(new ShellCommand("Get-Module"));
        Assert.Contains("Get-Module", childStreams[0].LastCommand, StringComparison.Ordinal);
        Assert.Empty(parentStream.Nonces);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await parent.OpenChildSessionAsync("pnp"));
        await child.DisposeAsync();
        Assert.True(childStreams[0].IsDisposed);
        Assert.False(parentStream.IsDisposed);
        await parent.OpenChildSessionAsync("pnp");

        await parent.DisposeAsync();
        Assert.True(parentStream.IsDisposed);
        Assert.All(childStreams, stream => Assert.True(stream.IsDisposed));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PreflightFinishesAfterClosingItsShells(bool healthy)
    {
        var rootStream = new ScriptedStream(healthy ? EmptyFrame : nonce => $"\u001e{nonce}:out\u001f");
        var childStream = new ScriptedStream(EmptyFrame);
        bool? retained = null;
        await using var root = new SshTargetSession(new TargetHost("host", "host.example.test", TargetOs.Linux),
            new PersistentShellChannel(rootStream, ShellKind.Sh),
            (kind, _) => ValueTask.FromResult(new PersistentShellChannel(childStream, kind)),
            finishPreflight: reusable =>
            {
                Assert.True(rootStream.IsDisposed);
                Assert.True(childStream.IsDisposed);
                retained = reusable;
            });
        _ = await root.OpenChildSessionAsync("child");
        if (healthy)
            await root.ExecuteAsync(new ShellCommand("true"));
        else
            await Assert.ThrowsAsync<EndOfStreamException>(() => root.ExecuteAsync(new ShellCommand("true")).AsTask());

        await root.DisposeAsync();

        Assert.Equal(healthy, retained);
    }

    [Theory]
    [InlineData("Missing", ServiceState.Missing)]
    [InlineData("Stopped", ServiceState.Stopped)]
    [InlineData("Running", ServiceState.Running)]
    [InlineData("StartPending", ServiceState.Unknown)]
    public void OsHelpersParseServiceStates(string state, ServiceState expected)
    {
        var json = $$"""{"state":"{{state}}"}""";
        Assert.Equal(expected, LinuxOsCommands.ParseServiceState(json));
        Assert.Equal(expected, WindowsOsCommands.ParseServiceState(json));
    }

    [Fact]
    public void OsHelpersGenerateReadableServiceCommands()
    {
        var linux = new SystemdServiceSpec("a'; echo test");
        Assert.Equal("systemctl restart -- 'a'\"'\"'; echo test'",
            LinuxOsCommands.ChangeService(linux, ServiceAction.Restart).Script);
        Assert.Contains("systemctl show", LinuxOsCommands.ReadServiceState(linux).Script, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => LinuxOsCommands.ChangeService(new("*"), ServiceAction.Stop));

        var windows = new WindowsServiceSpec("a*'; echo test", null, WindowsServiceStartupType.AutomaticDelayed);
        Assert.Contains("Get-Service", WindowsOsCommands.ReadServiceState(windows).Script, StringComparison.Ordinal);
        Assert.Contains("-ieq 'a*''; echo test'", WindowsOsCommands.ReadServiceState(windows).Script, StringComparison.Ordinal);
        Assert.Contains("Stop-Service -InputObject", WindowsOsCommands.ChangeService(windows, ServiceAction.Stop).Script,
            StringComparison.Ordinal);
        Assert.Contains("Set-Service", WindowsOsCommands.SetStartupType(windows).Script, StringComparison.Ordinal);
        Assert.Contains("WindowsPrincipal", WindowsOsCommands.ElevationCheck.Script, StringComparison.Ordinal);
    }

    [Fact]
    public void LinuxReloadQuotesUnitAndRejectsPatterns()
    {
        Assert.Equal("systemctl reload -- 'app.service'",
            LinuxOsCommands.ChangeService(new("app.service"), ServiceAction.Reload).Script);
        Assert.Equal("systemctl reload -- 'app'\"'\"'unit'",
            LinuxOsCommands.ChangeService(new("app'unit"), ServiceAction.Reload).Script);
        Assert.Throws<ArgumentException>(() => LinuxOsCommands.ChangeService(new("app*"), ServiceAction.Reload));
    }

    [Fact]
    public void WindowsReloadIsNotSupported()
    {
        var exception = Assert.Throws<NotSupportedException>(() =>
            WindowsOsCommands.ChangeService(new("App", null, WindowsServiceStartupType.Automatic), ServiceAction.Reload));
        Assert.Contains("Windows services do not support reload", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void WindowsAclHelpersQuotePathsAndCombineGrants()
    {
        const string path = "C:\\a'[x]";
        var read = WindowsOsCommands.ReadFileAccess(path);
        var write = WindowsOsCommands.SetFileAccess(path, new NtfsFileAccess(["DOMAIN\\user'"], ["domain\\user'"], []));
        Assert.Contains("Get-Acl -LiteralPath 'C:\\a''[x]'", read.Script, StringComparison.Ordinal);
        Assert.Contains("'DOMAIN\\user'''", write.Script, StringComparison.Ordinal);
        Assert.Contains("'Read, Write'", write.Script, StringComparison.Ordinal);
        Assert.Contains("Set-Acl -LiteralPath 'C:\\a''[x]'", write.Script, StringComparison.Ordinal);

        var acl = WindowsOsCommands.ParseFileAccess("""
            {"owner":"owner","rules":[{"identity":"DOMAIN\\user","rights":131209,"type":"Allow","inherited":true}]}
            """);
        Assert.Equal("owner", acl.Owner);
        Assert.Equal(new NtfsAclRule("DOMAIN\\user", 131209, "Allow", true), Assert.Single(acl.Rules));
    }

    private static string EmptyFrame(string nonce) => $"\u001e{nonce}:out\u001f\u001e{nonce}:err\u001f\u001e{nonce}:exit:0\u001f";

    private sealed class ScriptedStream(Func<string, string> response) : Stream
    {
        private readonly MemoryStream _output = new();
        public List<string> Nonces { get; } = [];
        public string LastCommand { get; private set; } = "";
        public bool IsDisposed { get; private set; }
        public override bool CanRead => !IsDisposed;
        public override bool CanWrite => !IsDisposed;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Write(byte[] buffer, int offset, int count)
        {
            LastCommand = Encoding.UTF8.GetString(buffer, offset, count);
            var nonce = Regex.Match(LastCommand, "[0-9A-F]{32}").Value;
            Assert.NotEmpty(nonce);
            Nonces.Add(nonce);
            _output.SetLength(0);
            _output.Write(Encoding.UTF8.GetBytes(response(nonce)));
            _output.Position = 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => _output.Read(buffer, offset, Math.Min(count, 1));
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                IsDisposed = true;
                _output.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
