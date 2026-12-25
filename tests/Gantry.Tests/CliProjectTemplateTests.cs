using System.Text;
using System.Text.Json;
using Xunit;
using static Gantry.Tests.CliLauncherTests;

namespace Gantry.Tests;

[Collection("CLI launcher builds")]
public sealed class CliProjectTemplateTests
{
    [Fact]
    public async Task CatalogIsAvailableWithoutASolution()
    {
        using var solution = new TemplateSolution();
        using var json = await RunJsonAsync(solution.Parent, "templates");
        var templates = json.RootElement.GetProperty("result").GetProperty("templates").EnumerateArray().ToArray();
        Assert.Equal(["backups", "docker", "monitoring", "nginx"],
            templates.Select(template => template.GetProperty("name").GetString()));
        Assert.All(templates, template =>
        {
            Assert.Equal("csharp", template.GetProperty("language").GetString());
            Assert.False(string.IsNullOrWhiteSpace(template.GetProperty("description").GetString()));
        });
        Assert.Equal("Gantry.Modules.Docker", templates[1].GetProperty("packages")[0].GetString());

        var text = await RunFromAsync(solution.Parent, ["templates"]);
        Assert.Equal(0, text.ExitCode);
        Assert.Contains("nginx (csharp)", text.Output);
        var help = await RunFromAsync(solution.Parent, ["templates", "--help"]);
        Assert.Equal(0, help.ExitCode);
        Assert.Contains("update", help.Output);

        var invalidUpdate = await RunFromAsync(solution.Parent, ["templates", "update", "--invalid-option", "--json"]);
        Assert.Equal(1, invalidUpdate.ExitCode);
        using var error = JsonDocument.Parse(invalidUpdate.Output);
        Assert.Equal("templates update", error.RootElement.GetProperty("command").GetString());
        Assert.False(Directory.Exists(solution.Root));
    }

    [Fact]
    public async Task ComposedTemplatesBuildAndKeepTheStarterProject()
    {
        using var solution = new TemplateSolution();
        using var init = await RunJsonAsync(solution.Parent, "init", solution.Root, "--template", "nginx,docker",
            "--template", "NGINX");
        File.AppendAllText(solution.Host, "// Keep host comment\n");
        File.AppendAllText(solution.Manifest, "# Keep inventory comment\n");
        using var add = await RunJsonAsync(solution.Parent, "add", "template", "monitoring, backups,monitoring",
            "--solution", solution.Manifest);
        Assert.Equal("add template", add.RootElement.GetProperty("command").GetString());

        var host = File.ReadAllText(solution.Host);
        Assert.Contains("// Keep host comment", host);
        Assert.Contains("# Keep inventory comment", File.ReadAllText(solution.Manifest));
        Assert.Contains("projects: [example, nginx, docker, monitoring, backups]", File.ReadAllText(solution.Manifest));
        Assert.Single(File.ReadLines(solution.Host), line => line == "#:include projects/**/*.cs");
        var version = Assert.Single(File.ReadLines(solution.Host), line => line.StartsWith("#:package Gantry.Host@"))[
            "#:package Gantry.Host@".Length..];
        foreach (var package in new[] { "Gantry.Modules.Apt", "Gantry.Modules.Docker", "Gantry.Modules.Linux" })
            Assert.Single(File.ReadLines(solution.Host), line => line == $"#:package {package}@{version}");
        Assert.Contains("defaultElevate: false", File.ReadLines(solution.PathFor("environments/dev.yaml")));
        foreach (var name in new[] { "backups", "docker", "monitoring", "nginx" })
        {
            foreach (var file in new[] { "pipeline.cs", "config.yaml" })
            {
                var source = Path.Combine(FindRepoRoot(), "templates", name, file);
                Assert.Equal(File.ReadAllText(source).ReplaceLineEndings(),
                    File.ReadAllText(solution.PathFor($"projects/{name}/{file}")));
            }
        }

        solution.UseLocalProjects();
        using var list = await RunJsonAsync(solution.Root, "list");
        string[] names = ["backups", "docker", "example", "monitoring", "nginx"];
        Assert.Equal(names, list.RootElement.GetProperty("pipelines").EnumerateArray().Select(pipeline => pipeline.GetString()).Order());
        using var check = await RunJsonAsync(solution.Root, "check", "--all");
        var results = check.RootElement.GetProperty("results").EnumerateArray().ToArray();
        Assert.Equal(names.SelectMany(name => new[] { (name, "dev"), (name, "prod") }),
            results.Select(result => (result.GetProperty("pipeline").GetString()!, result.GetProperty("environment").GetString()!))
                .Order());
        Assert.All(results, result => Assert.True(result.GetProperty("succeeded").GetBoolean(), result.ToString()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ForceInitProtectsTemplateFilesWithOrWithoutManifestEntry(bool registered)
    {
        using var solution = new TemplateSolution();
        using var init = await RunJsonAsync(solution.Parent, "init", "homelab", "--template", "nginx");
        if (!registered)
        {
            File.WriteAllText(solution.Manifest, File.ReadAllText(solution.Manifest).Replace("[example, nginx]", "[example]"));
        }

        File.WriteAllText(solution.PathFor(".gitignore"), "local.txt\n");
        var before = solution.Snapshot();

        var error = await RunErrorAsync(solution.Root, "init", "--force");

        Assert.Contains("--force", error);
        Assert.Contains(registered ? "manifest registers project 'nginx'" : "project directory 'projects/nginx' exists", error);
        AssertSnapshot(solution, before);
    }

    [Theory]
    [InlineData("projects", "yaml")]
    [InlineData("pipelineProjects", "yaml")]
    [InlineData("projects", "yml")]
    public async Task ForceInitProtectsManifestProjectsWithoutDirectories(string projectList, string extension)
    {
        using var solution = new TemplateSolution();
        using var init = await RunJsonAsync(solution.Parent, "init", "homelab");
        File.Delete(solution.Manifest);
        File.WriteAllText(solution.PathFor($"gantry.solution.{extension}"),
            $"name: homelab\n{projectList}:\n  - example\n  - external/billing.csproj\n");
        var before = solution.Snapshot();

        var error = await RunErrorAsync(solution.Root, "init", "--force");

        Assert.Contains(projectList == "projects" ? "external/billing.csproj" : "Unknown YAML field", error);
        AssertSnapshot(solution, before);
    }

    [Fact]
    public async Task ExistingProjectFileStopsTheWholeBatch()
    {
        using var solution = new TemplateSolution();
        using var init = await RunJsonAsync(solution.Parent, "init", solution.Root);
        var userFile = solution.PathFor("projects/backups/pipeline.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(userFile)!);
        File.WriteAllText(userFile, "// User's backup pipeline\n");
        var before = solution.Snapshot();

        var error = await RunErrorAsync(solution.Root, "add", "template", "monitoring,backups");
        Assert.Contains("backups", error);
        AssertSnapshot(solution, before);

        error = await RunErrorAsync(solution.Root, "init", "--force", "--template", "nginx,backups");
        Assert.Contains("backups", error);
        AssertSnapshot(solution, before);
    }

    [Fact]
    public async Task ExistingPipelineRegistrationStopsTheWholeBatch()
    {
        using var solution = new TemplateSolution();
        using var init = await RunJsonAsync(solution.Parent, "init", solution.Root);
        File.WriteAllText(solution.Host, File.ReadAllText(solution.Host).Replace("    .RunAsync()",
            """    .AddPipeline("docker", ExampleProject.Build, project: "example")""" + Environment.NewLine + "    .RunAsync()"));
        var before = solution.Snapshot();

        var error = await RunErrorAsync(solution.Root, "add", "template", "backups,docker");
        Assert.Contains("Pipeline 'docker' is already registered", error);
        AssertSnapshot(solution, before);
    }

    [Theory]
    [InlineData("nginx,unknown", "Unknown template 'unknown'")]
    [InlineData("nginx,,docker", "Supply a template name")]
    public async Task InvalidTemplateSelectionDoesNotCreateTheSolution(string selection, string message)
    {
        using var solution = new TemplateSolution();
        var error = await RunErrorAsync(solution.Parent, "init", solution.Root, "--template", selection);
        Assert.Contains(message, error);
        Assert.False(Directory.Exists(solution.Root));
    }

    [Fact]
    public async Task TemplateAndPackageSubcommandsRejectEachOthersOptions()
    {
        using var solution = new TemplateSolution();
        using var init = await RunJsonAsync(solution.Parent, "init", solution.Root);
        var before = solution.Snapshot();

        Assert.Contains("Invalid command arguments", await RunErrorAsync(solution.Root, "add", "package", "Demo.Package", "--template", "nginx"));
        Assert.Contains("Invalid command arguments", await RunErrorAsync(solution.Root, "add", "template", "nginx", "--version", "1.2.3"));
        AssertSnapshot(solution, before);

        using var package = await RunJsonAsync(solution.Root, "add", "package", "Demo.Package", "--version", "1.2.3");
        Assert.Equal("Demo.Package", package.RootElement.GetProperty("result").GetProperty("package").GetString());
        Assert.Contains("#:package Demo.Package@1.2.3", File.ReadAllLines(solution.Host));
    }

    [Theory]
    [InlineData("")]
    [InlineData("projects: # keep list\r\n  - example # keep entry\r\n")]
    public async Task AddPreservesManifestAndPinnedDependency(string projectList)
    {
        using var solution = new TemplateSolution();
        Directory.CreateDirectory(solution.Root);
        File.WriteAllText(solution.Manifest, $"---\r\nname: homelab\r\nhost: app.cs\r\n{projectList}...\r\n", Encoding.UTF8);
        var host = solution.PathFor("app.cs");
        File.WriteAllText(host, """
            #:package Gantry.Host@0.3.0
            #:package gantry.modules.apt@0.3.1
            using Gantry.Host;

            var builder = GantryHost.CreateBuilder(args);
            return await builder.RunAsync(); // keep comment
            """.ReplaceLineEndings("\r\n"));

        using var added = await RunJsonAsync(solution.Root, "add", "template", "nginx");
        var updated = File.ReadAllText(host);
        Assert.Contains("#:package gantry.modules.apt@0.3.1\r\n#:include projects/nginx/pipeline.cs\r\n", updated);
        Assert.Contains(""".AddPipeline("nginx", GantryProjectTemplates.Nginx.Build, project: "nginx").RunAsync(); // keep comment""", updated);
        var expectedList = projectList.Length == 0 ? "projects: [nginx]\r\n" : projectList + "  - nginx\r\n";
        Assert.Equal($"---\r\nname: homelab\r\nhost: app.cs\r\n{expectedList}...\r\n", File.ReadAllText(solution.Manifest));
        Assert.True(File.ReadAllBytes(solution.Manifest).AsSpan().StartsWith(Encoding.UTF8.Preamble));
        Assert.False(File.ReadAllBytes(host).AsSpan().StartsWith(Encoding.UTF8.Preamble));
    }

    private static void AssertSnapshot(TemplateSolution solution, SortedDictionary<string, string> expected) =>
        Assert.Equal(expected, solution.Snapshot());

    private static async Task<JsonDocument> RunJsonAsync(string root, params string[] args)
    {
        var response = await RunFromAsync(root, [.. args, "--json"]);
        Assert.True(response.ExitCode == 0, $"Exit code {response.ExitCode}\n{response.Error}\n{response.Output}");
        return JsonDocument.Parse(response.Output);
    }

    private static async Task<string> RunErrorAsync(string root, params string[] args)
    {
        var response = await RunFromAsync(root, [.. args, "--json"]);
        Assert.Equal(1, response.ExitCode);
        using var json = JsonDocument.Parse(response.Output);
        Assert.False(json.RootElement.GetProperty("success").GetBoolean());
        return json.RootElement.GetProperty("error").GetString()!;
    }

    private sealed class TemplateSolution : IDisposable
    {
        private readonly DirectoryInfo _temporary = Directory.CreateTempSubdirectory("gantry-templates-");

        public string Parent => _temporary.FullName;
        public string Root => Path.Combine(Parent, "homelab");
        public string Host => PathFor("gantry.cs");
        public string Manifest => PathFor("gantry.solution.yaml");

        public string PathFor(string relativePath) => Path.GetFullPath(relativePath, Root);

        public SortedDictionary<string, string> Snapshot() => new(Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories)
            .ToDictionary(file => Path.GetRelativePath(Root, file), file => Convert.ToBase64String(File.ReadAllBytes(file))));

        public void UseLocalProjects()
        {
            var source = Path.Combine(FindRepoRoot(), "src");
            File.WriteAllLines(Host, File.ReadLines(Host).Select(line =>
            {
                if (!line.StartsWith("#:package ", StringComparison.Ordinal))
                    return line;
                var name = line["#:package ".Length..line.IndexOf('@')];
                var directory = name.StartsWith("Gantry.Modules.", StringComparison.Ordinal)
                    ? Path.Combine(source, "modules", name)
                    : Path.Combine(source, name);
                return $"#:project {Path.Combine(directory, name + ".csproj")}";
            }).ToArray());
            File.WriteAllText(PathFor("NuGet.Config"), "<configuration><packageSources><clear /></packageSources></configuration>");
        }

        public void Dispose() => _temporary.Delete(recursive: true);
    }
}
