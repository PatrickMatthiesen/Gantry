using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;

namespace Gantry.Engine;

internal sealed partial class PipelineRun
{
    private async Task<OperationResult> ReadHostFacts(ReadHostFactsNode node, HostContext host)
    {
        if (Planning && host.Plan.PendingReboot)
        {
            DeferHostFacts(node, host);
            return new OperationResult(PlanDisposition.Deferred, "Pending a prior reboot.");
        }

        var cached = host.RootSession.Facts ??= [];
        if (host.Os == TargetOs.Windows)
            cached.TryAdd(HostFactKind.Distribution, null);

        var missing = node.Outputs.Select(fact => fact.Kind).Distinct()
            .Where(kind => !cached.ContainsKey(kind)).ToArray();
        if (missing.Length > 0)
        {
            var result = await RunCommand(host, HostFactProbe.Command(host.Os, missing),
                "HOST_FACT_PROBE", "The host facts probe returned a nonzero exit code.").ConfigureAwait(false);
            Dictionary<HostFactKind, object?> facts;
            try
            {
                facts = HostFactProbe.Parse(host.Os, missing, result.StandardOutput);
            }
            catch (FormatException)
            {
                throw new StepException("HOST_FACT_OUTPUT", "The host facts probe returned missing or invalid values.");
            }

            foreach (var (kind, value) in facts)
                cached.Add(kind, value);
        }

        foreach (var fact in node.Outputs)
            host.Set(fact.Output, cached[fact.Kind]);
        return OperationResult.NoChange;
    }

    private static void DeferHostFacts(ReadHostFactsNode node, HostContext host)
    {
        foreach (var fact in node.Outputs)
            host.Defer(fact.Output);
    }
}
