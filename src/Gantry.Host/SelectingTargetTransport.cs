using Gantry.Core.Abstractions;
using Gantry.Core.Model;

namespace Gantry.Host;

internal sealed class TargetTransportRegistration(Func<TargetHost, ITargetTransport?> selector, string? protocol = null)
{
    public Func<TargetHost, ITargetTransport?> Selector { get; } = selector;
    public string? Protocol { get; } = protocol;
}

internal sealed record SelectedTargetTransport(ITargetTransport Transport, string? Protocol, bool IsFallback = false);

internal sealed class SelectingTargetTransport(
    IReadOnlyList<TargetTransportRegistration> registrations,
    ITargetTransport? fallback) : IPreflightTargetTransport
{
    internal SelectingTargetTransport(IReadOnlyList<Func<TargetHost, ITargetTransport?>> selectors, ITargetTransport? fallback)
        : this(selectors.Select(selector => new TargetTransportRegistration(selector)).ToArray(), fallback) { }

    public ValueTask<ITargetSession> OpenSessionAsync(TargetHost target, CancellationToken cancellationToken = default) =>
        Select(target, cancellationToken).Transport.OpenSessionAsync(target, cancellationToken);

    public ValueTask<ITargetSession> OpenRunAsSessionAsync(TargetHost target, string user,
        CancellationToken cancellationToken = default) =>
        Select(target, cancellationToken).Transport.OpenRunAsSessionAsync(target, user, cancellationToken);

    public async ValueTask<PreflightTargetSession> OpenPreflightSessionAsync(TargetHost target, CancellationToken cancellationToken)
    {
        var (transport, _, useFallback) = Select(target, cancellationToken);
        return transport is IPreflightTargetTransport reusable && (useFallback || reusable.SupportsReuseWhenSelected)
            ? await reusable.OpenPreflightSessionAsync(target, cancellationToken).ConfigureAwait(false)
            : new(await transport.OpenSessionAsync(target, cancellationToken).ConfigureAwait(false));
    }

    public async ValueTask<ITargetSession> OpenApplySessionAsync(TargetHost target, IAsyncDisposable connection,
        CancellationToken cancellationToken)
    {
        var (transport, _, useFallback) = Select(target, cancellationToken);
        if (transport is IPreflightTargetTransport reusable && (useFallback || reusable.SupportsReuseWhenSelected))
            return await reusable.OpenApplySessionAsync(target, connection, cancellationToken).ConfigureAwait(false);

        await connection.DisposeAsync().ConfigureAwait(false);
        return await transport.OpenSessionAsync(target, cancellationToken).ConfigureAwait(false);
    }

    private SelectedTargetTransport Select(TargetHost target, CancellationToken cancellationToken) =>
        TrySelect(target, cancellationToken) ?? throw new TargetTransportUnavailableException(target.Id);

    internal Func<string?, SelectedTargetTransport?> CreateProbeSelector(TargetHost target, CancellationToken cancellationToken)
    {
        var evaluated = registrations.ToDictionary(registration => registration,
            registration => new Lazy<ITargetTransport?>(() => registration.Selector(target)));
        return protocol => TrySelect(target, cancellationToken, protocol, registration => evaluated[registration].Value);
    }

    private SelectedTargetTransport? TrySelect(TargetHost target, CancellationToken cancellationToken,
        string? protocol = null, Func<TargetTransportRegistration, ITargetTransport?>? evaluate = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        foreach (var registration in registrations)
        {
            if (protocol is not null && !string.Equals(protocol, registration.Protocol, StringComparison.OrdinalIgnoreCase))
                continue;

            cancellationToken.ThrowIfCancellationRequested();
            var selected = evaluate is null ? registration.Selector(target) : evaluate(registration);
            if (selected is not null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return new(selected, registration.Protocol);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return fallback is not null && (protocol is null || string.Equals(protocol, "ssh", StringComparison.OrdinalIgnoreCase))
            ? new(fallback, "ssh", IsFallback: true)
            : null;
    }
}
