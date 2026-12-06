using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Gantry.Modules.Docker;
using Xunit;

namespace Gantry.Tests;

public sealed class DockerComposeHashModelTests
{
    // Compose's canonical JSON uses two-space indentation, including for nested maps and arrays.
    private const string Config = """
        {
          "name": "demo",
          "services": {
            "db": {
              "image": "postgres:alpine"
            },
            "web": {
              "depends_on": {
                "db": {
                  "condition": "service_started",
                  "required": true
                },
                "zoptional": {
                  "condition": "service_started",
                  "required": false
                }
              },
              "deploy": {
                "resources": {
                  "limits": {
                    "memory": "67108864"
                  }
                }
              },
              "environment": {
                "FOUR$$$$": "four$$$$",
                "QUOTE\"$$": "quote\"$$value",
                "SLASH\\$$": "backslash\\$$value"
              },
              "image": "nginx:alpine",
              "labels": {
                "com.example.$$label": "$$VALUE",
                "plain": "\"$$not-a-key\": $$VALUE"
              },
              "logging": {
                "driver": "json-file",
                "options": {
                  "max-size": "10m"
                }
              },
              "networks": {
                "default": {
                  "aliases": [
                    "web"
                  ]
                }
              }
            },
            "worker": {
              "image": "alpine",
              "ipc": "service:db",
              "network_mode": "service:db",
              "pid": "service:db",
              "volumes_from": [
                "db:ro",
                "container:legacy:rw"
              ]
            }
          },
          "networks": {
            "default": {
              "name": "demo_default"
            }
          }
        }
        """;

    [Fact]
    public async Task NativeHashModelPrunesDependenciesAndDecodesOnlyMemberNames()
    {
        var selectedId = new string('a', 64);
        var containers = string.Join('\n', new[]
        {
            Container('b', "/demo-db-2", "False"),
            Container('c', "/demo-db-0", "True"),
            Container('a', "/demo-db-10", "False")
        });
        var output = OperatingSystem.IsWindows()
            ? await RunWindowsHashModel(containers)
            : await RunLinuxHashModel(containers);

        using var original = JsonDocument.Parse(Config);
        using var rewritten = JsonDocument.Parse(output);
        var originalWeb = original.RootElement.GetProperty("services").GetProperty("web");
        var services = rewritten.RootElement.GetProperty("services");
        var web = services.GetProperty("web");
        var dependency = Assert.Single(web.GetProperty("depends_on").EnumerateObject());
        Assert.Equal("db", dependency.Name);
        Assert.True(JsonElement.DeepEquals(originalWeb.GetProperty("depends_on").GetProperty("db"), dependency.Value));
        foreach (var key in new[] { "deploy", "logging", "networks" })
            Assert.True(JsonElement.DeepEquals(originalWeb.GetProperty(key), web.GetProperty(key)), key);

        var environment = web.GetProperty("environment");
        Assert.Equal(3, environment.EnumerateObject().Count());
        Assert.Equal("four$$$$", environment.GetProperty("FOUR$$").GetString());
        Assert.Equal("quote\"$$value", environment.GetProperty("QUOTE\"$").GetString());
        Assert.Equal("backslash\\$$value", environment.GetProperty("SLASH\\$").GetString());
        var labels = web.GetProperty("labels");
        Assert.Equal(2, labels.EnumerateObject().Count());
        Assert.Equal("$$VALUE", labels.GetProperty("com.example.$label").GetString());
        Assert.Equal("\"$$not-a-key\": $$VALUE", labels.GetProperty("plain").GetString());

        var worker = services.GetProperty("worker");
        foreach (var key in new[] { "ipc", "network_mode", "pid" })
            Assert.Equal("container:" + selectedId, worker.GetProperty(key).GetString());
        Assert.Equal(new[] { selectedId, "legacy" },
            worker.GetProperty("volumes_from").EnumerateArray().Select(item => item.GetString()));
    }

    private static string Container(char id, string name, string oneOff) => JsonSerializer.Serialize(new
    {
        Id = new string(id, 64),
        Service = "db",
        ConfigHash = new string('d', 64),
        OneOff = oneOff,
        Name = name
    });

    private static Task<string> RunLinuxHashModel(string containers)
    {
        var start = new ProcessStartInfo("awk");
        start.ArgumentList.Add(ComposeStackExtensions.LinuxHashModel.ReplaceLineEndings("\n"));
        start.Environment["LC_ALL"] = "C";
        return Run(start, containers + "\ngantry-compose-config\n" + Config.ReplaceLineEndings("\n") + "\n");
    }

    private static Task<string> RunWindowsHashModel(string containers)
    {
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            [Console]::OutputEncoding = [Text.Encoding]::UTF8
            $config = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{{Encode(Config)}}'))
            $containers = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{{Encode(containers)}}')) -split '\r?\n'
            {{ComposeStackExtensions.WindowsHashModel}}
            [Console]::Write($hashConfig)
            """;
        var start = new ProcessStartInfo("powershell.exe");
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand",
            Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) })
            start.ArgumentList.Add(argument);
        return Run(start);
    }

    private static string Encode(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));

    private static async Task<string> Run(ProcessStartInfo start, string? input = null)
    {
        start.UseShellExecute = false;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        start.StandardOutputEncoding = Encoding.UTF8;
        start.StandardErrorEncoding = Encoding.UTF8;
        start.RedirectStandardInput = input is not null;
        if (input is not null)
            start.StandardInputEncoding = new UTF8Encoding(false);
        using var process = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            if (input is not null)
            {
                await process.StandardInput.WriteAsync(input.AsMemory(), timeout.Token);
                process.StandardInput.Close();
            }
            await process.WaitForExitAsync(timeout.Token);
            Assert.True(process.ExitCode == 0, await stderr);
            return await stdout;
        }
        finally
        {
            if (!process.HasExited)
                process.Kill();
        }
    }
}
