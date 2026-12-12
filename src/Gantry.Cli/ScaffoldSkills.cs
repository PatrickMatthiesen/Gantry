namespace Gantry.Cli;

internal sealed partial class ScaffoldRuntime
{
    private const string SkillResourcePrefix = "Gantry.Skills/";

    public ScaffoldResult AddSkills(AddSkillsOptions settings, CancellationToken cancellationToken)
    {
        var manifestPath = FindManifest(settings.Solution) ?? throw new InvalidOperationException(
            "No Gantry solution was found. Run 'gantry init' or pass --solution <path>.");
        var directory = Path.GetDirectoryName(manifestPath)!;
        CheckSkillDirectory(new DirectoryInfo(directory));

        return WithWriteLock(directory, cancellationToken, () =>
        {
            if (!File.Exists(manifestPath))
                throw new FileNotFoundException($"Solution manifest '{manifestPath}' does not exist.", manifestPath);
            var files = new List<FileEdit>();
            AddSkillFiles(directory, files);
            WriteFiles(directory, files);
            var message = files.Count == 0 ? "Bundled agent skills are already installed." : "Installed bundled agent skills.";
            return new ScaffoldResult(message, directory, RelativeFiles(directory, files));
        });
    }

    private static void AddSkillFiles(string directory, List<FileEdit> files)
    {
        var assembly = typeof(ScaffoldRuntime).Assembly;
        var resources = assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith(SkillResourcePrefix, StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).ToArray();
        if (resources.Length == 0)
            throw new InvalidOperationException("This Gantry build is missing the bundled agent skills.");

        foreach (var resource in resources)
        {
            var relativePath = resource[SkillResourcePrefix.Length..];
            var path = Path.GetFullPath(Path.Combine(".agents", "skills", relativePath), directory);
            CheckSkillDirectory(new DirectoryInfo(Path.GetDirectoryName(path)!));

            using var stream = assembly.GetManifestResourceStream(resource)!;
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            var content = buffer.ToArray();

            if (SkillPathAttributes(path) is { } attributes)
            {
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                    throw new IOException($"Expected a regular skill file at '{path}'.");
                if (new FileInfo(path).Length != content.Length || !File.ReadAllBytes(path).AsSpan().SequenceEqual(content))
                    throw new IOException($"Skill file '{path}' differs from the bundled copy. Move it before installing the bundled skills.");
                continue;
            }

            files.Add(new FileEdit(path, content, Overwrite: false));
        }
    }

    private static void CheckSkillDirectory(DirectoryInfo directory)
    {
        if (directory.Parent is { } parent)
            CheckSkillDirectory(parent);

        if (SkillPathAttributes(directory.FullName) is { } attributes &&
            (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new IOException($"Expected a directory without symbolic links at '{directory.FullName}'.");
    }

    private static FileAttributes? SkillPathAttributes(string path)
    {
        try
        {
            return File.GetAttributes(path);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }
}
