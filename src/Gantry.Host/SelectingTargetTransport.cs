using Gantry.Core.Abstractions;
using Gantry.Core.Model;

namespace Gantry.Cli;

internal sealed class SelectingTargetTransport(
    IReadOnlyList<Func<TargetHost, ITargetTransport?>> selectors,
    ITargetTransport? fallback) : ITargetTransport
{
    public ValueTask<ITargetSession> OpenSessionAsync(TargetHost target, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        foreach (var selector in selectors)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var selected = selector(target);
            if (selected is not null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return selected.OpenSessionAsync(target, cancellationToken);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (fallback is null)
            throw new TargetTransportUnavailableException(target.Id);
        return fallback.OpenSessionAsync(target, cancellationToken);
    }
}
