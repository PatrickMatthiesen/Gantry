using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Host;

namespace Gantry.Samples.Homelab;

internal static class HomelabPipelines
{
    public static GantryHostBuilder CreateBuilder(string[] args) =>
        GantryHost.CreateBuilder(args)
            .AddPipeline(AdGuardRewritesPipeline.Name, WithSchema(AdGuardRewritesPipeline.BuildFromInputs), project: "adguard")
            .AddPipeline(MetricsServicePipeline.Name, WithSchema(MetricsServicePipeline.BuildFromInputs), project: "metrics")
            .AddPipeline(PelicanUpdatePipeline.Name, WithSchema(PelicanUpdatePipeline.BuildFromInputs), project: "pelican")
            .AddPipeline(SharePointSessionPipeline.Name, WithSchema(SharePointSessionPipeline.BuildFromInputs), project: "sharepoint");

    private static Func<IReadOnlyDictionary<string, object?>, Pipeline> WithSchema(Func<PipelineInputs, Pipeline> build) =>
        inputs => build(new PipelineInputs(inputs)) with { Inputs = HomelabInputs.Schema };
}
