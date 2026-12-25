# Gantry.Testing

Test Gantry pipelines against in-memory targets and secrets.

Add this package to your test project. Build a `PipelineFixture` with `WithTarget` and fake secrets. Use `PlanAsync`, `ApplyAsync` and `AssertIdempotentAsync` to verify your pipeline. Controller callbacks still run locally.

[Gantry documentation](https://github.com/PatrickMatthiesen/Gantry/blob/main/skills/gantry-testing/SKILL.md)
