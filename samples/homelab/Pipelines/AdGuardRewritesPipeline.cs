using System.Text;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Platform;

namespace Gantry.Samples.Homelab;

public static class AdGuardRewritesPipeline
{
    public const string Name = "adguard-rewrites";

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    internal static Pipeline BuildFromInputs(PipelineInputs inputs)
    {
        var desired = HomelabInputs.Rewrites(inputs, "adGuardRewrites", removals: false);
        var removed = HomelabInputs.Rewrites(inputs, "adGuardRemovals", removals: true);
        var managedDomains = (desired ?? [new DnsRewrite("panel.home.arpa", "")])
            .Select(rewrite => rewrite.Domain.Trim().TrimEnd('.')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (removed is not null && removed.Any(rewrite => managedDomains.Contains(rewrite.Domain.Trim().TrimEnd('.'))))
            throw new PipelineInputException("adGuardRemovals");
        return Build(desired, removed);
    }

    public static Pipeline Build(IReadOnlyList<DnsRewrite>? desired = null, IReadOnlyList<DnsRewrite>? removals = null)
    {
        var managedEntries = desired?.ToArray() ?? [new DnsRewrite("panel.home.arpa", "192.168.1.20")];
        var removedEntries = removals?.ToArray() ?? [];

        return PipelineBuilder.Build(Name, pipeline =>
        {
            var path = pipeline.Platform.Linux("/opt/AdGuardHome/AdGuardHome.yaml");
            var service = pipeline.Platform.Linux(new SystemdServiceSpec("AdGuardHome"));
            pipeline.Scope(new GroupSelector("adguard"), scope =>
            {
                var file = scope.ReadFile(path, "Read AdGuard configuration (redacted)");
                var state = scope.ReadService(service, "Read AdGuard service state");
                var changed = scope.Compute(file, content => Reconcile(content, managedEntries, removedEntries).Changed,
                    "Compare managed DNS rewrites");
                var running = scope.Compute(state, value => value == ServiceState.Running, "Remember running state");

                scope.When(changed, transaction =>
                {
                    var stateKnown = transaction.Compute(state, value => value is ServiceState.Running or ServiceState.Stopped,
                        "Verify AdGuard service state");
                    transaction.Assert(stateKnown, name: "Require a known AdGuard service state");
                    transaction.When(running, stop => stop.ServiceAction(service, ServiceAction.Stop),
                        name: "Stop AdGuard if running");
                    transaction.TransformFile(path, content => Reconcile(content, managedEntries, removedEntries).Content,
                        name: "Reconcile DNS rewrites (redacted)");
                    transaction.When(running, start => start.ServiceAction(service, ServiceAction.Start),
                        name: "Start AdGuard if previously running");
                }, name: "Apply changed rewrites");
            }, dispatch: new DispatchPolicy.Serial(), onFailure: StepBuilder.Rescue(rescue =>
                rescue.ServiceAction(service, ServiceAction.RestoreIfStoppedByRun)), name: "Manage AdGuard rewrites");
        });
    }

    private static (ReadOnlyMemory<byte> Content, bool Changed) Reconcile(
        ReadOnlyMemory<byte>? file, IReadOnlyList<DnsRewrite> desired, IReadOnlyList<DnsRewrite> removals)
    {
        var bytes = file ?? throw new InvalidOperationException("The AdGuard configuration file is missing.");
        var hasBom = bytes.Span.StartsWith(Encoding.UTF8.Preamble);
        var source = Utf8.GetString(hasBom ? bytes.Span[Encoding.UTF8.Preamble.Length..] : bytes.Span);
        var updated = AdGuardReconciler.Reconcile(source, desired, removals);
        if (string.Equals(source, updated, StringComparison.Ordinal))
            return (bytes, false);

        var updatedBytes = Utf8.GetBytes(updated);
        return (hasBom ? [.. Encoding.UTF8.Preamble, .. updatedBytes] : updatedBytes, true);
    }
}
