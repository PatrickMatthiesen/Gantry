using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Gantry.Core.Dsl;
using Gantry.Core.Ir;
using Gantry.Core.Platform;

namespace Gantry.Modules.Apt;

public static class AptConfigurationExtensions
{
    private static readonly PosixFileAccess ConfigurationAccess = new("root", "root",
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

    /// <summary>Writes a binary APT repository in deb822 format. The keyring must already exist on the target.</summary>
    /// <param name="builder">The step builder.</param>
    /// <param name="id">The file name without the .sources extension.</param>
    /// <param name="uri">An absolute HTTP, HTTPS or local file repository URI.</param>
    /// <param name="suites">Distribution suites, or exact repository paths ending in a slash.</param>
    /// <param name="components">Repository components. Omit components for exact repository paths.</param>
    /// <param name="signedBy">An absolute Linux keyring file path.</param>
    /// <param name="name">An optional step display name.</param>
    public static ValueRef<ChangeResult> EnsureAptRepository(
        this StepBuilder builder, string id, string uri, IEnumerable<string> suites,
        IEnumerable<string> components, string signedBy, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ValidateId(id);
        ValidateUri(uri);
        ValidateKeyring(signedBy);

        var suiteList = ValidateList(suites, IsSuite, nameof(suites));
        var componentList = ValidateList(components, IsComponent, nameof(components), allowEmpty: true);
        var exactPaths = suiteList[0].EndsWith('/');
        if (suiteList.Any(suite => suite.EndsWith('/') != exactPaths))
            throw new ArgumentException("Cannot mix distribution suites and exact repository paths.", nameof(suites));
        if (exactPaths != (componentList.Length == 0))
            throw new ArgumentException("Components are required for distribution suites and forbidden for exact paths.", nameof(components));

        var content = $"Types: deb\nURIs: {uri}\nSuites: {string.Join(' ', suiteList)}\n";
        if (componentList.Length > 0)
            content += $"Components: {string.Join(' ', componentList)}\n";
        content += $"Signed-By: {signedBy}\n";

        return WriteConfiguration(builder, $"/etc/apt/sources.list.d/{id}.sources",
            content, name ?? $"Ensure APT repository {id}");
    }

    /// <summary>Writes an APT preference containing one pin record. Package selectors support names, simple
    /// glob patterns, source package prefixes and architecture qualifiers.</summary>
    /// <param name="builder">The step builder.</param>
    /// <param name="id">The file name without the .pref extension.</param>
    /// <param name="packages">Package selectors, such as "curl", "libcurl*" or "*".</param>
    /// <param name="pin">An APT version, source-version, origin or release pin expression.</param>
    /// <param name="priority">A nonzero APT pin priority between -32767 and 32767, inclusive.</param>
    /// <param name="name">An optional step display name.</param>
    public static ValueRef<ChangeResult> EnsureAptPin(
        this StepBuilder builder, string id, IEnumerable<string> packages, string pin,
        int priority, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ValidateId(id);
        var packageList = ValidateList(packages, IsPackageSelector, nameof(packages));
        ValidatePin(pin);
        if (packageList.All(package => package == "*") &&
            (pin.StartsWith("version ", StringComparison.Ordinal) ||
             pin.StartsWith("source-version ", StringComparison.Ordinal)))
            throw new ArgumentException("A version pin requires a specific package selector, not Package: *.", nameof(packages));
        if (priority is 0 or < -short.MaxValue or > short.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(priority), "Use a nonzero APT pin priority between -32767 and 32767.");

        var content = $"Package: {string.Join(' ', packageList)}\nPin: {pin}\n" +
            $"Pin-Priority: {priority.ToString(CultureInfo.InvariantCulture)}\n";
        return WriteConfiguration(builder, $"/etc/apt/preferences.d/{id}.pref",
            content, name ?? $"Ensure APT pin {id}");
    }

    private static ValueRef<ChangeResult> WriteConfiguration(StepBuilder builder, string path, string content, string name) =>
        builder.WriteFile(builder.Platform.Linux(path), Encoding.UTF8.GetBytes(content),
            builder.Platform.Linux(ConfigurationAccess), name);

    private static void ValidateId(string id)
    {
        if (id is null || id.Length > 247 || !Regex.IsMatch(id, @"\A[A-Za-z0-9][A-Za-z0-9_-]*\z"))
            throw new ArgumentException("Use a file identifier containing only letters, digits, underscores and hyphens.", nameof(id));
    }

    private static void ValidateUri(string uri)
    {
        if (uri is null || uri.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '#' or '\\'))
            throw new ArgumentException("Use an absolute repository URI without fragments or whitespace.", nameof(uri));

        // APT accepts file:/path, which System.Uri expects in file:///path form.
        var normalized = uri.StartsWith("file:/", StringComparison.OrdinalIgnoreCase) &&
            !uri.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
            ? "file://" + uri[5..]
            : uri;
        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var parsed) ||
            parsed.Scheme is not ("http" or "https" or "file") ||
            !string.IsNullOrEmpty(parsed.UserInfo) ||
            (parsed.IsFile ? !normalized.StartsWith("file:///", StringComparison.OrdinalIgnoreCase) :
                !uri.StartsWith(parsed.Scheme + "://", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(parsed.Host)))
            throw new ArgumentException("Use an absolute HTTP, HTTPS or local file URI without credentials.", nameof(uri));
    }

    private static void ValidateKeyring(string signedBy)
    {
        if (signedBy is null || !signedBy.StartsWith('/') ||
            !signedBy[1..].Split('/').All(IsPathSegment))
            throw new ArgumentException("Use an absolute keyring file path with no whitespace or traversal segments.", nameof(signedBy));
    }

    private static bool IsPathSegment(string value) =>
        value is not ("." or "..") && Regex.IsMatch(value, @"\A[A-Za-z0-9._+@-]+\z");

    private static bool IsSuite(string value)
    {
        if (value is "/" or "./")
            return true;
        if (!value.EndsWith('/'))
            return IsComponent(value);

        var path = value.StartsWith("./", StringComparison.Ordinal) ? value[2..] :
            value.StartsWith('/') ? value[1..] : value;
        return path[..^1].Split('/').All(IsPathSegment);
    }

    private static bool IsComponent(string value) =>
        value.Split('/').All(part => Regex.IsMatch(part, @"\A[A-Za-z0-9][A-Za-z0-9.+_-]*\z"));

    private static bool IsPackageSelector(string value) =>
        Regex.IsMatch(value, @"\A(?:src:)?[a-z0-9*?][a-z0-9.+*?-]*(?::[a-z0-9][a-z0-9-]*)?\z");

    private static string[] ValidateList(IEnumerable<string> values, Func<string, bool> validate,
        string parameter, bool allowEmpty = false)
    {
        ArgumentNullException.ThrowIfNull(values, parameter);
        var items = values.ToArray();
        if ((!allowEmpty && items.Length == 0) || items.Any(value => value is null || !validate(value)))
            throw new ArgumentException("The list contains an invalid token or has no required entries.", parameter);
        return items;
    }

    private static void ValidatePin(string pin)
    {
        if (pin is null || pin.Any(c => char.IsControl(c) || (char.IsWhiteSpace(c) && c != ' ') || c == '#') ||
            pin != pin.Trim())
            throw new ArgumentException("Use a single-line APT pin expression without comments.", nameof(pin));

        var separator = pin.IndexOf(' ');
        if (separator > 0 && separator < pin.Length - 1)
        {
            var kind = pin[..separator];
            var expression = pin[(separator + 1)..].TrimStart(' ');
            var valid = kind switch
            {
                "version" or "source-version" => Regex.IsMatch(expression, @"\A[A-Za-z0-9.+~:*?-]+\z"),
                "origin" => Regex.IsMatch(expression, @"\A(?:[A-Za-z0-9.*?:-]+|""[A-Za-z0-9.*?:-]*"")\z"),
                "release" => expression.Split(',').All(clause => Regex.IsMatch(clause.Trim(),
                    @"\A[anvcolb]=[^=, ](?:[^=,]*[^=, ])?\z")),
                _ => false
            };
            if (valid)
                return;
        }

        throw new ArgumentException("Use a version, source-version, origin or release pin expression.", nameof(pin));
    }
}
