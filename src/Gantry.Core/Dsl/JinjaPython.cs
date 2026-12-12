using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Gantry.Core.Dsl;

internal static class JinjaPython
{
    private const int MaxOutputBytes = 1024 * 1024;

    internal static ReadOnlyMemory<byte> Render(string pythonExecutable, ReadOnlyMemory<byte> request) =>
        RenderAsync(pythonExecutable, request).GetAwaiter().GetResult();

    private static async Task<ReadOnlyMemory<byte>> RenderAsync(string pythonExecutable, ReadOnlyMemory<byte> request)
    {
        var startInfo = new ProcessStartInfo(pythonExecutable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false)
        };
        startInfo.ArgumentList.Add("-I");
        startInfo.ArgumentList.Add("-B");
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(RenderScript);

        using var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Win32Exception)
        {
            throw new JinjaRenderException("Could not start the configured Jinja Python executable.");
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        try
        {
            var input = SendRequest(process.StandardInput.BaseStream, request, token);
            var output = ReadOutput(process.StandardOutput.BaseStream, token);
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            var exit = process.WaitForExitAsync(token);
            await Task.WhenAll(input, output, errors, exit).WaitAsync(token).ConfigureAwait(false);

            if (process.ExitCode != 0)
                throw new JinjaRenderException(ExplainFailure(process.ExitCode));
            if (!await input.ConfigureAwait(false))
                throw new JinjaRenderException("The Jinja Python process did not accept the template request.");
            return await output.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw new JinjaRenderException("Jinja rendering exceeded the 10 second time limit.");
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
            }
        }
    }

    private static async Task<bool> SendRequest(Stream input, ReadOnlyMemory<byte> request, CancellationToken token)
    {
        using (input)
        {
            try
            {
                await input.WriteAsync(request, token).ConfigureAwait(false);
                return true;
            }
            catch (IOException)
            {
                // Python may close stdin during startup. The exit code identifies that failure.
                return false;
            }
        }
    }

    private static async Task<ReadOnlyMemory<byte>> ReadOutput(Stream output, CancellationToken token)
    {
        using var bytes = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await output.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            if (bytes.Length + read > MaxOutputBytes)
                throw new JinjaRenderException("Jinja output exceeds the 1 MiB limit.");
            bytes.Write(buffer, 0, read);
        }
        return bytes.ToArray();
    }

    // Error codes keep Python diagnostics, which can include template source or variable values, out of Gantry logs.
    private static string ExplainFailure(int code) => code switch
    {
        10 => "The configured Python executable needs Jinja2 3.1.6 or a newer 3.x release.",
        11 => "Jinja template includes, inheritance, imports and Ansible lookups are not supported.",
        12 => "The Jinja template contains invalid syntax or an unsupported filter or test.",
        13 => "The Jinja template used an undefined variable or attribute.",
        14 => "The Jinja template attempted an operation blocked by the sandbox.",
        15 => "Jinja output exceeds the 1 MiB limit.",
        _ => "The Jinja Python process failed to render the template."
    };

    private const string RenderScript = """
        import json
        import sys
        from importlib.metadata import version

        try:
            from jinja2 import StrictUndefined, TemplateError, TemplateSyntaxError, UndefinedError, nodes
            from jinja2.exceptions import SecurityError
            from jinja2.sandbox import ImmutableSandboxedEnvironment

            release = tuple(int(part) for part in version("Jinja2").split("+", 1)[0].split(".")[:3])
            if release[:1] != (3,) or release < (3, 1, 6):
                sys.exit(10)
        except Exception:
            sys.exit(10)

        request = json.load(sys.stdin.buffer)
        env = ImmutableSandboxedEnvironment(undefined=StrictUndefined, trim_blocks=True, keep_trailing_newline=True)
        del env.filters["random"]
        del env.globals["lipsum"]

        try:
            tree = env.parse(request["source"])
            if next(tree.find_all((nodes.Include, nodes.Extends, nodes.Import, nodes.FromImport)), None) is not None:
                sys.exit(11)
            for call in tree.find_all(nodes.Call):
                if isinstance(call.node, nodes.Name) and call.node.name in {"lookup", "query", "q"}:
                    sys.exit(11)
            if (any(node.name not in env.filters for node in tree.find_all(nodes.Filter))
                    or any(node.name not in env.tests for node in tree.find_all(nodes.Test))):
                sys.exit(12)

            remaining = 1024 * 1024
            template = env.from_string(tree)
            for chunk in template.generate(request["variables"]):
                data = chunk.encode("utf-8")
                remaining -= len(data)
                if remaining < 0:
                    sys.exit(15)
                sys.stdout.buffer.write(data)
        except TemplateSyntaxError:
            sys.exit(12)
        except UndefinedError:
            sys.exit(13)
        except SecurityError:
            sys.exit(14)
        except TemplateError:
            sys.exit(16)
        """;
}

internal sealed class JinjaRenderException(string message) : Exception(message);
