using Gantry.Core.Abstractions;
using Gantry.Core.Model;

namespace Gantry.Cli;

internal sealed class SelectingTargetTransport(
    IReadOnlyList<Func<TargetHost, ITargetTransport?>> selectors,
    ITargetTransport? fallback) : IPreflightTargetTransport
{
    public ValueTask<ITargetSession> OpenSessionAsync(TargetHost target, CancellationToken cancellationToken = default) =>
        Select(target, cancellationToken, out _).OpenSessionAsync(target, cancellationToken);

    public ValueTask<ITargetSession> OpenRunAsSessionAsync(TargetHost target, string user,
        CancellationToken cancellationToken = default) =>
        Select(target, cancellationToken, out _).OpenRunAsSessionAsync(target, user, cancellationToken);

    public async ValueTask<PreflightTargetSession> OpenPreflightSessionAsync(TargetHost target, CancellationToken cancellationToken)
    {
        var selected = Select(target, cancellationToken, out var useFallback);
        return selected is IPreflightTargetTransport reusable && (useFallback || reusable.SupportsReuseWhenSelected)
            ? await reusable.OpenPreflightSessionAsync(target, cancellationToken).ConfigureAwait(false)
            : new(await selected.OpenSessionAsync(target, cancellationToken).ConfigureAwait(false));
    }

    public async ValueTask<ITargetSession> OpenApplySessionAsync(TargetHost target, IAsyncDisposable connection,
        CancellationToken cancellationToken)
    {
        var selected = Select(target, cancellationToken, out var useFallback);
        if (selected is IPreflightTargetTransport reusable && (useFallback || reusable.SupportsReuseWhenSelected))
            return await reusable.OpenApplySessionAsync(target, connection, cancellationToken).ConfigureAwait(false);

        await connection.DisposeAsync().ConfigureAwait(false);
        return await selected.OpenSessionAsync(target, cancellationToken).ConfigureAwait(false);
    }

    private ITargetTransport Select(TargetHost target, CancellationToken cancellationToken, out bool useFallback)
    {
        ArgumentNullException.ThrowIfNull(target);
        useFallback = false;
        foreach (var selector in selectors)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var selected = selector(target);
            if (selected is not null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return selected;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (fallback is null)
            throw new TargetTransportUnavailableException(target.Id);
        useFallback = true;
        return fallback;
    }
}
