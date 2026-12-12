using System.Net.Http.Headers;
using System.Security;
using System.Text.Json;

namespace Gantry.Cli;

internal static class ExecutionHistorySinks
{
    private const byte Newline = (byte)'\n';
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);

    public static async Task AppendAsync(string path, object artifact)
    {
        try
        {
            var destination = Path.GetFullPath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);

            using var line = new MemoryStream();
            line.WriteByte(Newline);
            JsonSerializer.Serialize(line, artifact, JsonSerializerOptions.Web);
            line.WriteByte(Newline);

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
        catch (Exception exception) when (IsWriteFailure(exception))
        {
            Warn("Gantry could not append execution history to JSONL.");
        }
    }

    public static async Task PostAsync(string? url, object artifact, bool splunk, HttpMessageHandler? handler = null)
    {
        if (url is null)
            return;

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
            var payload = splunk ? new { @event = artifact } : artifact;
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

    internal static bool IsWriteFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or
            NotSupportedException or InvalidOperationException;

    private static bool IsValidToken(string token) => token.Length > 0 && token.All(character =>
        char.IsAsciiLetterOrDigit(character) || character is '-' or '.' or '_' or '~' or '+' or '/' or '=');

    private static async Task<FileStream> OpenAppendFileAsync(string destination)
    {
        // Only retry opening the file. A write failure may have appended bytes already.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(destination, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 1);
            }
            catch (IOException) when (attempt < 5)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(20));
            }
        }
    }
}
