using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Immutable;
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
    private readonly ConcurrentQueue<(Func<ShellCommand, bool> Predicate, Queue<CommandResult> Responses)> _predicateResponses = new();
    private int _failedPredicateCount;

    internal TargetFixture(InMemoryTarget host)
    {
        _host = host;
        host.ThrowOnUnhandledCommand = true;
        host.CommandHandler = (_, command, _) =>
        {
            var recorded = command with
            {
                Environment = SnapshotEnvironment(command.Environment)
            };
            _commands.Enqueue(recorded);
            foreach (var (predicate, responses) in _predicateResponses)
            {
                bool matches;
                try
                {
                    matches = predicate(recorded);
                }
                catch
                {
                    Interlocked.Increment(ref _failedPredicateCount);
                    throw;
                }
                if (!matches)
                    continue;
                lock (responses)
                    return ValueTask.FromResult<CommandResult?>(responses.Count > 1 ? responses.Dequeue() : responses.Peek());
            }
            return ValueTask.FromResult<CommandResult?>(null);
        };
    }

    public TargetHost Target => _host.Target;
    internal int UnhandledCommandCount => _host.UnhandledCommandCount;
    internal int FailedPredicateCount => Volatile.Read(ref _failedPredicateCount);

    private static IReadOnlyDictionary<string, string>? SnapshotEnvironment(IReadOnlyDictionary<string, string>? environment) =>
        environment switch
        {
            null => null,
            IImmutableDictionary<string, string> or FrozenDictionary<string, string> => environment,
            SortedDictionary<string, string> sorted => new ReadOnlyDictionary<string, string>(new SortedDictionary<string, string>(sorted, sorted.Comparer)),
            SortedList<string, string> sorted => new ReadOnlyDictionary<string, string>(new SortedList<string, string>(sorted, sorted.Comparer)),
            _ => new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(environment, environment switch
            {
                Dictionary<string, string> dictionary => dictionary.Comparer,
                ConcurrentDictionary<string, string> concurrent => concurrent.Comparer,
                _ => StringComparer.Ordinal
            }))
        };

    /// <summary>A snapshot of all commands executed so far, including built-in simulation and plan probes.</summary>
    public IReadOnlyList<ShellCommand> Commands => Array.AsReadOnly(_commands.ToArray());

    /// <summary>A snapshot of successfully simulated service actions.</summary>
    public IReadOnlyList<(string Name, ServiceAction Action)> ServiceActions => _host.ServiceActions;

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

    /// <summary>Registers a response for commands matching a predicate. The first matching predicate takes precedence over exact script matches.</summary>
    public TargetFixture WithCommandResponse(Func<ShellCommand, bool> predicate, CommandResult result)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        ArgumentNullException.ThrowIfNull(result);
        return WithCommandResponses(predicate, result);
    }

    /// <summary>Registers responses for commands matching a predicate. The first matching predicate takes precedence over exact script matches, and the final response repeats.</summary>
    public TargetFixture WithCommandResponses(Func<ShellCommand, bool> predicate, params CommandResult[] responses)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        ArgumentNullException.ThrowIfNull(responses);
        if (responses.Length == 0 || responses.Any(response => response is null))
            throw new ArgumentException("At least one non-null response is required.", nameof(responses));
        _predicateResponses.Enqueue((predicate, new Queue<CommandResult>(responses)));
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

    /// <summary>Requires at least one successful simulated action for the service, or exactly the supplied count.</summary>
    public void AssertServiceAction(string name, ServiceAction action, int? count = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (count is < 0)
            throw new ArgumentOutOfRangeException(nameof(count));
        var comparison = Target.Os == TargetOs.Windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var actual = ServiceActions.Count(entry => entry.Action == action &&
            string.Equals(entry.Name, name, comparison));
        if (count is { } expected ? actual != expected : actual == 0)
        {
            var expectation = count?.ToString() ?? "at least one";
            throw new InvalidOperationException(
                $"Expected {expectation} {action} action(s) for service '{name}' on target '{Target.Id}', but observed {actual}.");
        }
    }

    /// <summary>Requires at least one exact script match, or exactly the supplied count.</summary>
    public void AssertCommandInvoked(string script, int? count = null)
    {
        ArgumentNullException.ThrowIfNull(script);
        AssertCommandInvoked(command => command.Script == script, count);
    }

    /// <summary>Requires at least one command matching the predicate, or exactly the supplied count.</summary>
    public void AssertCommandInvoked(Func<ShellCommand, bool> predicate, int? count = null)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        if (count is < 0)
            throw new ArgumentOutOfRangeException(nameof(count));
        var actual = Commands.Count(predicate);
        if (count is { } expected ? actual != expected : actual == 0)
        {
            var expectation = count?.ToString() ?? "at least one";
            throw new InvalidOperationException(
                $"Expected {expectation} invocation(s) of the specified command on target '{Target.Id}', but observed {actual}.");
        }
    }
}
