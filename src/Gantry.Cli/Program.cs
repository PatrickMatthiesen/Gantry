namespace Gantry.Cli;

internal static class CliEntryPoint
{
    public static Task<int> Main(string[] args) => ProjectLauncher.RunAsync(args);
}
