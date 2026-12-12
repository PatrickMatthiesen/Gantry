using Gantry.Cli;
using Gantry.Core.Abstractions;
using Gantry.Core.Model;
using Gantry.Engine.Testing;
using Gantry.Host;
using Xunit;

namespace Gantry.Tests;

public sealed class HostTransportTests
{
    private static readonly TargetHost Target = new("first", "first.example.test", TargetOs.Linux);

    [Fact]
    public void RegistrationRejectsNullSelectors() =>
        Assert.Throws<ArgumentNullException>(() => GantryHost.CreateBuilder([]).AddTargetTransport(null!));

    [Theory]
    [InlineData("")]
    [InlineData(" ssh")]
    [InlineData("1ssh")]
    [InlineData("ss/h")]
    [InlineData("şsh")]
    public void NamedRegistrationRequiresAProtocolIdentifier(string protocol) =>
        Assert.Throws<ArgumentException>(() => GantryHost.CreateBuilder([]).AddTargetTransport(protocol, _ => null));

    [Fact]
    public void DisablingDefaultSshTransportIsFluent()
    {
        var builder = GantryHost.CreateBuilder([]);
        Assert.Same(builder, builder.DisableDefaultSshTransport());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UsesFallbackWithNoMatchingSelector(bool registerSelector)
    {
        var fallback = new InMemoryTargetTransport();
        var host = fallback.AddHost(Target);
        var selections = 0;
        var transport = new SelectingTargetTransport(registerSelector ? [target =>
        {
            Assert.Same(Target, target);
            selections++;
            return null;
        }] : [], fallback);

        Assert.Equal(0, selections);
        await using var session = await transport.OpenSessionAsync(Target);

        Assert.Equal(registerSelector ? 1 : 0, selections);
        Assert.Same(session, Assert.Single(host.Sessions));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingTransportFailsWithoutFallback(bool registerSelector)
    {
        var selections = 0;
        var transport = new SelectingTargetTransport(registerSelector ? [target =>
        {
            Assert.Same(Target, target);
            selections++;
            return null;
        }] : [], null);

        var error = await Assert.ThrowsAsync<TargetTransportUnavailableException>(
            async () => await transport.OpenSessionAsync(Target));

        Assert.Contains(Target.Id, error.Message);
        Assert.Contains("AddTargetTransport", error.Message);
        Assert.Equal(registerSelector ? 1 : 0, selections);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SelectsFirstMatchInOrderEachTimeASessionIsOpened(bool disableFallback)
    {
        var selected = new InMemoryTargetTransport();
        var host = selected.AddHost(Target);
        List<int> calls = [];
        var transport = new SelectingTargetTransport([
            _ => { calls.Add(1); return null; },
            _ => { calls.Add(2); return selected; },
            _ => throw new InvalidOperationException("Later selectors must not run.")
        ], disableFallback ? null : UnexpectedTransport());

        Assert.Empty(calls);
        await using var first = await transport.OpenSessionAsync(Target);
        await using var second = await transport.OpenSessionAsync(Target);

        Assert.Equal([1, 2, 1, 2], calls);
        Assert.Equal<ITargetSession>([first, second], host.Sessions);
    }

    [Fact]
    public async Task CancellationBeforeSelectionDoesNotInvokeSelectorOrFallback()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var transport = new SelectingTargetTransport([
            _ => throw new InvalidOperationException("Selector must not run.")
        ], UnexpectedTransport());

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await transport.OpenSessionAsync(Target, cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationTakesPrecedenceOverMissingTransport(bool registerSelector)
    {
        using var cancellation = new CancellationTokenSource();
        if (!registerSelector)
            cancellation.Cancel();
        var transport = new SelectingTargetTransport(registerSelector ? [_ =>
        {
            cancellation.Cancel();
            return null;
        }] : [], null);

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await transport.OpenSessionAsync(Target, cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationDuringSelectionStopsBeforeOpeningSession(bool matched)
    {
        using var cancellation = new CancellationTokenSource();
        var transport = new SelectingTargetTransport([
            _ =>
            {
                cancellation.Cancel();
                return matched ? UnexpectedTransport() : null;
            },
            _ => throw new InvalidOperationException("Later selectors must not run.")
        ], UnexpectedTransport());

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await transport.OpenSessionAsync(Target, cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ForwardsCancellationTokenToChosenTransport(bool matched)
    {
        using var cancellation = new CancellationTokenSource();
        var chosen = new DelegateTransport((target, token) =>
        {
            Assert.Same(Target, target);
            Assert.Equal(cancellation.Token, token);
            cancellation.Cancel();
            return ValueTask.FromCanceled<ITargetSession>(token);
        });
        var transport = new SelectingTargetTransport([_ => matched ? chosen : null],
            matched ? UnexpectedTransport() : chosen);

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await transport.OpenSessionAsync(Target, cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SelectorFailureDoesNotTryOtherTransports(bool disableFallback)
    {
        var failure = new InvalidOperationException("Selector failed.");
        var transport = new SelectingTargetTransport([
            _ => throw failure,
            _ => throw new InvalidOperationException("Later selectors must not run.")
        ], disableFallback ? null : UnexpectedTransport());

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await transport.OpenSessionAsync(Target));
        Assert.Same(failure, error);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ConnectionFailureDoesNotTryOtherTransports(bool synchronous, bool disableFallback)
    {
        var failure = new IOException("Connection failed.");
        var chosen = new DelegateTransport((_, _) => synchronous
            ? throw failure : ValueTask.FromException<ITargetSession>(failure));
        var transport = new SelectingTargetTransport([
            _ => chosen,
            _ => throw new InvalidOperationException("Later selectors must not run.")
        ], disableFallback ? null : UnexpectedTransport());

        var error = await Assert.ThrowsAsync<IOException>(async () => await transport.OpenSessionAsync(Target));
        Assert.Same(failure, error);
    }

    private static ITargetTransport UnexpectedTransport() =>
        new DelegateTransport((_, _) => throw new InvalidOperationException("Transport must not open a session."));

    private sealed class DelegateTransport(Func<TargetHost, CancellationToken, ValueTask<ITargetSession>> open) : ITargetTransport
    {
        public ValueTask<ITargetSession> OpenSessionAsync(TargetHost target, CancellationToken cancellationToken = default) =>
            open(target, cancellationToken);
    }
}
