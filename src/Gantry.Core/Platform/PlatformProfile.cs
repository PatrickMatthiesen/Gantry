using System.Diagnostics.CodeAnalysis;
using Gantry.Core.Ir;
using Gantry.Core.Model;

namespace Gantry.Core.Platform;

public interface IPlatformSpec
{
    TargetOs Os { get; }
}

public sealed record PlatformProfile<T>
{
    private readonly T? _linux;
    private readonly T? _windows;

    public PlatformProfile(T linux, T windows)
    {
        Validate(linux, TargetOs.Linux, nameof(linux));
        Validate(windows, TargetOs.Windows, nameof(windows));
        _linux = linux;
        _windows = windows;
        HasLinux = true;
        HasWindows = true;
    }

    private PlatformProfile(TargetOs os, T value)
    {
        Validate(value, os, nameof(value));
        if (os == TargetOs.Linux)
        {
            HasLinux = true;
            _linux = value;
        }
        else
        {
            HasWindows = true;
            _windows = value;
        }
    }

    private PlatformProfile(ValueRef<T> reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        Reference = reference;
        HasLinux = true;
        HasWindows = true;
    }

    public ValueRef<T>? Reference { get; }
    public bool HasLinux { get; }
    public bool HasWindows { get; }
    public T Linux => Select(TargetOs.Linux);
    public T Windows => Select(TargetOs.Windows);

    public static PlatformProfile<T> LinuxOnly(T value) => new(TargetOs.Linux, value);

    public static PlatformProfile<T> WindowsOnly(T value) => new(TargetOs.Windows, value);

    public static PlatformProfile<T> FromValue(ValueRef<T> reference) => new(reference);

    public T Resolve(TargetOs os, IValueReader values)
    {
        if (Reference is null)
            return Select(os);

        var value = values.Read(Reference);
        Validate(value, os, nameof(Reference));
        return value;
    }

    public T Select(TargetOs os) => TrySelect(os, out var value)
        ? value
        : throw new InvalidOperationException(Reference is null
            ? $"The profile has no specification for {os}."
            : "The profile must be resolved against the current target.");

    /// <summary>Returns the static specification, if one is available.</summary>
    public bool TrySelect(TargetOs os, [MaybeNullWhen(false)] out T value)
    {
        switch (os)
        {
            case TargetOs.Linux:
                value = _linux!;
                return HasLinux && Reference is null;
            case TargetOs.Windows:
                value = _windows!;
                return HasWindows && Reference is null;
            default:
                throw new ArgumentOutOfRangeException(nameof(os));
        }
    }

    public override string ToString() => $"PlatformProfile {{ HasLinux = {HasLinux}, HasWindows = {HasWindows} }}";

    private static void Validate(T value, TargetOs expected, string parameter)
    {
        ArgumentNullException.ThrowIfNull(value, parameter);
        if (value is IPlatformSpec spec && spec.Os != expected)
            throw new ArgumentException($"Expected a specification for {expected}.", parameter);
    }
}

public static class PlatformProfile
{
    public static PlatformProfile<T> Select<T>(T linux, T windows) => new(linux, windows);

    public static PlatformProfile<FileAccessSpec> Select(PosixFileAccess linux, NtfsFileAccess windows) =>
        new(linux, windows);

    public static PlatformProfile<ServiceSpec> Select(SystemdServiceSpec linux, WindowsServiceSpec windows) =>
        new(linux, windows);
}

public abstract record FileAccessSpec(TargetOs Os) : IPlatformSpec;

public sealed record PosixFileAccess(string? Owner, string? Group, UnixFileMode Mode)
    : FileAccessSpec(TargetOs.Linux);

public enum NtfsAccessMode
{
    /// <summary>Protects the DACL and replaces all ACEs with the exact declared allow rules.</summary>
    Exact,

    /// <summary>Preserves inherited, unrelated, and Deny ACEs while additively ensuring each declared allow grant is present.</summary>
    Grant
}

public sealed record NtfsFileAccess(
    IReadOnlyList<string> Read,
    IReadOnlyList<string> Write,
    IReadOnlyList<string> FullControl,
    NtfsAccessMode Mode = NtfsAccessMode.Exact) : FileAccessSpec(TargetOs.Windows);

public abstract record ServiceSpec(TargetOs Os, string Name) : IPlatformSpec;

public sealed record SystemdServiceSpec(string Name, string? User = null, string? WorkingDirectory = null, bool? Enabled = null)
    : ServiceSpec(TargetOs.Linux, Name);

public enum WindowsServiceStartupType
{
    Automatic,
    AutomaticDelayed,
    Manual,
    Disabled
}

public sealed record WindowsServiceSpec(string Name, string? Account, WindowsServiceStartupType StartupType)
    : ServiceSpec(TargetOs.Windows, Name);
