using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Transport.Ssh;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Transport;
using Xunit;

namespace Gantry.Tests;

public sealed class SshRebootTests
{
    private const string OriginalBoot = "abcdef01-2345-6789-abcd-ef0123456789";
    private const string NewBoot = "abcdef01-2345-6789-abcd-ef0123456788";
    private static readonly TargetHost Linux = new("linux", "example.test", TargetOs.Linux) { Elevate = true };
    private static readonly TargetHost Windows = new("windows", "example.test", TargetOs.Windows) { Elevate = true };

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ReturnsOnlyFreshRootAfterDisconnectOrSuccessfulExit(bool disconnect, bool typedFailure)
    {
        var rootStream = new ScriptedStream(Result(OriginalBoot),
            disconnect ? nonce => $"\u001e{nonce}:out\u001f" : Result());
        var early = new ScriptedStream(Result(OriginalBoot.ToUpperInvariant()));
        var invalid = new ScriptedStream(Result("not a boot identity"));
        var fresh = new ScriptedStream(Result(NewBoot), Result(), Result("ready"));
        var replacement = Session(Linux, fresh);
        var attempts = 0;
        await using var root = Session(Linux, rootStream, reopen: _ =>
        {
            Assert.True(rootStream.IsDisposed);
            return ++attempts switch
            {
                1 => throw (typedFailure
                    ? new SshTargetConnectionException(SshConnectionFailure.Unreachable, SshConnectionHop.Target)
                    : new SocketException((int)SocketError.ConnectionRefused)),
                2 => ValueTask.FromResult<ITargetSession>(Session(Linux, early)),
                3 => ValueTask.FromResult<ITargetSession>(Session(Linux, invalid)),
                4 => ValueTask.FromResult<ITargetSession>(replacement),
                _ => throw new InvalidOperationException("Unexpected reconnect.")
            };
        });

        await using var verified = await root.RebootAsync(TimeSpan.FromSeconds(15));

        Assert.Same(replacement, verified);
        Assert.Equal(Linux, verified.Target);
        Assert.Equal(4, attempts);
        Assert.True(early.IsDisposed);
        Assert.True(invalid.IsDisposed);
        Assert.Single(early.Commands);
        Assert.Single(invalid.Commands);
        Assert.False(fresh.IsDisposed);
        Assert.Collection(fresh.Commands,
            command => Assert.Contains("/proc/sys/kernel/random/boot_id", command, StringComparison.Ordinal),
            command => Assert.Contains("id -u", command, StringComparison.Ordinal));
        Assert.Equal("ready", (await verified.ExecuteAsync(new ShellCommand("true"))).StandardOutput);
        Assert.Collection(rootStream.Commands,
            command => Assert.Contains("/proc/sys/kernel/random/boot_id", command, StringComparison.Ordinal),
            command =>
            {
                Assert.Contains("systemctl reboot", command, StringComparison.Ordinal);
                Assert.Contains("exec reboot", command, StringComparison.Ordinal);
            });
    }

    [Fact]
    public async Task WindowsUsesLastBootUpTimeAndForcedRestart()
    {
        var rootStream = new ScriptedStream(Result("638950000000000000"), Result());
        var fresh = new ScriptedStream(Result("638950000600000000"), Result("True"));
        await using var root = Session(Windows, rootStream,
            reopen: _ => ValueTask.FromResult<ITargetSession>(Session(Windows, fresh)));

        await using var verified = await root.RebootAsync(TimeSpan.FromSeconds(5));

        Assert.True(rootStream.IsDisposed);
        Assert.False(fresh.IsDisposed);
        Assert.Collection(rootStream.Commands,
            command =>
            {
                Assert.Contains("Win32_OperatingSystem", command, StringComparison.Ordinal);
                Assert.Contains("LastBootUpTime", command, StringComparison.Ordinal);
            },
            command => Assert.Contains("Restart-Computer -Force -ErrorAction Stop", command, StringComparison.Ordinal));
        Assert.Collection(fresh.Commands,
            command => Assert.Contains("LastBootUpTime", command, StringComparison.Ordinal),
            command => Assert.Contains("WindowsBuiltInRole", command, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingRequiredElevationDisposesCandidateWithoutRetry(bool windows)
    {
        var target = windows ? Windows : Linux;
        var rootStream = new ScriptedStream(Result(windows ? "638950000000000000" : OriginalBoot), Result());
        var candidate = new ScriptedStream(Result(windows ? "638950000600000000" : NewBoot),
            windows ? Result("False") : Result(exit: 1));
        var attempts = 0;
        await using var root = Session(target, rootStream, reopen: _ =>
        {
            attempts++;
            return ValueTask.FromResult<ITargetSession>(Session(target, candidate));
        });

        var error = await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await root.RebootAsync(TimeSpan.FromSeconds(5)));

        Assert.Contains("required elevation", error.Message, StringComparison.Ordinal);
        Assert.True(rootStream.IsDisposed);
        Assert.True(candidate.IsDisposed);
        Assert.Equal(2, candidate.Commands.Count);
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task NonElevatedTargetDoesNotRequireElevationCheck()
    {
        var target = Linux with { Elevate = false };
        var rootStream = new ScriptedStream(Result(OriginalBoot), Result());
        var fresh = new ScriptedStream(Result(NewBoot));
        await using var root = Session(target, rootStream,
            reopen: _ => ValueTask.FromResult<ITargetSession>(Session(target, fresh)));

        await using var verified = await root.RebootAsync(TimeSpan.FromSeconds(5));

        Assert.True(rootStream.IsDisposed);
        Assert.False(fresh.IsDisposed);
        Assert.Single(fresh.Commands);
    }

    [Fact]
    public async Task RebootInvalidatesTheConnectionBeforeReconnecting()
    {
        var target = Linux with { Elevate = false };
        var original = new ScriptedStream(Result(OriginalBoot), Result());
        var fresh = new ScriptedStream(Result(NewBoot));
        bool? retained = null;
        await using var root = new SshTargetSession(target, new PersistentShellChannel(original, ShellKind.Sh),
            (_, _) => throw new InvalidOperationException("Unexpected child session."),
            reopenSession: _ =>
            {
                Assert.True(original.IsDisposed);
                Assert.Equal(false, retained);
                return ValueTask.FromResult<ITargetSession>(Session(target, fresh));
            }, finishPreflight: reusable => retained = reusable);

        await using var replacement = await root.RebootAsync(TimeSpan.FromSeconds(5));

        Assert.False(fresh.IsDisposed);
        Assert.Single(fresh.Commands);
    }

    [Fact]
    public async Task RebootCommandConnectionLostErrorStillRequiresVerification()
    {
        var stream = new ScriptedStream(Result(OriginalBoot),
            _ => throw new SshConnectionException("Connection lost", DisconnectReason.ConnectionLost));
        var fresh = new ScriptedStream(Result(NewBoot), Result());
        await using var root = Session(Linux, stream,
            reopen: _ => ValueTask.FromResult<ITargetSession>(Session(Linux, fresh)));

        await using var verified = await root.RebootAsync(TimeSpan.FromSeconds(5));

        Assert.True(stream.IsDisposed);
        Assert.False(fresh.IsDisposed);
        Assert.Equal(2, stream.Commands.Count);
        Assert.Equal(2, fresh.Commands.Count);
    }

    [Fact]
    public async Task NonzeroRebootExitFailsWithoutReconnectOrRetry()
    {
        var stream = new ScriptedStream(Result(OriginalBoot), Result(stderr: "Permission denied", exit: 1), Result("rescued"));
        await using var root = Session(Linux, stream,
            reopen: _ => throw new InvalidOperationException("Must not reconnect after a definite command failure."));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await root.RebootAsync(TimeSpan.FromSeconds(5)));

        Assert.Contains("exit code 1", error.Message, StringComparison.Ordinal);
        Assert.Contains("Permission denied", error.Message, StringComparison.Ordinal);
        Assert.Equal(2, stream.Commands.Count);
        Assert.False(stream.IsDisposed);
        Assert.Equal("rescued", (await root.ExecuteAsync(new ShellCommand("true"))).StandardOutput);
    }

    [Fact]
    public async Task MalformedRebootExitIsAProtocolFailureNotExpectedDisconnect()
    {
        var stream = new ScriptedStream(Result(OriginalBoot),
            nonce => $"\u001e{nonce}:out\u001f\u001e{nonce}:err\u001f\u001e{nonce}:exit:invalid\u001f");
        await using var root = Session(Linux, stream,
            reopen: _ => throw new InvalidOperationException("Must not reconnect after a protocol failure."));

        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await root.RebootAsync(TimeSpan.FromSeconds(5)));

        Assert.Equal(2, stream.Commands.Count);
        Assert.True(stream.IsDisposed);
    }

    [Fact]
    public async Task InvalidInitialBootIdentityPreventsReboot()
    {
        var stream = new ScriptedStream(Result(""));
        await using var root = Session(Linux, stream,
            reopen: _ => throw new InvalidOperationException("Must not reconnect without a known initial boot identity."));

        var error = await Assert.ThrowsAnyAsync<InvalidOperationException>(async () =>
            await root.RebootAsync(TimeSpan.FromSeconds(5)));

        Assert.Contains("invalid boot identity", error.Message, StringComparison.Ordinal);
        Assert.Single(stream.Commands);
        Assert.False(stream.IsDisposed);
    }

    [Fact]
    public async Task UnchangedBootIdentityTimesOutAndDisposesEveryCandidate()
    {
        var stream = new ScriptedStream(Result(OriginalBoot), Result());
        var candidates = new List<ScriptedStream>();
        await using var root = Session(Linux, stream, reopen: _ =>
        {
            var candidate = new ScriptedStream(Result(OriginalBoot));
            candidates.Add(candidate);
            return ValueTask.FromResult<ITargetSession>(Session(Linux, candidate));
        });

        var error = await Assert.ThrowsAsync<TimeoutException>(async () =>
            await root.RebootAsync(TimeSpan.FromSeconds(2)));

        Assert.Contains("original boot identity", error.Message, StringComparison.Ordinal);
        Assert.NotEmpty(candidates);
        Assert.All(candidates, candidate => Assert.True(candidate.IsDisposed));
        Assert.True(stream.IsDisposed);
        Assert.Equal(2, stream.Commands.Count);
    }

    [Fact]
    public async Task CallerCancellationDisposesCandidateAndDoesNotReportTimeout()
    {
        using var caller = new CancellationTokenSource();
        var rootStream = new ScriptedStream(Result(OriginalBoot), Result());
        var candidateStream = new ScriptedStream();
        await using var root = Session(Linux, rootStream, reopen: _ =>
        {
            caller.Cancel();
            return ValueTask.FromResult<ITargetSession>(Session(Linux, candidateStream));
        });

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await root.RebootAsync(TimeSpan.FromSeconds(5), caller.Token));

        Assert.Equal(caller.Token, error.CancellationToken);
        Assert.True(rootStream.IsDisposed);
        await candidateStream.DisposalCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(candidateStream.IsDisposed);
    }

    [Fact]
    public async Task ReconnectReceivesOverallDeadline()
    {
        var stream = new ScriptedStream(Result(OriginalBoot), Result());
        var enteredReconnect = false;
        await using var root = Session(Linux, stream, reopen: async token =>
        {
            enteredReconnect = true;
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("Reconnect should be canceled by the deadline.");
        });

        var error = await Assert.ThrowsAsync<TimeoutException>(async () =>
            await root.RebootAsync(TimeSpan.FromSeconds(2)));

        Assert.True(enteredReconnect);
        Assert.Contains("reconnecting", error.Message, StringComparison.Ordinal);
        Assert.True(stream.IsDisposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DispatchTimeoutStillVerifiesWithoutResending(bool sshTimeout)
    {
        var stream = new ScriptedStream(Result(OriginalBoot), _ => throw (sshTimeout
            ? new SshOperationTimeoutException("No reply")
            : new OperationCanceledException("Command timeout")));
        var fresh = new ScriptedStream(Result(NewBoot), Result());
        var attempts = 0;
        await using var root = Session(Linux, stream, reopen: _ =>
        {
            attempts++;
            return ValueTask.FromResult<ITargetSession>(Session(Linux, fresh));
        });

        await using var verified = await root.RebootAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(1, attempts);
        Assert.Equal(2, stream.Commands.Count);
        Assert.True(stream.IsDisposed);
        Assert.Equal(2, fresh.Commands.Count);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task NoncooperativeInitialCommandAbandonsOldRoot(bool dispatch, bool callerCancellation)
    {
        using var releaseCommand = new ManualResetEventSlim();
        using var releaseClose = new ManualResetEventSlim();
        using var caller = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string BlockCommand(string nonce)
        {
            entered.SetResult();
            releaseCommand.Wait();
            released.SetResult();
            return Result(dispatch ? "" : OriginalBoot)(nonce);
        }
        var stream = dispatch
            ? new ScriptedStream(Result(OriginalBoot), BlockCommand)
            : new ScriptedStream(BlockCommand);
        stream.OnDispose = () =>
        {
            closing.SetResult();
            releaseClose.Wait();
        };
        var attempts = 0;
        await using var root = Session(Linux, stream, reopen: _ =>
        {
            Interlocked.Increment(ref attempts);
            throw new InvalidOperationException("Must not reconnect after the overall deadline.");
        });
        var reboot = root.RebootAsync(
            callerCancellation ? TimeSpan.FromSeconds(30) : TimeSpan.FromSeconds(2), caller.Token).AsTask();

        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (callerCancellation)
            {
                // The caller must not block on a synchronous stream-close callback.
                await Task.Run(caller.Cancel).WaitAsync(TimeSpan.FromSeconds(5));
                var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reboot)
                    .WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(caller.Token, error.CancellationToken);
            }
            else
            {
                var error = await Assert.ThrowsAsync<TimeoutException>(() => reboot)
                    .WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Contains(dispatch ? "sending the reboot command" : "reading the initial boot identity",
                    error.Message, StringComparison.Ordinal);
            }

            await closing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(released.Task.IsCompleted);
            Assert.False(stream.DisposalCompleted.Task.IsCompleted);
            await root.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Equal(dispatch ? 2 : 1, stream.Commands.Count);
            Assert.Equal(0, attempts);
        }
        finally
        {
            releaseCommand.Set();
            releaseClose.Set();
        }

        await released.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await stream.DisposalCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(dispatch ? 2 : 1, stream.Commands.Count);
        Assert.Equal(0, attempts);
        Assert.Equal(1, stream.DisposeCount);
    }

    [Fact]
    public async Task NoncooperativeReconnectTimesOutAndDisposesLateCandidate()
    {
        using var release = new ManualResetEventSlim();
        var rootStream = new ScriptedStream(Result(OriginalBoot), Result());
        var late = new ScriptedStream(Result(NewBoot));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        await using var root = Session(Linux, rootStream, reopen: _ =>
        {
            Interlocked.Increment(ref attempts);
            entered.SetResult();
            // Equivalent to a synchronous SSH.NET channel open which ignores cancellation.
            release.Wait();
            return ValueTask.FromResult<ITargetSession>(Session(Linux, late));
        });
        var reboot = root.RebootAsync(TimeSpan.FromSeconds(2)).AsTask();

        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var error = await Assert.ThrowsAsync<TimeoutException>(() => reboot)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains("reconnecting", error.Message, StringComparison.Ordinal);
            Assert.Equal(1, attempts);
            Assert.False(late.IsDisposed);
        }
        finally
        {
            release.Set();
        }

        await late.DisposalCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(late.IsDisposed);
        Assert.Equal(1, attempts);
        Assert.Empty(late.Commands);
    }

    [Fact]
    public async Task NoncooperativeBootProbeTimesOutAndDisposesCandidate()
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rootStream = new ScriptedStream(Result(OriginalBoot), Result());
        var candidate = new ScriptedStream(nonce =>
        {
            entered.SetResult();
            release.Wait();
            return Result(NewBoot)(nonce);
        });
        await using var root = Session(Linux, rootStream,
            reopen: _ => ValueTask.FromResult<ITargetSession>(Session(Linux, candidate)));
        var reboot = root.RebootAsync(TimeSpan.FromSeconds(2)).AsTask();

        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAsync<TimeoutException>(() => reboot).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            release.Set();
        }

        await candidate.DisposalCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(candidate.IsDisposed);
    }

    [Fact]
    public async Task NoncooperativeElevationCheckTimesOutAndDisposesCandidateWithoutRetry()
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rootStream = new ScriptedStream(Result(OriginalBoot), Result());
        var candidate = new ScriptedStream(Result(NewBoot), nonce =>
        {
            entered.SetResult();
            release.Wait();
            return Result()(nonce);
        });
        var attempts = 0;
        await using var root = Session(Linux, rootStream, reopen: _ =>
        {
            Interlocked.Increment(ref attempts);
            return ValueTask.FromResult<ITargetSession>(Session(Linux, candidate));
        });
        var reboot = root.RebootAsync(TimeSpan.FromSeconds(2)).AsTask();

        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var error = await Assert.ThrowsAsync<TimeoutException>(() => reboot).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains("required elevation", error.Message, StringComparison.Ordinal);
            Assert.Equal(1, attempts);
            Assert.Equal(2, candidate.Commands.Count);
        }
        finally
        {
            release.Set();
        }

        await candidate.DisposalCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(candidate.IsDisposed);
        Assert.Equal(1, attempts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoncooperativeDisposalIsBoundedAndNotRetried(bool oldRoot)
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rootStream = new ScriptedStream(Result(OriginalBoot), Result());
        var candidate = new ScriptedStream(Result(OriginalBoot));
        var blocked = oldRoot ? rootStream : candidate;
        blocked.OnDispose = () =>
        {
            entered.SetResult();
            release.Wait();
        };
        var attempts = 0;
        await using var root = Session(Linux, rootStream, reopen: _ =>
        {
            Interlocked.Increment(ref attempts);
            return ValueTask.FromResult<ITargetSession>(Session(Linux, candidate));
        });
        var reboot = root.RebootAsync(TimeSpan.FromSeconds(2)).AsTask();

        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAsync<TimeoutException>(() => reboot).WaitAsync(TimeSpan.FromSeconds(5));
            // Repeated disposal must not wait on the old root's lifetime semaphore.
            await root.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Equal(oldRoot ? 0 : 1, attempts);
        }
        finally
        {
            release.Set();
        }

        await blocked.DisposalCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, blocked.DisposeCount);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task TransientDisposalFailuresDoNotPreventVerification(int failure)
    {
        Exception CleanupFailure() => failure switch
        {
            0 => new SshOperationTimeoutException("Close timed out"),
            1 => new SshConnectionException("Connection lost", DisconnectReason.ConnectionLost),
            2 => new ObjectDisposedException("Closed shell"),
            3 => new SshException("Channel close failed"),
            _ => new SshConnectionException("Close failed", DisconnectReason.ProtocolError)
        };
        var rootStream = new ScriptedStream(Result(OriginalBoot), Result()) { OnDispose = () => throw CleanupFailure() };
        var oldBoot = new ScriptedStream(Result(OriginalBoot)) { OnDispose = () => throw CleanupFailure() };
        var fresh = new ScriptedStream(Result(NewBoot), Result());
        var attempts = 0;
        await using var root = Session(Linux, rootStream, reopen: _ => ValueTask.FromResult<ITargetSession>(
            Session(Linux, ++attempts == 1 ? oldBoot : fresh)));

        await using var verified = await root.RebootAsync(TimeSpan.FromSeconds(5));

        Assert.True(rootStream.IsDisposed);
        Assert.True(oldBoot.IsDisposed);
        Assert.False(fresh.IsDisposed);
        Assert.Equal(2, attempts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AuthenticationAndKeyExchangeFailuresAreTerminal(bool authentication)
    {
        var stream = new ScriptedStream(Result(OriginalBoot), Result());
        var attempts = 0;
        Exception failure = authentication
            ? new SshAuthenticationException("Authentication failed")
            : new SshConnectionException("Key exchange failed", DisconnectReason.KeyExchangeFailed);
        await using var root = Session(Linux, stream, reopen: _ =>
        {
            attempts++;
            throw failure;
        });

        var error = await Record.ExceptionAsync(async () => await root.RebootAsync(TimeSpan.FromSeconds(5)));

        Assert.Same(failure, error);
        Assert.Equal(1, attempts);
        Assert.True(stream.IsDisposed);
    }

    [Fact]
    public async Task HostKeyRejectionIsNotTreatedAsTransientDisconnect()
    {
        var stream = new ScriptedStream(Result(OriginalBoot), Result());
        var attempts = 0;
        var rejection = new SshConnectionException("Host key rejected", DisconnectReason.HostKeyNotVerifiable);
        await using var root = Session(Linux, stream, reopen: _ =>
        {
            attempts++;
            throw rejection;
        });

        var error = await Assert.ThrowsAsync<SshConnectionException>(async () =>
            await root.RebootAsync(TimeSpan.FromSeconds(5)));

        Assert.Same(rejection, error);
        Assert.Equal(1, attempts);
        Assert.True(stream.IsDisposed);
    }

    [Fact]
    public async Task NamedShellCannotRebootSharedConnection()
    {
        var rootStream = new ScriptedStream();
        var childStream = new ScriptedStream();
        await using var root = Session(Linux, rootStream,
            reopen: _ => throw new InvalidOperationException("Must not reconnect a child."),
            openChild: (kind, _) => ValueTask.FromResult(new PersistentShellChannel(childStream, kind)));
        var child = Assert.IsType<SshTargetSession>(await root.OpenChildSessionAsync("child"));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await child.RebootAsync(TimeSpan.FromSeconds(5)));

        Assert.Contains("root SSH session", error.Message, StringComparison.Ordinal);
        Assert.Empty(rootStream.Commands);
        Assert.Empty(childStream.Commands);
        Assert.False(rootStream.IsDisposed);
        Assert.False(childStream.IsDisposed);
    }

    [Fact]
    public async Task RootWithActiveChildCannotRebootButDisposedChildIsAllowed()
    {
        var rootStream = new ScriptedStream(Result(OriginalBoot), Result());
        var childStream = new ScriptedStream();
        var fresh = new ScriptedStream(Result(NewBoot), Result());
        var attempts = 0;
        await using var root = Session(Linux, rootStream, reopen: _ =>
        {
            attempts++;
            return ValueTask.FromResult<ITargetSession>(Session(Linux, fresh));
        }, openChild: (kind, _) => ValueTask.FromResult(new PersistentShellChannel(childStream, kind)));
        await using var child = await root.OpenChildSessionAsync("child");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await root.RebootAsync(TimeSpan.FromSeconds(5)));

        Assert.Contains("active child sessions", error.Message, StringComparison.Ordinal);
        Assert.Empty(rootStream.Commands);
        Assert.Empty(childStream.Commands);
        Assert.False(rootStream.IsDisposed);
        Assert.False(childStream.IsDisposed);
        Assert.Equal(0, attempts);

        await child.DisposeAsync();
        await using var verified = await root.RebootAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, attempts);
        Assert.True(rootStream.IsDisposed);
        Assert.True(childStream.IsDisposed);
        Assert.Equal(1, childStream.DisposeCount);
        Assert.False(fresh.IsDisposed);
    }

    private static SshTargetSession Session(TargetHost target, ScriptedStream stream,
        Func<CancellationToken, ValueTask<ITargetSession>>? reopen = null,
        Func<ShellKind, CancellationToken, ValueTask<PersistentShellChannel>>? openChild = null) =>
        new(target, new PersistentShellChannel(stream, target.Os == TargetOs.Windows ? ShellKind.Pwsh : ShellKind.Sh),
            openChild ?? ((_, _) => throw new InvalidOperationException("Unexpected child session.")), reopenSession: reopen);

    private static Func<string, string> Result(string stdout = "", string stderr = "", int exit = 0) => nonce =>
        $"\u001e{nonce}:out\u001f{stdout}\u001e{nonce}:err\u001f{stderr}\u001e{nonce}:exit:{exit}\u001f";

    // This stream returns protocol frames only; it never executes a shell or contacts a host.
    private sealed class ScriptedStream(params Func<string, string>[] responses) : Stream
    {
        private readonly MemoryStream _output = new();
        public List<string> Commands { get; } = [];
        public bool IsDisposed { get; private set; }
        public Action? OnDispose { get; set; }
        public int DisposeCount { get; private set; }
        public TaskCompletionSource DisposalCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CanRead => !IsDisposed;
        public override bool CanWrite => !IsDisposed;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Write(byte[] buffer, int offset, int count)
        {
            var command = Encoding.UTF8.GetString(buffer, offset, count);
            var nonce = Regex.Match(command, "[0-9A-F]{32}").Value;
            Assert.NotEmpty(nonce);
            Commands.Add(command);
            var response = responses[Commands.Count - 1](nonce);
            _output.SetLength(0);
            _output.Write(Encoding.UTF8.GetBytes(response));
            _output.Position = 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => _output.Read(buffer, offset, count);
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                DisposeCount++;
                IsDisposed = true;
                try
                {
                    OnDispose?.Invoke();
                }
                finally
                {
                    _output.Dispose();
                    DisposalCompleted.TrySetResult();
                }
            }

            base.Dispose(disposing);
        }
    }
}
