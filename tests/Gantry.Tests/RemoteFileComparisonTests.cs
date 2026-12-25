using System.Reflection;
using System.Security.Cryptography;
using Gantry.Core.Abstractions;
using Gantry.Core.Dsl;
using Gantry.Core.Model;
using Gantry.Core.Platform;
using Gantry.Engine;
using Gantry.Testing;
using Gantry.Secrets;
using Xunit;

namespace Gantry.Tests;

public sealed class RemoteFileComparisonTests
{
    private const string Path = "/file";
    private static readonly byte[] Desired = new byte[8 * 1024 * 1024];

    [Fact]
    public async Task UnchangedApplyChecksBothPhasesAndTransfersOnlyDigests()
    {
        var fixture = new Fixture();
        fixture.Host.Files[Path] = Desired;
        var request = fixture.Write(Desired);

        var baseline = await fixture.Baseline.ApplyAsync(request);
        Assert.True(baseline.Succeeded);
        Assert.Equal(StepOutcome.Unchanged, Assert.Single(baseline.Steps).Outcome);
        Assert.Equal(2, fixture.Reads);
        Assert.Equal(16L * 1024 * 1024, fixture.DownloadedBytes);

        fixture.Reads = 0;
        fixture.DownloadedBytes = 0;
        var optimized = await fixture.Engine.ApplyAsync(request);
        Assert.True(optimized.Succeeded);
        Assert.Equal(StepOutcome.Unchanged, Assert.Single(optimized.Steps).Outcome);
        Assert.Equal(2, fixture.DigestRequests);
        Assert.Equal(128, fixture.DigestBytes);
        Assert.Equal(0, fixture.Reads);
        Assert.Equal(0, fixture.DownloadedBytes);
    }

    [Fact]
    public async Task MismatchPreservesPlanDiffAndUsesExistingStageAndBackupOnApply()
    {
        var fixture = new Fixture();
        var current = "old contents\n"u8.ToArray();
        var desired = Enumerable.Repeat((byte)'a', 512 * 1024).ToArray();
        fixture.Host.Files[Path] = current;
        var request = fixture.Write(desired, backup: true);

        var original = Assert.Single((await fixture.Baseline.PlanAsync(request)).Steps);
        var compared = Assert.Single((await fixture.Engine.PlanAsync(request)).Steps);
        Assert.Equal(PlanDisposition.Change, compared.Disposition);
        Assert.NotNull(original.Diff);
        Assert.Equal(original.Diff, compared.Diff);
        Assert.Equal(original.Summary, compared.Summary);

        fixture.Reads = 0;
        fixture.Host.AfterFileStaging = (stage, _) =>
        {
            Assert.Equal(desired, fixture.Host.Files[stage]);
            Assert.Equal(current, fixture.Host.Files[Path]);
            return ValueTask.CompletedTask;
        };
        var applied = await fixture.Engine.ApplyAsync(request);
        Assert.True(applied.Succeeded);
        Assert.Equal(StepOutcome.Changed, Assert.Single(applied.Steps).Outcome);
        Assert.Equal(1, fixture.Reads);
        Assert.Equal(desired, fixture.Host.Files[Path]);
        Assert.Equal(current, fixture.Host.Files[Path + ".bak"]);
        Assert.Equal(2, fixture.Host.Files.Count);
    }

    [Fact]
    public async Task EqualDigestStillChecksAccessAndBackupConflicts()
    {
        var fixture = new Fixture();
        fixture.Host.Files[Path] = Desired;
        fixture.Host.Modes[Path] = UnixFileMode.UserRead;
        fixture.Host.Ownership[Path] = ("old", "old");
        fixture.Host.Directories[Path + ".bak"] = 0;
        var access = new PosixFileAccess("new", "group", UnixFileMode.UserRead);
        var request = fixture.Write(Desired, access, backup: true);

        var blocked = await fixture.Engine.PlanAsync(request);
        Assert.Contains(blocked.Diagnostics, diagnostic => diagnostic.Code == "FILE_BACKUP");

        fixture.Host.Directories.Clear();
        var applied = await fixture.Engine.ApplyAsync(request);
        Assert.True(applied.Succeeded);
        Assert.Equal(StepOutcome.Changed, Assert.Single(applied.Steps).Outcome);
        Assert.Equal(access.Mode, fixture.Host.Modes[Path]);
        Assert.Equal(("new", "group"), fixture.Host.Ownership[Path]);
        Assert.Equal(0, fixture.Reads);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("malformed digest")]
    public async Task UnavailableOrInvalidDigestFallsBackToARead(string? invalid)
    {
        var fixture = new Fixture();
        fixture.Host.Files[Path] = Desired;
        fixture.Digest = _ => invalid is null ? null : new FileRevision(invalid);

        var plan = await fixture.Engine.PlanAsync(fixture.Write(Desired));
        Assert.True(plan.Succeeded);
        Assert.Equal(PlanDisposition.NoChange, Assert.Single(plan.Steps).Disposition);
        Assert.Equal(1, fixture.DigestRequests);
        Assert.Equal(1, fixture.Reads);
    }

    [Fact]
    public async Task MissingFileSkipsTheReadAndCanBeCreated()
    {
        var fixture = new Fixture();
        fixture.Host.Directories[Path + ".bak"] = 0;

        var applied = await fixture.Engine.ApplyAsync(fixture.Write(Desired, backup: true));
        Assert.True(applied.Succeeded);
        Assert.Equal(StepOutcome.Changed, Assert.Single(applied.Steps).Outcome);
        Assert.Equal(Desired, fixture.Host.Files[Path]);
        Assert.Equal(0, fixture.Reads);
        Assert.Equal(2, fixture.DigestRequests);
    }

    [Fact]
    public async Task SmallWritesTransformsAndSecretWritesKeepTheirExistingReadPaths()
    {
        var fixture = new Fixture();
        var small = "small"u8.ToArray();
        fixture.Host.Files["/small"] = small;
        fixture.Host.Files["/transform"] = Desired;
        fixture.Host.Files["/secret"] = Desired;
        fixture.Host.Modes["/secret"] = UnixFileMode.UserRead;
        var secretReads = 0;
        fixture.Host.SecretFileReader = (_, _) =>
        {
            secretReads++;
            return ValueTask.FromResult<ZeroingBuffer?>(new ZeroingBuffer(Desired.ToArray()));
        };
        var pipeline = PipelineBuilder.Build("read paths", graph =>
        {
            graph.WriteFile(graph.Platform.Linux("/small"), small);
            graph.TransformFile(graph.Platform.Linux("/transform"), current => current!.Value);
            graph.WriteSecretFile(graph.Platform.Linux("/secret"), new SecretRef("test", "key"),
                graph.Platform.Linux(new PosixFileAccess(null, null, UnixFileMode.UserRead)));
        });

        var plan = await fixture.Engine.PlanAsync(new EngineRequest(pipeline, fixture.Environment));
        Assert.True(plan.Succeeded);
        Assert.All(plan.Steps, step => Assert.Equal(PlanDisposition.NoChange, step.Disposition));
        Assert.Equal(0, fixture.DigestRequests);
        Assert.Equal(2, fixture.Reads);
        Assert.Equal(1, secretReads);
    }

    private sealed class Fixture : ITargetTransport, ISecretResolver
    {
        private readonly InMemoryTargetTransport _transport = new();

        public Fixture()
        {
            Host = _transport.AddHost(new TargetHost("test", "test", TargetOs.Linux));
            Environment = new EnvironmentConfig("test")
            {
                Targets = [Host.Target],
                SecretProviders = [new SecretProviderConfig("test", "env")]
            };
            Baseline = new GantryEngine(_transport, this);
            Engine = new GantryEngine(this, this);
            Digest = path => new FileRevision(Host.Files.TryGetValue(path, out var bytes)
                ? Convert.ToHexStringLower(SHA256.HashData(bytes)) : null);
            Host.FileRead = (_, path) =>
            {
                Reads++;
                DownloadedBytes += Host.Files.TryGetValue(path, out var bytes) ? bytes.LongLength : 0;
            };
        }

        public GantryEngine Engine { get; }
        public GantryEngine Baseline { get; }
        public InMemoryTarget Host { get; }
        public EnvironmentConfig Environment { get; }
        public Func<string, FileRevision?> Digest { get; set; }
        public int Reads { get; set; }
        public int DigestRequests { get; private set; }
        public long DownloadedBytes { get; set; }
        public int DigestBytes { get; private set; }

        public EngineRequest Write(byte[] content, PosixFileAccess? access = null, bool backup = false) =>
            new(PipelineBuilder.Build("write", graph => graph.WriteFile(graph.Platform.Linux(Path), content,
                access is null ? null : graph.Platform.Linux(access), backup: backup)), Environment);

        public async ValueTask<ITargetSession> OpenSessionAsync(TargetHost target, CancellationToken cancellationToken = default)
        {
            var proxy = DispatchProxy.Create<IRemoteFileDigestSession, SessionProxy>();
            var state = (SessionProxy)(object)proxy;
            state.Session = await _transport.OpenSessionAsync(target, cancellationToken);
            state.ReadDigest = (path, token) =>
            {
                token.ThrowIfCancellationRequested();
                DigestRequests++;
                var revision = Digest(path);
                DigestBytes += revision?.Sha256?.Length ?? 0;
                return ValueTask.FromResult(revision);
            };
            return proxy;
        }

        public ValueTask<SecretResolveResult> ResolveAsync(SecretRef reference, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<SecretResolveResult>(new SecretResolveResult.Ok(new SecretLease(Desired.ToArray())));
    }

    public class SessionProxy : DispatchProxy
    {
        public ITargetSession Session { get; set; } = null!;
        public Func<string, CancellationToken, ValueTask<FileRevision?>> ReadDigest { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod!.Name == nameof(IRemoteFileDigestSession.TryGetFileRevisionAsync)
                ? ReadDigest((string)args![0]!, (CancellationToken)args[1]!)
                : targetMethod.Invoke(Session, BindingFlags.DoNotWrapExceptions, binder: null, args, culture: null);
    }
}
