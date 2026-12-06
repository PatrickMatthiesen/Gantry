using Gantry.Core.Abstractions;
using Gantry.IntegrationTests.Fixtures;
using Gantry.Modules.Apt;
using Xunit;

namespace Gantry.IntegrationTests;

[Collection(SshCollection.Name)]
[Trait("Category", "LinuxSsh")]
public sealed class LinuxAptIntegrationTests(SshFixture fixture)
{
    [Fact]
    public async Task InstalledPackagesAndMissingAbsentPackageNeedNoChangesWithoutPackageIndexes()
    {
        const string missing = "gantry-apt-integration-nonexistent";
        var server = fixture.Server;
        var version = await server.ExecAsync("dpkg-query -W -f='${Version}' coreutils");
        Assert.NotEmpty(version);
        Assert.Equal("installed", await PackageStatusAsync("sudo"));
        Assert.Equal("installed", await PackageStatusAsync("coreutils"));
        Assert.Empty(await PackageStatusAsync(missing));

        var request = SshFixture.Request(server.Target(elevate: true), "Ensure APT packages", graph =>
        {
            graph.EnsureAptPackage("sudo");
            graph.EnsureAptPackage("coreutils", version: version);
            graph.EnsureAptPackage(missing, AptPackageState.Absent);
        });
        var engine = SshFixture.Engine(fixture.Transport());

        var plan = await engine.PlanAsync(request);
        Assert.True(plan.Succeeded, string.Join(Environment.NewLine, plan.Diagnostics));
        Assert.Equal(3, plan.Steps.Count);
        Assert.All(plan.Steps, step => Assert.Equal(PlanDisposition.NoChange, step.Disposition));

        var apply = await engine.ApplyAsync(request);
        SshFixture.AssertSuccess(apply);
        Assert.Equal(3, apply.Steps.Count);
        Assert.All(apply.Steps, step => Assert.Equal(StepOutcome.Unchanged, step.Outcome));
        Assert.Equal("installed", await PackageStatusAsync("sudo"));
        Assert.Equal("installed", await PackageStatusAsync("coreutils"));
        Assert.Equal(version, await server.ExecAsync("dpkg-query -W -f='${Version}' coreutils"));
        Assert.Empty(await PackageStatusAsync(missing));
    }

    [Fact]
    public async Task AbsentPackagePlansWithoutMutationAndRemovesLocalPackageIdempotently()
    {
        const string package = "gantry-apt-integration-dummy";
        const string marker = "/usr/share/gantry-apt-integration-dummy/marker";
        var server = fixture.Server;
        var request = SshFixture.Request(server.Target(elevate: true), "Remove local package", graph =>
            graph.EnsureAptPackage(package, AptPackageState.Absent));
        var engine = SshFixture.Engine(fixture.Transport());

        try
        {
            // Build a package with no dependencies or maintainer scripts inside the fixture container.
            await server.ExecAsync($$"""
                work=$(mktemp -d)
                trap 'rm -rf "$work"' EXIT
                mkdir -p "$work/package/DEBIAN" "$work/package/usr/share/{{package}}"
                cat > "$work/package/DEBIAN/control" <<'EOF'
                Package: {{package}}
                Version: 1.0-1
                Architecture: all
                Maintainer: Gantry Integration Tests <test@example.invalid>
                Description: Local APT integration test package
                EOF
                printf 'test payload' > "$work/package{{marker}}"
                dpkg-deb --build "$work/package" "$work/package.deb"
                dpkg -i "$work/package.deb"
                """);
            Assert.Equal("installed", await PackageStatusAsync(package));

            var plan = await engine.PlanAsync(request);
            Assert.True(plan.Succeeded, string.Join(Environment.NewLine, plan.Diagnostics));
            Assert.Equal(PlanDisposition.Change, Assert.Single(plan.Steps).Disposition);
            Assert.Equal("installed", await PackageStatusAsync(package));
            Assert.Equal("test payload", await server.ExecAsync($"cat {marker}"));

            var first = await engine.ApplyAsync(request);
            SshFixture.AssertSuccess(first);
            Assert.Equal(StepOutcome.Changed, Assert.Single(first.Steps).Outcome);
            Assert.NotEqual("installed", await PackageStatusAsync(package));
            await server.ExecAsync($"test ! -e {marker}");

            var secondPlan = await engine.PlanAsync(request);
            Assert.True(secondPlan.Succeeded, string.Join(Environment.NewLine, secondPlan.Diagnostics));
            Assert.Equal(PlanDisposition.NoChange, Assert.Single(secondPlan.Steps).Disposition);
            var second = await engine.ApplyAsync(request);
            SshFixture.AssertSuccess(second);
            Assert.Equal(StepOutcome.Unchanged, Assert.Single(second.Steps).Outcome);
        }
        finally
        {
            await server.ExecAsync($"dpkg --purge {package}");
        }
    }

    [Fact]
    public async Task LocalRepositoryReconcilesVersionsPreservesConffileAndPurges()
    {
        const string package = "gantry-apt-integration+local";
        const string virtualPackage = "gantry-apt-integration-virtual";
        const string dependent = "gantry-apt-integration-dependent";
        const string conflicting = "gantry-apt-integration-conflicting";
        const string config = "/etc/gantry-apt-integration-local.conf";
        const string repo = "/var/lib/gantry-apt-integration";
        const string source = "/etc/apt/sources.list.d/gantry-local.list";
        var server = await fixture.StartAsync();
        var engine = SshFixture.Engine(fixture.Transport());
        var target = server.Target(elevate: true);

        // Use a dedicated container so its only package source is a flat, local repository.
        await server.ExecAsync($$"""
            mkdir -p "{{repo}}"
            work=$(mktemp -d)
            trap 'rm -rf "$work"' EXIT
            mkdir -p "$work/package/DEBIAN" "$work/package/etc"
            printf '%s\n' '{{config}}' > "$work/package/DEBIAN/conffiles"
            for version in 1.0-1 2.0-1; do
                cat > "$work/package/DEBIAN/control" <<EOF
            Package: {{package}}
            Version: $version
            Architecture: all
            Provides: {{virtualPackage}}
            Maintainer: Gantry Integration Tests <test@example.invalid>
            Description: Local APT integration test package
            EOF
                printf 'default %s\n' "$version" > "$work/package{{config}}"
                dpkg-deb --build "$work/package" "{{repo}}/local-$version.deb"
            done
            mkdir -p "$work/dependent/DEBIAN"
            cat > "$work/dependent/DEBIAN/control" <<EOF
            Package: {{dependent}}
            Version: 1.0-1
            Architecture: all
            Depends: {{package}} (= 2.0-1)
            Maintainer: Gantry Integration Tests <test@example.invalid>
            Description: Local APT integration dependency
            EOF
            dpkg-deb --build "$work/dependent" "{{repo}}/dependent.deb"
            mkdir -p "$work/conflicting/DEBIAN"
            cat > "$work/conflicting/DEBIAN/control" <<EOF
            Package: {{conflicting}}
            Version: 1.0-1
            Architecture: all
            Conflicts: {{package}}
            Maintainer: Gantry Integration Tests <test@example.invalid>
            Description: Local APT integration conflict
            EOF
            dpkg-deb --build "$work/conflicting" "{{repo}}/conflicting.deb"
            cd "{{repo}}"
            for deb in *.deb; do
                dpkg-deb -f "$deb"
                printf 'Filename: ./%s\n' "$deb"
                printf 'Size: %s\n' "$(stat -c %s "$deb")"
                printf 'SHA256: %s\n\n' "$(sha256sum "$deb" | cut -d ' ' -f 1)"
            done > Packages
            rm -f /etc/apt/sources.list /etc/apt/sources.list.d/*.list /etc/apt/sources.list.d/*.sources
            printf 'deb [trusted=yes] file:{{repo}} ./\n' > "{{source}}"
            apt-get -o Dir::Etc::sourcelist="{{source}}" -o Dir::Etc::sourceparts=- update
            """);

        var exactV1 = SshFixture.Request(target, "Install exact version", graph =>
            graph.EnsureAptPackage(package, version: "1.0-1", updateCache: true));
        var latest = SshFixture.Request(target, "Ensure latest candidate", graph =>
            graph.EnsureAptPackage(package, AptPackageState.Latest));
        var remove = SshFixture.Request(target, "Remove package", graph =>
            graph.EnsureAptPackage(package, AptPackageState.Absent));
        var purge = SshFixture.Request(target, "Purge package", graph =>
            graph.EnsureAptPackage(package, AptPackageState.Absent, purge: true));

        Assert.Empty(await StatusAsync());
        Assert.Contains("Candidate: 2.0-1", await PolicyAsync());
        var plan = await engine.PlanAsync(exactV1);
        Assert.True(plan.Succeeded, string.Join(Environment.NewLine, plan.Diagnostics));
        Assert.Equal(PlanDisposition.Change, Assert.Single(plan.Steps).Disposition);
        Assert.Empty(await StatusAsync());
        const string brokenSource = "/etc/apt/sources.list.d/gantry-broken.list";
        await server.ExecAsync($"printf 'deb [trusted=yes] file:/nonexistent-gantry-repo ./\n' > {brokenSource}");
        Assert.False((await engine.ApplyAsync(exactV1)).Succeeded);
        Assert.Empty(await StatusAsync());
        await server.ExecAsync($"rm {brokenSource}");

        var first = await engine.ApplyAsync(exactV1);
        SshFixture.AssertSuccess(first);
        Assert.Equal(StepOutcome.Changed, Assert.Single(first.Steps).Outcome);
        Assert.Equal("installed", await StatusAsync());
        Assert.Equal("1.0-1", await VersionAsync());
        Assert.Equal("default 1.0-1", await server.ExecAsync($"cat {config}"));
        await ReconcileAsync(exactV1, changed: false);

        var incompatiblePins = SshFixture.Request(target, "Preserve every exact version", graph =>
            graph.EnsureAptPackages(new Dictionary<string, string>
            {
                [package] = "1.0-1",
                [dependent] = "1.0-1"
            }));
        var conflictingPlan = await engine.PlanAsync(incompatiblePins);
        Assert.True(conflictingPlan.Succeeded, string.Join(Environment.NewLine, conflictingPlan.Diagnostics));
        Assert.Equal(PlanDisposition.Change, Assert.Single(conflictingPlan.Steps).Disposition);
        Assert.False((await engine.ApplyAsync(incompatiblePins)).Succeeded);
        Assert.Equal("1.0-1", await VersionAsync());
        Assert.Empty(await server.ExecAsync($$"""dpkg-query -W -f='${db:Status-Status}' {{dependent}} 2>/dev/null || true"""));

        var conflictingPresent = SshFixture.Request(target, "Keep all requested packages present", graph =>
            graph.EnsureAptPackages([package, conflicting]));
        var conflict = await engine.PlanAsync(conflictingPresent);
        Assert.True(conflict.Succeeded, string.Join(Environment.NewLine, conflict.Diagnostics));
        Assert.Equal(PlanDisposition.Change, Assert.Single(conflict.Steps).Disposition);
        Assert.False((await engine.ApplyAsync(conflictingPresent)).Succeeded);
        Assert.Equal("1.0-1", await VersionAsync());
        Assert.Empty(await server.ExecAsync($$"""dpkg-query -W -f='${db:Status-Status}' {{conflicting}} 2>/dev/null || true"""));

        await server.ExecAsync($"printf 'local edit\n' > {config}");
        await ReconcileAsync(latest, changed: true);
        Assert.Equal("2.0-1", await VersionAsync());
        Assert.Equal("local edit", await server.ExecAsync($"cat {config}"));
        await ReconcileAsync(latest, changed: false);

        await ReconcileAsync(exactV1, changed: true);
        Assert.Equal("1.0-1", await VersionAsync());
        Assert.Equal("local edit", await server.ExecAsync($"cat {config}"));
        await ReconcileAsync(latest, changed: true);
        Assert.Equal("2.0-1", await VersionAsync());

        var pin = SshFixture.Request(target, "Pin older version", graph =>
            graph.EnsureAptPin("gantry-local", [package], "version 1.0-1", 1001));
        await ReconcileAsync(pin, changed: true);
        Assert.Contains("Candidate: 1.0-1", await PolicyAsync());
        await ReconcileAsync(pin, changed: false);
        await ReconcileAsync(latest, changed: true);
        Assert.Equal("1.0-1", await VersionAsync());
        Assert.Equal("local edit", await server.ExecAsync($"cat {config}"));
        await ReconcileAsync(latest, changed: false);

        await ReconcileAsync(remove, changed: true);
        Assert.Equal("config-files", await StatusAsync());
        Assert.Equal("local edit", await server.ExecAsync($"cat {config}"));
        await ReconcileAsync(remove, changed: false);
        await ReconcileAsync(purge, changed: true);
        Assert.Empty(await StatusAsync());
        await server.ExecAsync($"test ! -e {config}");
        await ReconcileAsync(purge, changed: false);

        var virtualRequest = SshFixture.Request(target, "Refuse virtual package", graph =>
            graph.EnsureAptPackage(virtualPackage));
        Assert.False((await engine.ApplyAsync(virtualRequest)).Succeeded);
        Assert.Empty(await StatusAsync());

        // The helper must produce a source that APT can parse. Use the existing local
        // index without refreshing it, since this test repository is deliberately unsigned.
        await server.ExecAsync($"rm {source}");
        var repository = SshFixture.Request(target, "Configure local source", graph =>
            graph.EnsureAptRepository("gantry-local", $"file:{repo}", ["./"], [],
                "/usr/share/keyrings/debian-archive-keyring.gpg"));
        await ReconcileAsync(repository, changed: true);
        Assert.Contains("Candidate: 1.0-1", await PolicyAsync());
        await ReconcileAsync(repository, changed: false);

        Task<string> StatusAsync() =>
            server.ExecAsync($$"""dpkg-query -W -f='${db:Status-Status}' {{package}} 2>/dev/null || true""");
        Task<string> VersionAsync() =>
            server.ExecAsync($$"""dpkg-query -W -f='${Version}' {{package}}""");
        Task<string> PolicyAsync() => server.ExecAsync($"LC_ALL=C apt-cache policy {package}");

        async Task ReconcileAsync(EngineRequest request, bool changed)
        {
            var expectedPlan = changed ? PlanDisposition.Change : PlanDisposition.NoChange;
            var expectedApply = changed ? StepOutcome.Changed : StepOutcome.Unchanged;
            var result = await engine.PlanAsync(request);
            Assert.True(result.Succeeded, string.Join(Environment.NewLine, result.Diagnostics));
            Assert.Equal(expectedPlan, Assert.Single(result.Steps).Disposition);
            var apply = await engine.ApplyAsync(request);
            SshFixture.AssertSuccess(apply);
            Assert.Equal(expectedApply, Assert.Single(apply.Steps).Outcome);
        }
    }

    [Fact]
    public async Task UnqualifiedPackageNamesTargetNativeArchitectureNotForeignInstallation()
    {
        const string package = "gantry-apt-integration-multiarch";
        var server = await fixture.StartAsync();
        var native = await server.ExecAsync("dpkg --print-architecture");
        var foreign = native == "i386" ? "amd64" : "i386";
        await server.ExecAsync($$"""
            dpkg --add-architecture {{foreign}}
            work=$(mktemp -d)
            trap 'rm -rf "$work"' EXIT
            mkdir -p "$work/package/DEBIAN"
            for arch in {{native}} {{foreign}}; do
                cat > "$work/package/DEBIAN/control" <<EOF
            Package: {{package}}
            Version: 1.0-1
            Architecture: $arch
            Multi-Arch: same
            Maintainer: Gantry Integration Tests <test@example.invalid>
            Description: Local APT multiarch integration test
            EOF
                dpkg-deb --build "$work/package" "$work/$arch.deb"
            done
            dpkg -i "$work/{{native}}.deb" "$work/{{foreign}}.deb"
            """);
        var engine = SshFixture.Engine(fixture.Transport());
        var target = server.Target(elevate: true);
        var present = SshFixture.Request(target, "Native package present", graph =>
            graph.EnsureAptPackage(package, version: "1.0-1"));
        var absent = SshFixture.Request(target, "Native package absent", graph =>
            graph.EnsureAptPackage(package, AptPackageState.Absent));

        var current = await engine.PlanAsync(present);
        Assert.True(current.Succeeded, string.Join(Environment.NewLine, current.Diagnostics));
        Assert.Equal(PlanDisposition.NoChange, Assert.Single(current.Steps).Disposition);
        var removed = await engine.ApplyAsync(absent);
        SshFixture.AssertSuccess(removed);
        Assert.Equal(StepOutcome.Changed, Assert.Single(removed.Steps).Outcome);
        Assert.Equal("installed", await StatusAsync(foreign));
        Assert.NotEqual("installed", await StatusAsync(native));

        var missing = await engine.PlanAsync(present);
        Assert.True(missing.Succeeded, string.Join(Environment.NewLine, missing.Diagnostics));
        Assert.Equal(PlanDisposition.Change, Assert.Single(missing.Steps).Disposition);
        var converged = await engine.ApplyAsync(absent);
        SshFixture.AssertSuccess(converged);
        Assert.Equal(StepOutcome.Unchanged, Assert.Single(converged.Steps).Outcome);
        Assert.Equal("installed", await StatusAsync(foreign));

        Task<string> StatusAsync(string architecture) =>
            server.ExecAsync($$"""dpkg-query -W -f='${db:Status-Status}' {{package}}:{{architecture}} 2>/dev/null || true""");
    }

    private Task<string> PackageStatusAsync(string package) =>
        fixture.Server.ExecAsync($$"""dpkg-query -W -f='${db:Status-Status}' {{package}} 2>/dev/null || true""");
}
