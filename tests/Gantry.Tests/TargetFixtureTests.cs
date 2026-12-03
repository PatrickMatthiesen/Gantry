using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Testing;
using Xunit;

namespace Gantry.Tests;

public sealed class TargetFixtureTests
{
    [Fact]
    public async Task FixtureUsesSuppliedInventoryAndInputValuesWithWindowsPaths()
    {
        var environment = new EnvironmentConfig("test")
        {
            Targets = [new TargetHost("windows", "example.invalid", TargetOs.Windows)],
            Inputs = new Dictionary<string, object?> { ["path"] = @"C:\config.bin" }
        };
        var fixture = new PipelineFixture(environment);
        var target = fixture.Target("windows");
        byte[] oldContent = [0xff, 0x00];
        target.WithFile(@"c:/CONFIG.bin", oldContent);
        oldContent[0] = 0;
        target.AssertFile(@"C:\config.bin", new byte[] { 0xff, 0x00 });

        var result = await fixture.ApplyAsync(inputs => PipelineBuilder.Build("binary", pipeline =>
            pipeline.Scope(new AllTargets(), scope => scope.WriteFile(
                scope.Platform.Windows(new PipelineInputs(inputs).Get("path", "")),
                new byte[] { 0, 0xff }, name: "Write binary"))));

        result.AssertSucceeded().AssertChanged("windows", "Write binary");
        target.AssertFile(@"c:/config.bin", new byte[] { 0, 0xff });
    }
}
