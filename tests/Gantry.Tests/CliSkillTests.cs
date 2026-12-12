using System.Text.Json;
using Xunit;
using static Gantry.Tests.CliLauncherTests;

namespace Gantry.Tests;

[Collection("CLI launcher builds")]
public sealed class CliSkillTests
{
    private const string SkillsDirectory = ".agents/skills";
    private const string TestingReference = SkillsDirectory + "/gantry-testing/references/file-based-example.md";

    [Fact]
    public async Task InitInstallsBothSkillsWithATemplate()
    {
        using var solution = new SkillSolution();
        using var result = await RunAsync(solution.Parent, 0, "init", solution.Root, "--skills", "--template", "nginx");

        var files = ResultFiles(result);
        Assert.Contains("projects/nginx/pipeline.cs", files);
        Assert.Equal(AssertBundledSkills(solution), files.Where(file => file.StartsWith(SkillsDirectory + "/")).Order());
    }

    [Fact]
    public async Task AddInstallsAtTheSolutionRootAndRestoresMissingFiles()
    {
        using var solution = new SkillSolution();
        using var init = await RunAsync(solution.Parent, 0, "init", solution.Root);
        Assert.False(Directory.Exists(solution.PathFor(".agents")));

        var nested = solution.PathFor("projects/example");
        using var add = await RunAsync(nested, 0, "add", "skills");
        Assert.Equal("add skills", add.RootElement.GetProperty("command").GetString());
        AssertBundledSkills(solution);
        Assert.False(Directory.Exists(Path.Combine(nested, ".agents")));

        var extra = solution.PathFor(SkillsDirectory + "/notes.md");
        File.WriteAllText(extra, "Keep my notes.");
        File.Delete(solution.PathFor(TestingReference));
        using var repaired = await RunAsync(solution.Parent, 0, "add", "skills", "--solution", solution.Root);
        Assert.Equal([TestingReference], ResultFiles(repaired));
        Assert.Equal("Keep my notes.", File.ReadAllText(extra));

        using var repeat = await RunAsync(nested, 0, "add", "skills");
        Assert.Empty(ResultFiles(repeat));
    }

    [Fact]
    public async Task AddSupportsASolutionWithACompiledHost()
    {
        using var solution = new SkillSolution();
        Directory.CreateDirectory(solution.Root);
        File.WriteAllText(solution.PathFor("gantry.solution.yml"), "name: compiled\nhost: App.csproj\n");

        using var add = await RunAsync(solution.Root, 0, "add", "skills");
        Assert.Equal(AssertBundledSkills(solution), ResultFiles(add).Order());
        Assert.Equal("name: compiled\nhost: App.csproj\n", File.ReadAllText(solution.PathFor("gantry.solution.yml")));
    }

    [Fact]
    public async Task ModifiedSkillStopsTheWholeBatchEvenWithForce()
    {
        using var solution = new SkillSolution();
        using var init = await RunAsync(solution.Parent, 0, "init", solution.Root, "--skills");
        var modifiedPath = solution.PathFor(TestingReference);
        var modified = File.ReadAllBytes(modifiedPath);
        modified[0] ^= 1;
        File.WriteAllBytes(modifiedPath, modified);
        var missing = solution.PathFor(SkillsDirectory + "/ansible-to-gantry/SKILL.md");
        File.Delete(missing);
        var host = solution.PathFor("gantry.cs");
        File.AppendAllText(host, "// Local change\n");
        var originalHost = File.ReadAllText(host);
        var manifest = solution.PathFor("gantry.solution.yaml");
        var originalManifest = File.ReadAllText(manifest);

        using var force = await RunAsync(solution.Root, 1, "init", "--force", "--skills", "--template", "nginx");
        using var add = await RunAsync(solution.Root, 1, "add", "skills");

        Assert.Contains("differs from the bundled copy", force.RootElement.GetProperty("error").GetString());
        Assert.Contains(modifiedPath, add.RootElement.GetProperty("error").GetString());
        Assert.Equal(modified, File.ReadAllBytes(modifiedPath));
        Assert.False(File.Exists(missing));
        Assert.False(Directory.Exists(solution.PathFor("projects/nginx")));
        Assert.Equal(originalHost, File.ReadAllText(host));
        Assert.Equal(originalManifest, File.ReadAllText(manifest));
    }

    [Fact]
    public async Task TemplateCollisionPreventsSkillInstallation()
    {
        using var solution = new SkillSolution();
        Directory.CreateDirectory(solution.PathFor("projects/nginx"));

        using var init = await RunAsync(solution.Parent, 1, "init", solution.Root, "--skills", "--template", "nginx");
        Assert.Contains("already exists", init.RootElement.GetProperty("error").GetString());
        Assert.False(Directory.Exists(solution.PathFor(".agents")));
        Assert.False(File.Exists(solution.PathFor("gantry.cs")));
    }

    [Theory]
    [InlineData(".agents", true)]
    [InlineData(SkillsDirectory, true)]
    [InlineData(SkillsDirectory + "/gantry-testing/references", true)]
    [InlineData(TestingReference, false)]
    public async Task InitRejectsLinksInTheSkillDestination(string relativePath, bool directory)
    {
        using var solution = new SkillSolution();
        var outside = Directory.CreateDirectory(Path.Combine(solution.Parent, "outside")).FullName;
        var target = Path.Combine(outside, "reference.md");
        File.Copy(Path.Combine(FindRepoRoot(), "skills", "gantry-testing", "references", "file-based-example.md"), target);
        var link = solution.PathFor(relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        if (directory)
            Directory.CreateSymbolicLink(link, outside);
        else
            File.CreateSymbolicLink(link, target);

        using var result = await RunAsync(solution.Parent, 1, "init", solution.Root, "--skills");
        Assert.Contains(link, result.RootElement.GetProperty("error").GetString());
        Assert.Equal([target], Directory.GetFileSystemEntries(outside));
        Assert.False(File.Exists(solution.PathFor("gantry.cs")));
        Assert.False(Directory.Exists(solution.PathFor(SkillsDirectory + "/ansible-to-gantry")));
    }

    [Fact]
    public async Task AddRejectsMissingSolutionsAndPackageArguments()
    {
        using var solution = new SkillSolution();
        using var missing = await RunAsync(solution.Parent, 1, "add", "skills");
        using var explicitMissing = await RunAsync(solution.Parent, 1, "add", "skills", "--solution", solution.Root);
        using var package = await RunAsync(solution.Parent, 1, "add", "package", "Demo.Package", "--skills");
        using var version = await RunAsync(solution.Parent, 1, "add", "skills", "--version", "1.2.3");
        Assert.Contains("No Gantry solution", missing.RootElement.GetProperty("error").GetString());
        Assert.Contains("does not exist", explicitMissing.RootElement.GetProperty("error").GetString());
        Assert.Contains("Invalid command arguments", package.RootElement.GetProperty("error").GetString());
        Assert.Contains("Invalid command arguments", version.RootElement.GetProperty("error").GetString());
        Assert.Empty(Directory.GetFileSystemEntries(solution.Parent));
    }

    private static string[] AssertBundledSkills(SkillSolution solution)
    {
        var source = Path.Combine(FindRepoRoot(), "skills");
        var paths = new List<string>();
        foreach (var name in new[] { "ansible-to-gantry", "gantry-testing" })
        {
            var skill = Path.Combine(source, name);
            Assert.True(File.Exists(Path.Combine(skill, "SKILL.md")));
            Assert.NotEmpty(Directory.GetFiles(Path.Combine(skill, "references")));
            foreach (var expected in Directory.EnumerateFiles(skill, "*", SearchOption.AllDirectories))
            {
                var path = SkillsDirectory + "/" + Path.GetRelativePath(source, expected).Replace('\\', '/');
                Assert.Equal(File.ReadAllBytes(expected), File.ReadAllBytes(solution.PathFor(path)));
                paths.Add(path);
            }
        }
        return paths.Order().ToArray();
    }

    private static string[] ResultFiles(JsonDocument result) => result.RootElement.GetProperty("result").GetProperty("files")
        .EnumerateArray().Select(file => file.GetString()!.Replace('\\', '/')).ToArray();

    private static async Task<JsonDocument> RunAsync(string directory, int exitCode, params string[] args)
    {
        var result = await RunFromAsync(directory, [.. args, "--json"]);
        Assert.True(exitCode == result.ExitCode, $"Exit code {result.ExitCode}\n{result.Output}\n{result.Error}");
        return JsonDocument.Parse(result.Output);
    }

    private sealed class SkillSolution : IDisposable
    {
        private readonly DirectoryInfo _temporary = Directory.CreateTempSubdirectory("gantry-skills-");

        public string Parent => _temporary.FullName;
        public string Root => Path.Combine(Parent, "homelab");
        public string PathFor(string relativePath) => Path.GetFullPath(relativePath, Root);
        public void Dispose() => _temporary.Delete(recursive: true);
    }
}
