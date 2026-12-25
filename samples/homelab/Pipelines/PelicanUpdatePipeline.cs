using System.Text.RegularExpressions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Platform;

namespace Gantry.Samples.Homelab;

public static class PelicanUpdatePipeline
{
    public const string Name = "pelican-update";

    internal static ArtifactSpec DefaultPanel { get; } =
        new(new Uri("https://artifacts.example.com/pelican/panel-1.0.0.tar.gz"),
            new string('0', 64), "/var/www/pelican", Extract: true);

    internal static ArtifactSpec DefaultWings { get; } =
        new(new Uri("https://artifacts.example.com/pelican/wings-1.0.0-linux-amd64"),
            new string('0', 64), "/usr/local/bin/wings");

    internal static Pipeline BuildFromInputs(PipelineInputs inputs) => Build(
        HomelabInputs.Artifact(inputs, "pelicanPanel", DefaultPanel),
        HomelabInputs.Artifact(inputs, "pelicanWings", DefaultWings),
        inputs.Parse<Version?>("pelicanWingsVersion", null, ParseVersion),
        inputs.Parse<Version?>("pelicanMinimumWingsVersion", null, ParseVersion),
        inputs.Parse<Uri?>("pelicanHealthUrl", null, HomelabInputs.HttpUri));

    private static Version? ParseVersion(string value) => Version.TryParse(value, out var version) ? version : null;

    public static Pipeline Build(
        ArtifactSpec? panel = null,
        ArtifactSpec? wings = null,
        Version? wingsVersion = null,
        Version? minimumWingsVersion = null,
        Uri? publicHealthUrl = null)
    {
        panel ??= DefaultPanel;
        wings ??= DefaultWings;
        wingsVersion ??= new Version(1, 0, 0);
        minimumWingsVersion ??= new Version(1, 0, 0);
        publicHealthUrl ??= new Uri("https://panel.home.arpa/up");

        const string preflight = """
            cd /var/www/pelican &&
            php -r 'exit(PHP_VERSION_ID >= 80400 && PHP_VERSION_ID < 80600 ? 0 : 1);' &&
            test -f .env &&
            command -v composer >/dev/null &&
            command -v curl >/dev/null
            """;
        var panelTarget = new ExactlyOneSelector(new GroupSelector("panel"));
        var wingsTargets = new GroupSelector("wings");

        return PipelineBuilder.Build(Name, pipeline =>
        {
            pipeline.Scope(panelTarget, scope =>
            {
                var probe = scope.ReadExec(Linux(scope, preflight), "Probe panel prerequisites");
                var compatible = scope.Compute(probe, result => result.ExitCode == 0 && wingsVersion >= minimumWingsVersion,
                    "Compare required PHP and Wings versions");
                scope.Assert(compatible, AssertionGate.Cohort, "Require compatible PHP and Wings versions");
            }, name: "Preflight Pelican update");

            pipeline.Scope(new UnionSelector(panelTarget, wingsTargets), update =>
            {
                update.Scope(panelTarget, scope =>
                {
                    Artisan(scope, "down", "Enable panel maintenance mode");
                    scope.ArtifactInstall(scope.Platform.Linux(panel), "Install pinned panel release");
                    scope.ExecWrite(Linux(scope, "cd /var/www/pelican && COMPOSER_ALLOW_SUPERUSER=1 composer install --no-dev --optimize-autoloader --no-interaction"),
                        "Install panel dependencies");
                    Artisan(scope, "migrate --seed --force", "Migrate panel database");
                    Artisan(scope, "migrate:status --no-interaction", "Verify local panel and database");
                    Artisan(scope, "queue:restart", "Restart panel queue workers");
                }, name: "Install and verify panel");

                update.Scope(wingsTargets, batch =>
                {
                    var service = batch.Platform.Linux(new SystemdServiceSpec("wings"));
                    batch.ArtifactInstall(batch.Platform.Linux(wings), "Install pinned Wings release");
                    batch.ExecWrite(Linux(batch, "chmod 0755 /usr/local/bin/wings"), "Make Wings executable");
                    batch.ServiceAction(service, ServiceAction.Restart, "Restart Wings");
                    var probe = batch.ReadExec(Linux(batch, "systemctl is-active --quiet wings && /usr/local/bin/wings version"),
                        "Probe Wings service and version");
                    batch.Assert(batch.Compute(probe, result => result.ExitCode == 0 &&
                        Regex.IsMatch(result.StandardOutput, $@"(?<![\d.]){Regex.Escape(wingsVersion.ToString())}(?![\d.])"),
                        "Verify installed Wings version"), name: "Require healthy Wings");
                }, dispatch: new DispatchPolicy.Batch(2), name: "Update Wings");

                update.Scope(panelTarget, scope =>
                {
                    Artisan(scope, "up", "Disable panel maintenance mode");
                    scope.ExecWrite(scope.Platform.Linux(new ShellCommand(
                        """status=$(curl --silent --show-error --retry 3 --max-time 15 --output /dev/null --write-out '%{http_code}' -- "$GANTRY_PANEL_HEALTH_URL") && test "$status" = 200 """,
                        new Dictionary<string, string> { ["GANTRY_PANEL_HEALTH_URL"] = publicHealthUrl.AbsoluteUri })),
                        "Verify public panel");
                }, name: "Restore panel traffic");
            }, onFailure: StepBuilder.Rescue(rescue => rescue.Scope(panelTarget,
                scope => Artisan(scope, "down", "Leave panel in maintenance mode"), name: "Recover panel")),
                name: "Update Pelican deployment");
        });
    }

    private static PlatformProfile<ShellCommand> Linux(StepBuilder builder, string script) =>
        builder.Platform.Linux(new ShellCommand(script));

    private static void Artisan(StepBuilder builder, string command, string name) =>
        builder.ExecWrite(Linux(builder, $"cd /var/www/pelican && php artisan {command}"), name);
}
