using Gantry.Core.Model;

namespace Gantry.Core.Abstractions;

// Used only for the initial target connection in an apply's two internal phases.
internal interface IPreflightTargetTransport : ITargetTransport
{
    bool SupportsReuseWhenSelected => false;

    ValueTask<PreflightTargetSession> OpenPreflightSessionAsync(TargetHost target, CancellationToken cancellationToken);

    ValueTask<ITargetSession> OpenApplySessionAsync(TargetHost target, IAsyncDisposable connection,
        CancellationToken cancellationToken);
}

// The session owns its channels. The apply request owns the optional, idempotently disposable one-use handoff.
internal readonly record struct PreflightTargetSession(ITargetSession Session, IAsyncDisposable? Connection = null);
