using System.Net;
using System.Text.Json;
using Gantry.Host;
using Xunit;

namespace Gantry.Tests;

[Collection(nameof(CliV02Tests))]
public sealed class ExecutionHistorySinkTests : IDisposable
{
    private const string BearerVariable = "GANTRY_HISTORY_BEARER_TOKEN";
    private const string SplunkVariable = "GANTRY_HISTORY_SPLUNK_TOKEN";
    private const string Endpoint = "https://collector.example.test/services/collector/event";
    private readonly string? _previousBearer = Environment.GetEnvironmentVariable(BearerVariable);
    private readonly string? _previousSplunk = Environment.GetEnvironmentVariable(SplunkVariable);
    private readonly TextWriter _previousError = Console.Error;
    private readonly StringWriter _error = new();

    public ExecutionHistorySinkTests()
    {
        Environment.SetEnvironmentVariable(BearerVariable, null);
        Environment.SetEnvironmentVariable(SplunkVariable, null);
        Console.SetError(_error);
    }

    [Fact]
    public async Task ConcurrentJsonlAppendsKeepCompleteRecords()
    {
        var directory = Directory.CreateTempSubdirectory("gantry-history-jsonl-");
        try
        {
            var path = Path.Combine(directory.FullName, "nested", "runs.jsonl");
            var indexes = Enumerable.Range(0, 8).ToArray();
            var targets = CreateTargets(32);
            var append = ExecutionHistorySinks.Jsonl(path);
            await Task.WhenAll(indexes.Select(index => Task.Run(() =>
                append(new ExecutionHistoryRecord("plan", "succeeded") { DurationMs = index, Targets = targets }))));

            Assert.Equal(indexes, ReadIndexes(path, targets));
            Assert.Empty(_error.ToString());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ConcurrentJsonlAppendsThroughEquivalentPathsKeepEveryRecord()
    {
        var directory = Directory.CreateTempSubdirectory("gantry-history-jsonl-");
        try
        {
            var path = Path.Combine(directory.FullName, "runs.jsonl");
            var alias = Path.Combine(directory.FullName, ".", OperatingSystem.IsWindows() ? "RUNS.JSONL" : "runs.jsonl");
            var indexes = Enumerable.Range(0, 128).ToArray();
            var targets = CreateTargets(256);
            var append = ExecutionHistorySinks.Jsonl(path);
            var appendAlias = ExecutionHistorySinks.Jsonl(alias);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var appends = indexes.Select(async index =>
            {
                await start.Task;
                var sink = index % 2 == 0 ? append : appendAlias;
                await sink(new ExecutionHistoryRecord("plan", "succeeded") { DurationMs = index, Targets = targets });
            }).ToArray();

            start.SetResult();
            await Task.WhenAll(appends);

            Assert.Equal(indexes, ReadIndexes(path, targets));
            Assert.Empty(_error.ToString());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task JsonlAppendRetriesUntilAnIndependentHandleReleasesTheFile()
    {
        var directory = Directory.CreateTempSubdirectory("gantry-history-jsonl-");
        try
        {
            var path = Path.Combine(directory.FullName, "runs.jsonl");
            const string existingRecord = """{"index":0}""";
            File.WriteAllText(path, existingRecord);
            var record = new ExecutionHistoryRecord("plan", "succeeded") { DurationMs = 1 };

            Task append;
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                append = ExecutionHistorySinks.Jsonl(path)(record);
                Assert.False(append.IsCompleted);
                // Hold the lock past the original five 20 ms retries.
                await Task.Delay(TimeSpan.FromMilliseconds(250));
            }
            await append;

            Assert.Equal([existingRecord, JsonSerializer.Serialize(record, JsonSerializerOptions.Web)], File.ReadAllLines(path));
            Assert.Empty(_error.ToString());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task JsonlAppendWarnsOnceIfAnIndependentHandleKeepsTheFileLocked()
    {
        var directory = Directory.CreateTempSubdirectory("gantry-history-jsonl-");
        try
        {
            var path = Path.Combine(directory.FullName, "runs.jsonl");
            var append = ExecutionHistorySinks.Jsonl(path);
            using (var lockedFile = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                await append(new ExecutionHistoryRecord("plan", "succeeded")).WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(0, lockedFile.Length);
            }

            var record = new ExecutionHistoryRecord("apply", "succeeded");
            await append(record).WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(JsonSerializer.Serialize(record, JsonSerializerOptions.Web), Assert.Single(File.ReadAllLines(path)));
            Assert.Equal("Gantry could not append execution history to JSONL. The exit code reflects the plan or apply result.",
                _error.ToString().TrimEnd());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false, null, null)]
    [InlineData(false, "Bearer", "bearer-token")]
    [InlineData(true, "Splunk", "splunk-token")]
    public async Task PostsTheRecordWithTheConfiguredFormatAndAuthentication(bool splunk, string? scheme, string? token)
    {
        Environment.SetEnvironmentVariable(splunk ? SplunkVariable : BearerVariable, token);
        Environment.SetEnvironmentVariable(splunk ? BearerVariable : SplunkVariable, "other-sink-token");
        using var handler = new FakeHandler(async (request, cancellationToken) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(Endpoint, request.RequestUri!.AbsoluteUri);
            Assert.Equal(scheme, request.Headers.Authorization?.Scheme);
            Assert.Equal(token, request.Headers.Authorization?.Parameter);
            Assert.Equal("application/json", request.Content!.Headers.ContentType?.MediaType);
            var body = await request.Content.ReadAsStringAsync(cancellationToken);
            using var document = JsonDocument.Parse(body);
            var record = splunk ? document.RootElement.GetProperty("event") : document.RootElement;
            Assert.Equal(1, record.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("plan", record.GetProperty("phase").GetString());
            Assert.DoesNotContain("-token", body);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        await ExecutionHistorySinks.PostAsync(Endpoint, new ExecutionHistoryRecord("plan", "succeeded"), splunk, handler);

        Assert.Equal(1, handler.Requests);
        Assert.Empty(_error.ToString());
    }

    [Theory]
    [InlineData("http://collector.example.test/")]
    [InlineData("https://user:private-password@collector.example.test/")]
    [InlineData("https://collector.example.test/?token=private-query")]
    [InlineData("https://collector.example.test/#private-fragment")]
    [InlineData("/private-relative-path")]
    public async Task RejectsUnsafeEndpointsWithoutSending(string url)
    {
        using var handler = new FakeHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));

        await ExecutionHistorySinks.PostAsync(url, new ExecutionHistoryRecord("plan", "succeeded"), splunk: false, handler);

        Assert.Equal(0, handler.Requests);
        Assert.Contains("could not send execution history", _error.ToString());
        Assert.DoesNotContain(url, _error.ToString());
    }

    [Fact]
    public async Task MissingOrInvalidCredentialsDoNotTriggerRequests()
    {
        using var handler = new FakeHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var record = new ExecutionHistoryRecord("plan", "succeeded");

        await ExecutionHistorySinks.PostAsync(Endpoint, record, splunk: true, handler);
        Environment.SetEnvironmentVariable(BearerVariable, "invalid\r\nAuthorization: private-value");
        await ExecutionHistorySinks.PostAsync(Endpoint, record, splunk: false, handler);

        Assert.Equal(0, handler.Requests);
        Assert.Contains("could not send execution history to Splunk HEC", _error.ToString());
        Assert.Contains("could not send execution history to the HTTPS sink", _error.ToString());
        Assert.DoesNotContain("private-value", _error.ToString());
    }

    [Theory]
    [InlineData(HttpStatusCode.TemporaryRedirect)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task HttpFailureWarnsOnceAndOmitsResponseAndRequestDetails(HttpStatusCode status)
    {
        using var transport = ExecutionHistorySinks.CreateHttpHandler();
        Assert.False(transport.AllowAutoRedirect);
        using var handler = new FakeHandler((_, _) => Task.FromResult(new HttpResponseMessage(status)
        {
            Headers = { Location = new Uri("https://private-redirect.example.test/") },
            Content = new StringContent("private-response")
        }));

        await ExecutionHistorySinks.PostAsync(Endpoint, new ExecutionHistoryRecord("plan", "succeeded"), splunk: false, handler);

        Assert.Equal(1, handler.Requests);
        Assert.Equal("Gantry could not send execution history to the HTTPS sink. The exit code reflects the plan or apply result.",
            _error.ToString().TrimEnd());
    }

    [Fact]
    public async Task RequestTimeoutCancelsAStalledEndpoint()
    {
        using var handler = new FakeHandler(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("The request should have timed out.");
        });

        await ExecutionHistorySinks.PostAsync(Endpoint, new ExecutionHistoryRecord("plan", "succeeded"), splunk: false, handler)
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, handler.Requests);
        Assert.Contains("could not send execution history", _error.ToString());
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(BearerVariable, _previousBearer);
        Environment.SetEnvironmentVariable(SplunkVariable, _previousSplunk);
        Console.SetError(_previousError);
        _error.Dispose();
    }

    private static ExecutionHistoryTarget[] CreateTargets(int count)
    {
        var prefix = new string('a', 124);
        return Enumerable.Range(0, count).Select(index => new ExecutionHistoryTarget
        {
            TargetId = $"{prefix}{index:D4}",
            Steps = 1,
            Changed = 1
        }).ToArray();
    }

    private static IEnumerable<int> ReadIndexes(string path, ExecutionHistoryTarget[] targets)
    {
        var expectedTargets = JsonSerializer.SerializeToElement(targets, JsonSerializerOptions.Web);
        return File.ReadLines(path).Select(line =>
        {
            using var record = JsonDocument.Parse(line);
            Assert.True(JsonElement.DeepEquals(expectedTargets, record.RootElement.GetProperty("targets")));
            return record.RootElement.GetProperty("durationMs").GetInt32();
        }).Order();
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return send(request, cancellationToken);
        }
    }
}
