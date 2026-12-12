using System.Globalization;
using System.Net.Http.Headers;
using System.Security;
using System.Text.Json;

namespace Gantry.Host;

/// <summary>Creates reusable destinations for sanitized execution history records.</summary>
public static class ExecutionHistorySinks
{
    private const byte Newline = (byte)'\n';
    private const int AppendGateCount = 64;
    private const int WindowsSharingViolation = unchecked((int)0x80070020);
    private const int WindowsLockViolation = unchecked((int)0x80070021);
    private const int LinuxWouldBlock = 11;
    private const int BsdWouldBlock = 35;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);
    private static readonly JsonSerializerOptions DirectoryJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };
    private static readonly StringComparer AppendPathComparer = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    // A fixed set of gates avoids retaining an entry for every path written by this process.
    private static readonly SemaphoreSlim[] AppendGates = Enumerable.Range(0, AppendGateCount)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    /// <summary>Writes one JSON file per run to the specified directory.</summary>
    public static Func<ExecutionHistoryRecord, Task> Directory(string path) => record => WriteDirectoryAsync(path, record);

    /// <summary>Appends one JSON object per line to the specified file.</summary>
    public static Func<ExecutionHistoryRecord, Task> Jsonl(string path) => record => AppendAsync(path, record);

    /// <summary>Posts a JSON record to an HTTPS endpoint using the optional GANTRY_HISTORY_BEARER_TOKEN.</summary>
    public static Func<ExecutionHistoryRecord, Task> Https(string url) => record => PostAsync(url, record, splunk: false);

    /// <summary>Posts an event to a Splunk HEC HTTPS endpoint using GANTRY_HISTORY_SPLUNK_TOKEN.</summary>
    public static Func<ExecutionHistoryRecord, Task> Splunk(string url) => record => PostAsync(url, record, splunk: true);

    private static async Task WriteDirectoryAsync(string path, ExecutionHistoryRecord record)
    {
        string? temporary = null;
        try
        {
            var destination = System.IO.Directory.CreateDirectory(path).FullName;
            var stamp = record.Timestamp.ToString("yyyyMMdd'T'HHmmssfffffff'Z'", CultureInfo.InvariantCulture);
            var name = $"{stamp}-{Guid.NewGuid():N}";
            var stagingPath = Path.Combine(destination, $".{name}.tmp");
            using (var stream = new FileStream(stagingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                temporary = stagingPath;
                await JsonSerializer.SerializeAsync(stream, record, DirectoryJsonOptions);
            }
            File.Move(temporary, Path.Combine(destination, $"{name}.json"), overwrite: false);
            temporary = null;
        }
        catch (Exception exception) when (IsWriteFailure(exception))
        {
            Warn("Gantry could not save execution history.");
        }
        finally
        {
            if (temporary is not null)
            {
                try
                {
                    File.Delete(temporary);
                }
                catch (Exception exception) when (IsWriteFailure(exception))
                {
                    // The prior warning already reports the history failure.
                }
            }
        }
    }

    private static async Task AppendAsync(string path, ExecutionHistoryRecord record)
    {
        try
        {
            var destination = Path.GetFullPath(path);
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(destination)!);

            using var line = new MemoryStream();
            line.WriteByte(Newline);
            JsonSerializer.Serialize(line, record, JsonSerializerOptions.Web);
            line.WriteByte(Newline);

            var gate = AppendGates[(uint)AppendPathComparer.GetHashCode(destination) % AppendGateCount];
            await gate.WaitAsync();
            try
            {
                using var file = await OpenAppendFileAsync(destination);
                var offset = 1;
                if (file.Length > 0)
                {
                    file.Seek(-1, SeekOrigin.End);
                    if (file.ReadByte() != Newline)
                        offset = 0;
                }
                file.Write(line.GetBuffer().AsSpan(offset, (int)line.Length - offset));
            }
            finally
            {
                gate.Release();
            }
        }
        catch (Exception exception) when (IsWriteFailure(exception))
        {
            Warn("Gantry could not append execution history to JSONL.");
        }
    }

    internal static async Task PostAsync(string url, ExecutionHistoryRecord record, bool splunk, HttpMessageHandler? handler = null)
    {
        var warning = splunk ? "Gantry could not send execution history to Splunk HEC."
            : "Gantry could not send execution history to the HTTPS sink.";
        try
        {
            var token = Environment.GetEnvironmentVariable(splunk ? "GANTRY_HISTORY_SPLUNK_TOKEN" : "GANTRY_HISTORY_BEARER_TOKEN");
            if (!Uri.TryCreate(url, UriKind.Absolute, out var endpoint) || !endpoint.IsWellFormedOriginalString() ||
                endpoint.Scheme != Uri.UriSchemeHttps || endpoint.GetLeftPart(UriPartial.Authority).Contains('@') ||
                endpoint.Query.Length > 0 || endpoint.Fragment.Length > 0 ||
                (token is null ? splunk : !IsValidToken(token)))
            {
                Warn(warning);
                return;
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            if (token is not null)
                request.Headers.Authorization = new AuthenticationHeaderValue(splunk ? "Splunk" : "Bearer", token);
            object payload = splunk ? new { @event = record } : record;
            request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(payload, JsonSerializerOptions.Web));
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

            using var client = new HttpClient(handler ?? CreateHttpHandler(), disposeHandler: handler is null)
            {
                Timeout = RequestTimeout
            };
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            if (!response.IsSuccessStatusCode)
                Warn(warning);
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or FormatException ||
            IsWriteFailure(exception))
        {
            Warn(warning);
        }
    }

    internal static SocketsHttpHandler CreateHttpHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        MaxResponseDrainSize = 0,
        ActivityHeadersPropagator = null
    };

    internal static void Warn(string message)
    {
        try
        {
            Console.Error.WriteLine($"{message} The exit code reflects the plan or apply result.");
        }
        catch (Exception outputError) when (outputError is IOException or ObjectDisposedException)
        {
            // A closed stderr cannot report the history failure.
        }
    }

    private static bool IsWriteFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or
            NotSupportedException or InvalidOperationException;

    private static bool IsValidToken(string token) => token.Length > 0 && token.All(character =>
        char.IsAsciiLetterOrDigit(character) || character is '-' or '.' or '_' or '~' or '+' or '/' or '=');

    private static async Task<FileStream> OpenAppendFileAsync(string destination)
    {
        const int maxRetries = 8;
        // Only retry opening the file. A write failure may have appended bytes already.
        for (var retry = 0; ; retry++)
        {
            try
            {
                return new FileStream(destination, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 1);
            }
            catch (IOException exception) when (retry < maxRetries && IsAppendContention(exception))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(20 << retry, 200)));
            }
        }
    }

    private static bool IsAppendContention(IOException exception) => OperatingSystem.IsWindows()
        ? exception.HResult is WindowsSharingViolation or WindowsLockViolation
        : exception.HResult == (OperatingSystem.IsLinux() ? LinuxWouldBlock : BsdWouldBlock);
}
