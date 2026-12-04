using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Text;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Engine.Testing;

namespace Gantry.Testing;

/// <summary>Configures and asserts the in-memory state of a single target.</summary>
public sealed class TargetFixture
{
    private readonly InMemoryTarget _host;
    private readonly ConcurrentQueue<ShellCommand> _commands = new();

    internal TargetFixture(InMemoryTarget host)
    {
        _host = host;
        host.ThrowOnUnhandledCommand = true;
        host.CommandHandler = (_, command, _) =>
        {
            _commands.Enqueue(command with
            {
                Environment = command.Environment is { } environment
                    ? new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(environment))
                    : null
            });
            return ValueTask.FromResult<CommandResult?>(null);
        };
    }

    public TargetHost Target => _host.Target;
    internal int UnhandledCommandCount => _host.UnhandledCommandCount;

    /// <summary>A snapshot of all commands executed so far, including built-in simulation and plan probes.</summary>
    public IReadOnlyList<ShellCommand> Commands => Array.AsReadOnly(_commands.ToArray());

    public TargetFixture WithFile(string path, string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        return WithFile(path, Encoding.UTF8.GetBytes(content));
    }

    public TargetFixture WithFile(string path, ReadOnlyMemory<byte> content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _host.Files[path] = content.ToArray();
        if (Target.Os == TargetOs.Linux)
            _host.Modes.TryAdd(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        return this;
    }

    public TargetFixture WithService(string name, ServiceState state)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (state == ServiceState.Missing)
            _host.Services.TryRemove(name, out _);
        else
            _host.Services[name] = state;
        return this;
    }

    /// <summary>Registers a response for an exact, case-sensitive script match.</summary>
    public TargetFixture WithCommandResponse(string script, CommandResult result)
    {
        ArgumentNullException.ThrowIfNull(script);
        ArgumentNullException.ThrowIfNull(result);
        return WithCommandResponses(script, result);
    }

    /// <summary>Registers exact script responses in order. The final response repeats on subsequent calls.</summary>
    public TargetFixture WithCommandResponses(string script, params CommandResult[] responses)
    {
        _host.WithCommandResponses(script, responses);
        return this;
    }

    public void AssertFile(string path, string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        AssertFile(path, Encoding.UTF8.GetBytes(content));
    }

    public void AssertFile(string path, ReadOnlyMemory<byte> content)
    {
        if (!_host.Files.TryGetValue(path, out var actual))
            throw new InvalidOperationException($"Expected file '{path}' on target '{Target.Id}' to exist.");
        if (!actual.AsSpan().SequenceEqual(content.Span))
            throw new InvalidOperationException($"File '{path}' on target '{Target.Id}' has different content than expected.");
    }

    public void AssertFileMissing(string path)
    {
        if (_host.Files.ContainsKey(path))
            throw new InvalidOperationException($"Expected file '{path}' on target '{Target.Id}' to be missing.");
    }

    public void AssertService(string name, ServiceState state)
    {
        var actual = _host.Services.GetValueOrDefault(name, ServiceState.Missing);
        if (actual != state)
            throw new InvalidOperationException(
                $"Expected service '{name}' on target '{Target.Id}' to be {state}, but it was {actual}.");
    }

    /// <summary>Requires at least one exact script match, or exactly the supplied count.</summary>
    public void AssertCommandInvoked(string script, int? count = null)
    {
        ArgumentNullException.ThrowIfNull(script);
        if (count is < 0)
            throw new ArgumentOutOfRangeException(nameof(count));
        var actual = Commands.Count(command => command.Script == script);
        if (count is { } expected ? actual != expected : actual == 0)
        {
            var expectation = count?.ToString() ?? "at least one";
            throw new InvalidOperationException(
                $"Expected {expectation} invocation(s) of the specified command on target '{Target.Id}', but observed {actual}.");
        }
    }
}
