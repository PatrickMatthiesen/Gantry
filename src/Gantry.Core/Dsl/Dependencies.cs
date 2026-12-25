using System.Collections.Immutable;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;

namespace Gantry.Core.Dsl;

public abstract partial class StepBuilder
{
    public ValueRef<TResult> Compute<TFirst, TSecond, TThird, TResult>(
        ValueRef<TFirst> first, ValueRef<TSecond> second, ValueRef<TThird> third,
        Func<TFirst, TSecond, TThird, TResult> compute, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(compute);
        return Compute([first, second, third],
            values => compute(values.Read(first), values.Read(second), values.Read(third)), name);
    }

    public ValueRef<TResult> Compute<TFirst, TSecond, TThird, TFourth, TResult>(
        ValueRef<TFirst> first, ValueRef<TSecond> second, ValueRef<TThird> third, ValueRef<TFourth> fourth,
        Func<TFirst, TSecond, TThird, TFourth, TResult> compute, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(compute);
        return Compute([first, second, third, fourth],
            values => compute(values.Read(first), values.Read(second), values.Read(third), values.Read(fourth)), name);
    }

    /// <summary>Computes a value from the declared dependencies. The reader can only access these references.</summary>
    public ValueRef<TResult> Compute<TResult>(IEnumerable<ValueRef> dependencies,
        Func<IValueReader, TResult> compute, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(compute);
        return AddCompute(StepName(name, $"Compute {typeof(TResult).Name}"), SnapshotDependencies(dependencies), compute);
    }

    public ValueRef<ChangeResult> TransformFile<TFirst, TSecond>(
        PlatformProfile<string> path, ValueRef<TFirst> first, ValueRef<TSecond> second,
        Func<ReadOnlyMemory<byte>?, TFirst, TSecond, ReadOnlyMemory<byte>> transform,
        PlatformProfile<FileAccessSpec>? access = null, string? name = null, string? validateCommand = null, bool backup = false)
    {
        ArgumentNullException.ThrowIfNull(transform);
        return TransformFile(path, [first, second], (current, values) => transform(current, values.Read(first),
            values.Read(second)), access, name, validateCommand, backup);
    }

    public ValueRef<ChangeResult> TransformFile<TFirst, TSecond, TThird>(
        PlatformProfile<string> path, ValueRef<TFirst> first, ValueRef<TSecond> second, ValueRef<TThird> third,
        Func<ReadOnlyMemory<byte>?, TFirst, TSecond, TThird, ReadOnlyMemory<byte>> transform,
        PlatformProfile<FileAccessSpec>? access = null, string? name = null, string? validateCommand = null, bool backup = false)
    {
        ArgumentNullException.ThrowIfNull(transform);
        return TransformFile(path, [first, second, third], (current, values) => transform(current, values.Read(first),
            values.Read(second), values.Read(third)), access, name, validateCommand, backup);
    }

    public ValueRef<ChangeResult> TransformFile<TFirst, TSecond, TThird, TFourth>(
        PlatformProfile<string> path, ValueRef<TFirst> first, ValueRef<TSecond> second, ValueRef<TThird> third,
        ValueRef<TFourth> fourth, Func<ReadOnlyMemory<byte>?, TFirst, TSecond, TThird, TFourth, ReadOnlyMemory<byte>> transform,
        PlatformProfile<FileAccessSpec>? access = null, string? name = null, string? validateCommand = null, bool backup = false)
    {
        ArgumentNullException.ThrowIfNull(transform);
        return TransformFile(path, [first, second, third, fourth], (current, values) => transform(current, values.Read(first),
            values.Read(second), values.Read(third), values.Read(fourth)), access, name, validateCommand, backup);
    }

    /// <summary>Transforms current bytes using only the declared dependencies.</summary>
    public ValueRef<ChangeResult> TransformFile(PlatformProfile<string> path, IEnumerable<ValueRef> dependencies,
        Func<ReadOnlyMemory<byte>?, IValueReader, ReadOnlyMemory<byte>> transform,
        PlatformProfile<FileAccessSpec>? access = null, string? name = null, string? validateCommand = null, bool backup = false)
    {
        ArgumentNullException.ThrowIfNull(transform);
        return AddTransform(path, transform, SnapshotDependencies(dependencies), access, name, validateCommand, backup);
    }

    private static ImmutableArray<ValueRef> SnapshotDependencies(IEnumerable<ValueRef> dependencies)
    {
        ArgumentNullException.ThrowIfNull(dependencies);
        var snapshot = dependencies.ToImmutableArray();
        if (snapshot.Any(reference => reference is null))
            throw new ArgumentException("Expected non-null value references.", nameof(dependencies));
        return snapshot;
    }
}
