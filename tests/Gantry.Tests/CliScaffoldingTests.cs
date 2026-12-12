using System.Net;
using System.Text.Json;
using Gantry.Cli;
using Gantry.Engine;
using Spectre.Console;
using Xunit;
using static Gantry.Tests.CliLauncherTests;

namespace Gantry.Tests;

[Collection("CLI launcher builds")]
public sealed class CliScaffoldingTests
{
    [Fact]
    public async Task AddHelpListsSubcommandsAndKeepsOptionsOnTheirOwners()
    {
        var root = await RunHelpAsync();
        Assert.DoesNotMatch(@"(?m)^\s+new\s", root);

        var add = await RunHelpAsync("add");
        foreach (var command in new[] { "project", "module", "package", "template", "skills" })
            Assert.Matches($@"(?m)^\s+{command}\s", add);

        var package = await RunHelpAsync("add", "package");
        Assert.Contains("<NAME>", package);
        Assert.Contains("--version", package);
        Assert.Contains("--solution", package);
        Assert.Contains("--json", package);
        Assert.DoesNotContain("--template", package);

        var init = await RunHelpAsync("init");
        Assert.Contains("--template", init);
        Assert.Contains("--skills", init);
    }

    [Theory]
    [InlineData("add", "Demo.Package", "--version", "1.2.3")]
    [InlineData("add", "--template", "nginx")]
    [InlineData("add", "--skills")]
    [InlineData("new", "project", "billing")]
    public async Task RetiredCreationFormsFailBeforeWriting(params string[] args)
    {
        using var solution = new ScaffoldedSolution();
        var response = await RunFromAsync(solution.Parent, args);
        Assert.NotEqual(0, response.ExitCode);
        Assert.Empty(Directory.GetFileSystemEntries(solution.Parent));
    }

    [Fact]
    public async Task InitCreatesRunnableSolutionAndProtectsExistingFiles()
    {
        using var solution = new ScaffoldedSolution();
        using var init = await RunJsonAsync(solution.Parent, "init", solution.Root, "--name", "Team's solution");
        string[] files =
        [
            "gantry.cs", "gantry.solution.yaml", ".gitignore", "environments/dev.yaml", "environments/prod.yaml",
            "modules/Baseline.cs", "projects/example/pipeline.cs", "projects/example/config.yaml",
            "projects/example/envs/dev.yaml", "projects/example/envs/prod.yaml"
        ];
        Assert.Equal(files.Order(), init.RootElement.GetProperty("result").GetProperty("files").EnumerateArray()
            .Select(file => file.GetString()!.Replace('\\', '/')).Order());
        Assert.All(files, path => Assert.True(File.Exists(solution.PathFor(path)), path));
        Assert.Equal(["bin/", "obj/", ".gantry/"], File.ReadAllLines(solution.PathFor(".gitignore")));

        var manifest = new SolutionLoader().Load(solution.Manifest);
        Assert.Equal("Team's solution", manifest.Name);
        Assert.Equal("dev", manifest.DefaultEnvironment);
        Assert.False(manifest.Environments[0].Protected);
        Assert.True(manifest.Environments[1].Protected);
        Assert.All(manifest.Environments, environment =>
        {
            Assert.Contains("defaultElevate: false", File.ReadAllLines(solution.PathFor($"environments/{environment.Name}.yaml")));
            Assert.False(Assert.Single(environment.ProjectConfigs["example"].Targets).Elevate);
        });

        solution.UseLocalHost();
        using var list = await RunJsonAsync(solution.Root, "list");
        Assert.Equal("example", list.RootElement.GetProperty("pipelines")[0].GetString());
        await VerifyPipelineAsync(solution.Root, "example", "example-01");

        using var checkAll = await RunJsonAsync(solution.Root, "check", "--all");
        Assert.True(checkAll.RootElement.GetProperty("succeeded").GetBoolean());
        var entries = checkAll.RootElement.GetProperty("results").EnumerateArray().ToArray();
        Assert.Equal(new[] { "dev", "prod" }, entries.Select(entry => entry.GetProperty("environment").GetString()).Order());
        Assert.All(entries, entry =>
        {
            Assert.Equal("example", entry.GetProperty("pipeline").GetString());
            Assert.True(entry.GetProperty("succeeded").GetBoolean());
        });
        using var prod = await RunJsonAsync(solution.Root, "show", "example", "--env", "prod");
        Assert.Equal("example-prod-01", Assert.Single(prod.RootElement.GetProperty("targets").EnumerateArray())
            .GetProperty("id").GetString());

        File.AppendAllText(solution.Host, "// Keep this without --force.\n");
        File.AppendAllText(solution.PathFor(".gitignore"), "local.txt\n");
        var devInventory = solution.PathFor("environments/dev.yaml");
        File.WriteAllText(devInventory, File.ReadAllText(devInventory).Replace("defaultElevate: false", "defaultElevate: true", StringComparison.Ordinal));
        var refused = await RunFromAsync(solution.Root, ["init", "--json"]);
        Assert.Equal(1, refused.ExitCode);
        Assert.Contains("--force", refused.Output);
        Assert.Contains("Keep this", File.ReadAllText(solution.Host));
        Assert.Contains("defaultElevate: true", File.ReadAllLines(devInventory));

        using var forced = await RunJsonAsync(solution.Root, "init", "--force");
        Assert.DoesNotContain("Keep this", File.ReadAllText(solution.Host));
        Assert.Contains("local.txt", File.ReadAllLines(solution.PathFor(".gitignore")));
        Assert.Contains("defaultElevate: false", File.ReadAllLines(devInventory));
    }

    [Fact]
    public async Task InitShowsDirectoryChangeBeforeTerminalNextSteps()
    {
        using var solution = new ScaffoldedSolution();
        const string directory = "team's $(starter) solution";
        const string tip = "Use cd to enter the solution directory shown above.";
        var path = Path.Combine(solution.Parent, directory);
        var result = await RunFromAsync(solution.Parent, ["init", directory]);

        Assert.Equal(0, result.ExitCode);
        Assert.True(Directory.Exists(path));
        Assert.Contains($"  {tip}{Environment.NewLine}  gantry list", result.Output);

        var inPlace = await RunFromAsync(path, ["init", "--force"]);
        Assert.Equal(0, inPlace.ExitCode);
        Assert.DoesNotContain(tip, inPlace.Output);
    }

    [Fact]
    public async Task AddProjectAndModulesCompileInTheScaffoldedHost()
    {
        using var solution = new ScaffoldedSolution();
        using var init = await RunJsonAsync(solution.Parent, "init", solution.Root);
        var nested = solution.PathFor("projects/example");
        File.AppendAllText(solution.PathFor("environments/dev.yaml"), """
            targets:
              - id: shared-01
                address: 192.0.2.20
                os: linux
                variables:
                  ip: 192.0.2.20
                  fqdn: shared-01.example.com
            """ + Environment.NewLine);
        File.AppendAllText(solution.PathFor("environments/prod.yaml"), """
            targets:
              - id: billing-02
                address: 192.0.2.30
                os: linux
                groups: [shared]
                variables:
                  ip: 192.0.2.30
                  fqdn: shared-02.example.com
            """ + Environment.NewLine);
        File.AppendAllText(solution.PathFor("projects/example/envs/dev.yaml"), """
              - id: BILLING-03
                address: 192.0.2.40
                os: linux
                groups: [example]
                variables:
                  ip: 192.0.2.40
                  fqdn: existing-03.example.com
            """ + Environment.NewLine);

        using var billing = await RunJsonAsync(nested, "add", "project", "billing");
        Assert.Equal("add project", billing.RootElement.GetProperty("command").GetString());
        Assert.True(File.Exists(solution.PathFor("projects/billing/pipeline.cs")));
        Assert.True(File.Exists(solution.PathFor("projects/billing/config.yaml")));
        Assert.True(File.Exists(solution.PathFor("projects/billing/envs/dev.yaml")));
        Assert.True(File.Exists(solution.PathFor("projects/billing/envs/prod.yaml")));
        Assert.Contains("projects: [example, billing]", File.ReadAllText(solution.Manifest));
        var prod = new SolutionLoader().Load(solution.Manifest).Environments.Single(env => env.Name == "prod");
        var targets = prod.ProjectConfigs["billing"].Targets;
        var shared = Assert.Single(targets, target => target.Id == "billing-02");
        Assert.Equal("192.0.2.30", shared.Address);
        Assert.Equal(["shared"], shared.Groups);
        Assert.Equal("billing-04", Assert.Single(targets, target => target.Groups.Contains("billing")).Id);
        var prodOverlay = File.ReadAllText(solution.PathFor("projects/billing/envs/prod.yaml"));

        var repeated = await RunFromAsync(nested, ["add", "project", "billing", "--json"]);
        Assert.Equal(1, repeated.ExitCode);
        Assert.Contains("--force", repeated.Output);

        using var reapply = await RunJsonAsync(nested, "add", "project", "billing", "--force");
        Assert.Equal(prodOverlay, File.ReadAllText(solution.PathFor("projects/billing/envs/prod.yaml")));
        var registration = """.AddPipeline("billing", BillingProject.Build, project: "billing")""";
        var host = File.ReadAllText(solution.Host);
        Assert.Single(host.Split('\n'), line => line.Contains(registration, StringComparison.Ordinal));
        Assert.Contains(registration + Environment.NewLine + "    .RunAsync()", host);

        using var nginx = await RunJsonAsync(solution.Parent, "add", "module", "nginx", "--solution", solution.Manifest);
        using var adguard = await RunJsonAsync(nested, "add", "module", "adguard", "--folder");
        Assert.Contains("static class NginxModule", File.ReadAllText(solution.PathFor("modules/Nginx.cs")));
        Assert.Contains("static class AdguardModule", File.ReadAllText(solution.PathFor("modules/adguard/AdguardModule.cs")));

        Assert.False(Directory.Exists(solution.PathFor("obj")));
        solution.UseLocalHost();
        await VerifyPipelineAsync(nested, "billing", "billing-01");
        using var existing = await RunJsonAsync(nested, "show", "example", "--target", "billing-03");
        Assert.Equal("BILLING-03", Assert.Single(existing.RootElement.GetProperty("targets").EnumerateArray())
            .GetProperty("id").GetString());

        using var checkAll = await RunJsonAsync(solution.Root, "check", "--all");
        Assert.True(checkAll.RootElement.GetProperty("succeeded").GetBoolean());
        var entries = checkAll.RootElement.GetProperty("results").EnumerateArray().ToArray();
        Assert.Equal(new[] { ("billing", "dev"), ("billing", "prod"), ("example", "dev"), ("example", "prod") },
            entries.Select(entry => (entry.GetProperty("pipeline").GetString()!, entry.GetProperty("environment").GetString()!)).Order());
        Assert.All(entries, entry =>
        {
            Assert.True(entry.GetProperty("succeeded").GetBoolean());
            Assert.DoesNotContain(entry.GetProperty("diagnostics").EnumerateArray(),
                diagnostic => diagnostic.GetProperty("severity").GetString() == "error");
        });
    }

    [Theory]
    [InlineData("../other")]
    [InlineData("path/nested")]
    [InlineData("path\\nested")]
    [InlineData("1starts-with-digit")]
    [InlineData("name with spaces")]
    [InlineData("CON")]
    public async Task NewRejectsInvalidNames(string name)
    {
        using var solution = new ScaffoldedSolution();
        var result = await RunFromAsync(solution.Parent, ["add", "project", name, "--json"]);
        Assert.Equal(1, result.ExitCode);
        using var json = JsonDocument.Parse(result.Output);
        Assert.False(json.RootElement.GetProperty("success").GetBoolean());
        Assert.Contains("name", json.RootElement.GetProperty("error").GetString()!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AddProjectPreservesBlockListAndUsesInventoryFilenamesWithoutDefault()
    {
        using var solution = new ScaffoldedSolution();
        Directory.CreateDirectory(solution.Root);
        File.WriteAllText(solution.Manifest, """
            name: test
            environments: [staging.yaml, production]
            projects: # keep list comment
              - existing # keep project comment
            defaults: { shared: true }
            """.ReplaceLineEndings("\r\n"));
        File.WriteAllText(solution.PathFor("staging.yaml"), "name: display-name\n");
        Directory.CreateDirectory(solution.PathFor("production"));
        File.WriteAllText(solution.PathFor("production/env.yaml"), "name: another-display-name\n");

        using var response = await RunJsonAsync(solution.Root, "add", "project", "BillingApi");
        Assert.True(File.Exists(solution.PathFor("projects/billing-api/envs/staging.yaml")));
        Assert.True(File.Exists(solution.PathFor("projects/billing-api/envs/production.yaml")));
        Assert.False(File.Exists(solution.PathFor("projects/billing-api/envs/display-name.yaml")));
        Assert.False(File.Exists(solution.PathFor("projects/billing-api/envs/another-display-name.yaml")));
        Assert.All(new SolutionLoader().Load(solution.Manifest).Environments, environment =>
        {
            var target = Assert.Single(environment.ProjectConfigs["billing-api"].Targets);
            Assert.Equal(["billing-api"], target.Groups);
        });
        Assert.Contains("  - existing # keep project comment\r\n  - billing-api\r\ndefaults:", File.ReadAllText(solution.Manifest));
        var steps = response.RootElement.GetProperty("result").GetProperty("nextSteps");
        Assert.Contains(""".AddPipeline("billing-api", BillingApiProject.Build, project: "billing-api")""",
            steps[0].GetString());
    }

    [Fact]
    public async Task AddProjectUsesDevOverlayWhenNoEnvironmentsExist()
    {
        using var solution = new ScaffoldedSolution();
        Directory.CreateDirectory(solution.Root);
        File.WriteAllText(solution.Manifest, "name: test\n");

        using var response = await RunJsonAsync(solution.Root, "add", "project", "billing");
        Assert.True(File.Exists(solution.PathFor("projects/billing/envs/dev.yaml")));
    }

    [Theory]
    [InlineData("environments/dev.yaml", false)]
    [InlineData("projects/example/envs/prod.yaml", false)]
    [InlineData("projects/example/envs/prod.yaml", true)]
    public async Task AddProjectRejectsGroupCollisionsWithoutChangingFiles(string collisionFile, bool existingProject)
    {
        using var solution = new ScaffoldedSolution();
        using var init = await RunJsonAsync(solution.Parent, "init", solution.Root);
        if (existingProject)
        {
            using var billing = await RunJsonAsync(solution.Root, "add", "project", "billing");
            File.AppendAllText(solution.PathFor("projects/billing/pipeline.cs"), "// Preserve customized pipeline\n");
        }

        var path = solution.PathFor(collisionFile);
        if (collisionFile == "environments/dev.yaml")
        {
            File.AppendAllText(path, """
                targets:
                  - id: shared-01
                    address: 192.0.2.20
                    os: linux
                    groups: [billing]
                    variables:
                      ip: 192.0.2.20
                      fqdn: shared-01.example.com
                """ + Environment.NewLine);
        }
        else
        {
            File.WriteAllText(path, File.ReadAllText(path).Replace("groups: [example]", "groups: [example, billing]"));
        }

        var before = Directory.GetFiles(solution.Root, "*", SearchOption.AllDirectories)
            .ToDictionary(file => file, File.ReadAllText);
        foreach (var force in existingProject ? new[] { true } : new[] { false, true })
        {
            string[] args = force ? ["add", "project", "billing", "--force", "--json"] : ["add", "project", "billing", "--json"];
            var result = await RunFromAsync(solution.Root, args);
            Assert.Equal(1, result.ExitCode);
            using var json = JsonDocument.Parse(result.Output);
            Assert.False(json.RootElement.GetProperty("success").GetBoolean());
            var error = json.RootElement.GetProperty("error").GetString()!;
            Assert.Contains("group", error, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("billing", error, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("choose another project name", error, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(existingProject, Directory.Exists(solution.PathFor("projects/billing")));
            Assert.Equal(before.Keys.Order(), Directory.GetFiles(solution.Root, "*", SearchOption.AllDirectories).Order());
            Assert.All(before, file => Assert.Equal(file.Value, File.ReadAllText(file.Key)));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AddProjectForceRejectsCollisionInLegacyProject(bool partialProject)
    {
        using var solution = new ScaffoldedSolution();
        Directory.CreateDirectory(solution.PathFor("environments/prod/billing"));
        File.WriteAllText(solution.Manifest, "name: test\nenvironments: [environments/prod]\n");
        File.WriteAllText(solution.PathFor("environments/prod/env.yaml"), "name: prod\n");
        File.WriteAllText(solution.PathFor("environments/prod/billing/config.yaml"), """
            targets:
              - id: legacy-01
                address: 192.0.2.20
                os: linux
                groups: [billing]
            """);
        if (partialProject)
        {
            Directory.CreateDirectory(solution.PathFor("projects/billing/envs"));
            File.WriteAllText(solution.PathFor("projects/billing/envs/dev.yaml"), "inputs: {}\n");
        }

        var before = Directory.GetFiles(solution.Root, "*", SearchOption.AllDirectories)
            .ToDictionary(file => file, File.ReadAllText);
        var result = await RunFromAsync(solution.Root, ["add", "project", "billing", "--force", "--json"]);
        Assert.Equal(1, result.ExitCode);
        using var json = JsonDocument.Parse(result.Output);
        Assert.Contains("Group 'billing' is already used by existing targets", json.RootElement.GetProperty("error").GetString());
        Assert.Equal(before.Keys.Order(), Directory.GetFiles(solution.Root, "*", SearchOption.AllDirectories).Order());
        Assert.All(before, file => Assert.Equal(file.Value, File.ReadAllText(file.Key)));
    }

    [Fact]
    public async Task AddProjectAddsYamlStringToEmptyProjectList()
    {
        using var solution = new ScaffoldedSolution();
        Directory.CreateDirectory(solution.Root);
        File.WriteAllText(solution.Manifest, "name: test\nenvironments: [dev.yaml]\nprojects: [] # keep comment\n");
        File.WriteAllText(solution.PathFor("dev.yaml"), "name: dev\n");

        using var response = await RunJsonAsync(solution.Root, "add", "project", "null");
        Assert.Contains("projects: ['null'] # keep comment", File.ReadAllText(solution.Manifest));
        var manifest = new SolutionLoader().Load(solution.Manifest);
        Assert.Equal(["null"], manifest.PipelineProjects);
        var target = Assert.Single(Assert.Single(manifest.Environments).ProjectConfigs["null"].Targets);
        Assert.Equal("null-01", target.Id);
        Assert.Equal(["null"], target.Groups);
        Assert.True(File.Exists(solution.PathFor("projects/null/envs/dev.yaml")));
    }

    [Fact]
    public async Task AddUsesCurrentDirectoryWhenThereIsNoManifest()
    {
        using var solution = new ScaffoldedSolution();
        Directory.CreateDirectory(solution.Root);
        File.WriteAllText(solution.Host, "#!/usr/bin/env dotnet\n// #:package Demo@1.0.0\nreturn 0;\n");

        using var result = await RunJsonAsync(solution.Root, "add", "package", "Demo", "--version", "2.0.0");
        Assert.Equal("add package", result.RootElement.GetProperty("command").GetString());
        Assert.Equal(["#!/usr/bin/env dotnet", "#:package Demo@2.0.0", "// #:package Demo@1.0.0", "return 0;"],
            File.ReadAllLines(solution.Host));
    }

    [Fact]
    public async Task AddResolvesStableVersionAndUpdatesExistingDirectiveWithoutRewritingItOnRepeat()
    {
        using var solution = new ScaffoldedSolution();
        Directory.CreateDirectory(solution.Root);
        File.WriteAllText(solution.Manifest, "name: test\n");
        var original = """
            #!/usr/bin/env dotnet
            #:package Existing.Dependency@3.4.5
            #:include modules/**/*.cs
            using System;
            """.ReplaceLineEndings("\r\n") + "\r\n";
        File.WriteAllText(solution.Host, original);
        using var handler = new VersionIndexHandler("""{"versions":["2.0.0-preview.20","1.10.0","1.9.0"]}""");
        using var http = new HttpClient(handler);

        using var first = await AddAsync(solution, http, "Demo.Dependency");
        Assert.Equal("1.10.0", first.RootElement.GetProperty("result").GetProperty("version").GetString());
        Assert.Equal(new Uri("https://api.nuget.org/v3-flatcontainer/demo.dependency/index.json"), handler.Request);
        Assert.Equal(1, handler.Calls);
        var expected = original.Replace("using System;", "#:package Demo.Dependency@1.10.0\r\nusing System;");
        Assert.Equal(expected, File.ReadAllText(solution.Host));

        using var second = await AddAsync(solution, http, "demo.dependency", "2.0.0");
        Assert.Equal(expected.Replace("@1.10.0", "@2.0.0"), File.ReadAllText(solution.Host));
        using var repeated = await AddAsync(solution, http, "Demo.Dependency", "2.0.0");
        Assert.Empty(repeated.RootElement.GetProperty("result").GetProperty("files").EnumerateArray());
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task AddUsesHighestPrereleaseWhenNoStableVersionExists()
    {
        using var solution = new ScaffoldedSolution();
        Directory.CreateDirectory(solution.Root);
        File.WriteAllText(solution.Host, "return 0;\n");
        File.WriteAllText(solution.Manifest, "name: test\n");
        using var handler = new VersionIndexHandler("""{"versions":["2.0.0-rc.10","2.0.0-rc.9","1.0.0-rc.99"]}""");
        using var http = new HttpClient(handler);

        using var result = await AddAsync(solution, http, "Demo");
        Assert.Equal("#:package Demo@2.0.0-rc.10", File.ReadLines(solution.Host).First());
    }

    [Theory]
    [InlineData("Bad/Package")]
    [InlineData("Bad\\Package")]
    [InlineData("Bad\nPackage")]
    [InlineData("Bad Package")]
    [InlineData("../Bad")]
    public async Task AddRejectsInvalidPackageIds(string package)
    {
        using var solution = new ScaffoldedSolution();
        using var handler = new VersionIndexHandler("""{"versions":["1.0.0"]}""");
        using var http = new HttpClient(handler);
        using var json = await AddAsync(solution, http, package, expectedExitCode: 1);
        Assert.Contains("package ID", json.RootElement.GetProperty("error").GetString());
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData(""".AddPipeline("billing", ExampleProject.Build, project: "example")""")]
    [InlineData(""".AddPipeline("billing", Legacy.BillingProject.Build, project: "billing")""")]
    public async Task AddProjectFailsWhenPipelineNameIsAlreadyBoundToDifferentRegistration(string existingRegistration)
    {
        using var solution = new ScaffoldedSolution();
        using var init = await RunJsonAsync(solution.Parent, "init", solution.Root);
        var hostBefore = File.ReadAllText(solution.Host)
            .Replace(""".AddPipeline("example", ExampleProject.Build, project: "example")""", existingRegistration);
        File.WriteAllText(solution.Host, hostBefore);
        var manifestBefore = File.ReadAllText(solution.Manifest);

        var result = await RunFromAsync(solution.Root, ["add", "project", "billing", "--json"]);
        Assert.Equal(1, result.ExitCode);
        using var json = JsonDocument.Parse(result.Output);
        Assert.False(json.RootElement.GetProperty("success").GetBoolean());
        Assert.Contains("already registered", json.RootElement.GetProperty("error").GetString()!, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(solution.PathFor("projects/billing")));
        Assert.Equal(hostBefore, File.ReadAllText(solution.Host));
        Assert.Equal(manifestBefore, File.ReadAllText(solution.Manifest));
    }

    [Fact]
    public async Task AddProjectMatchesPipelineNameCaseSensitively()
    {
        using var solution = new ScaffoldedSolution();
        using var init = await RunJsonAsync(solution.Parent, "init", solution.Root);
        var hostBefore = File.ReadAllText(solution.Host)
            .Replace(""".AddPipeline("example", ExampleProject.Build, project: "example")""",
                """.AddPipeline("BILLING", BillingProject.Build, project: "billing")""");
        File.WriteAllText(solution.Host, hostBefore);

        using var created = await RunJsonAsync(solution.Root, "add", "project", "billing");
        var hostAfter = File.ReadAllText(solution.Host);
        Assert.Contains(""".AddPipeline("BILLING", BillingProject.Build, project: "billing")""", hostAfter);
        Assert.Contains(""".AddPipeline("billing", BillingProject.Build, project: "billing")""", hostAfter);
    }

    [Fact]
    public async Task AddAndNewProjectRespectConfiguredCsHostOverLeftoverGantryCs()
    {
        using var solution = new ScaffoldedSolution();
        using var init = await RunJsonAsync(solution.Parent, "init", solution.Root);
        var opsHost = solution.PathFor("ops.cs");
        File.Copy(solution.Host, opsHost);
        File.WriteAllText(solution.Host, "// leftover gantry.cs\nreturn 0;\n");
        File.WriteAllText(solution.Manifest,
            File.ReadAllText(solution.Manifest).Replace("host: gantry.cs", "host: ops.cs", StringComparison.Ordinal));

        using var addResult = await RunJsonAsync(solution.Root, "add", "package", "Demo.Package", "--version", "2.0.0");
        Assert.Contains("ops.cs", addResult.RootElement.GetProperty("result").GetProperty("message").GetString()!);
        Assert.Equal(["ops.cs"], addResult.RootElement.GetProperty("result").GetProperty("files").EnumerateArray()
            .Select(file => file.GetString()!.Replace('\\', '/')).ToArray());
        Assert.Contains("#:package Demo.Package@2.0.0", File.ReadAllText(opsHost));
        Assert.Equal("// leftover gantry.cs\nreturn 0;\n", File.ReadAllText(solution.Host));

        using var projectResult = await RunJsonAsync(solution.Root, "add", "project", "billing");
        Assert.Contains(""".AddPipeline("billing", BillingProject.Build, project: "billing")""", File.ReadAllText(opsHost));
        Assert.Equal("// leftover gantry.cs\nreturn 0;\n", File.ReadAllText(solution.Host));
    }

    [Fact]
    public async Task AddRejectsCsprojHostInsteadOfEditingLeftoverGantryCs()
    {
        using var solution = new ScaffoldedSolution();
        Directory.CreateDirectory(solution.Root);
        File.WriteAllText(solution.Host, "// leftover gantry.cs\nreturn 0;\n");
        File.WriteAllText(solution.Manifest, "name: test\nhost: src/Ops.csproj\n");

        var expectedFromRoot = Path.Combine("src", "Ops.csproj");
        var result = await RunFromAsync(solution.Root, ["add", "package", "Demo.Package", "--version", "2.0.0", "--json"]);
        Assert.Equal(1, result.ExitCode);
        using var json = JsonDocument.Parse(result.Output);
        Assert.False(json.RootElement.GetProperty("success").GetBoolean());
        Assert.Contains($"dotnet add {expectedFromRoot} package Demo.Package", json.RootElement.GetProperty("error").GetString()!);
        Assert.Equal("// leftover gantry.cs\nreturn 0;\n", File.ReadAllText(solution.Host));

        var expectedFromParent = Path.Combine("starter solution", "src", "Ops.csproj");
        var fromParent = await RunFromAsync(solution.Parent, ["add", "package", "Demo.Package", "--version", "2.0.0", "--solution", solution.Manifest, "--json"]);
        Assert.Equal(1, fromParent.ExitCode);
        using var parentJson = JsonDocument.Parse(fromParent.Output);
        Assert.Contains($"dotnet add \"{expectedFromParent}\" package Demo.Package", parentJson.RootElement.GetProperty("error").GetString()!);
    }

    private static async Task<string> RunHelpAsync(params string[] args)
    {
        using var terminal = new StringWriter();
        var exitCode = await ProjectLauncher.RunAsync([.. args, "--help"], console: CreatePlainConsole(terminal));
        Assert.Equal(0, exitCode);
        return terminal.ToString();
    }

    private static IAnsiConsole CreatePlainConsole(TextWriter terminal) =>
        AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Enrichment = new ProfileEnrichment { UseDefaultEnrichers = false },
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(terminal)
        });

    private static async Task<JsonDocument> AddAsync(ScaffoldedSolution solution, HttpClient http, string package,
        string? version = null, int expectedExitCode = 0)
    {
        using var terminal = new StringWriter();
        using var output = new StringWriter();
        string[] args = ["add", "package", package, "--solution", solution.Manifest, "--json"];
        if (version is not null)
            args = [.. args, "--version", version];

        var exitCode = await ProjectLauncher.RunAsync(args, http, CreatePlainConsole(terminal), output);
        Assert.True(exitCode == expectedExitCode, $"{terminal}\n{output}");
        return JsonDocument.Parse(output.ToString());
    }

    private static async Task VerifyPipelineAsync(string root, string pipeline, string target)
    {
        using var shown = await RunJsonAsync(root, "show", pipeline);
        Assert.Equal(pipeline, shown.RootElement.GetProperty("pipeline").GetString());
        Assert.Equal(target, Assert.Single(shown.RootElement.GetProperty("targets").EnumerateArray())
            .GetProperty("id").GetString());
        using var checkedResult = await RunJsonAsync(root, "check", pipeline, "--explain");
        Assert.True(checkedResult.RootElement.GetProperty("succeeded").GetBoolean());
        Assert.Contains(checkedResult.RootElement.GetProperty("provenance").EnumerateArray(),
            value => value.GetProperty("key").GetString() == "dnsDomain");
    }

    private static async Task<JsonDocument> RunJsonAsync(string root, params string[] args)
    {
        var result = await RunFromAsync(root, [.. args, "--json"]);
        Assert.True(result.ExitCode == 0, $"Exit code {result.ExitCode}\n{result.Error}\n{result.Output}");
        return JsonDocument.Parse(result.Output);
    }

    private sealed class ScaffoldedSolution : IDisposable
    {
        private readonly DirectoryInfo _temporary = Directory.CreateTempSubdirectory("gantry-scaffold-");

        public string Parent => _temporary.FullName;
        public string Root => Path.GetFullPath("starter solution", Parent);
        public string Host => PathFor("gantry.cs");
        public string Manifest => PathFor("gantry.solution.yaml");

        public string PathFor(string relativePath) => Path.GetFullPath(relativePath, Root);

        public void UseLocalHost()
        {
            var local = Path.GetFullPath(Path.Combine("src", "Gantry.Host", "Gantry.Host.csproj"), FindRepoRoot());
            var lines = File.ReadAllLines(Host);
            var package = Assert.Single(lines, line => line.StartsWith("#:package Gantry.Host@", StringComparison.Ordinal));
            File.WriteAllLines(Host, lines.Select(line => line == package ? $"#:project {local}" : line));
            File.WriteAllText(PathFor("NuGet.Config"), """
                <configuration><packageSources><clear /></packageSources></configuration>
                """);
        }

        public void Dispose() => _temporary.Delete(recursive: true);
    }

    private sealed class VersionIndexHandler(string index) : HttpMessageHandler
    {
        public Uri? Request { get; private set; }
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request.RequestUri;
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(index) });
        }
    }
}
