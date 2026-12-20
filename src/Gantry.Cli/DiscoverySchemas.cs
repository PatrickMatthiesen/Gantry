using Gantry.Core.Model;

namespace Gantry.Cli;

internal static class DiscoverySchemas
{
    public static IReadOnlyList<string> Names { get; } = ["solution", "environment", "project", "project-environment"];

    private static readonly object Text = new { type = "string" };
    private static readonly object NonEmptyText = new { type = "string", pattern = @"\S" };
    private static readonly object OptionalText = new { type = new[] { "string", "null" } };
    private static readonly object Boolean = new { type = "boolean" };
    private static readonly object Integer = new { type = "integer" };
    private static readonly object Port = new { type = "integer", minimum = 1, maximum = 65535 };
    private static readonly object Map = new { type = "object" };
    private static readonly object Proxies = new { type = "object", additionalProperties = Reference("sshProxy") };

    public static Dictionary<string, object> Create(string name)
    {
        var root = name switch
        {
            "solution" => Solution(),
            "environment" => Environment(),
            "project" => Project(includeTargetSchemas: true),
            "project-environment" => Project(includeTargetSchemas: false),
            _ => throw new ArgumentOutOfRangeException(nameof(name))
        };
        root["$schema"] = "https://json-schema.org/draft/2020-12/schema";
        root["title"] = $"Gantry {name} configuration";
        root["description"] = "Structural validation for a Gantry YAML configuration file. Gantry checks resolved configuration and cross-file rules separately.";
        root["x-gantry-schema-version"] = 1;
        root["$defs"] = Definitions();
        return root;
    }

    private static Dictionary<string, object> Solution()
    {
        var schema = Object(new
        {
            name = NonEmptyText,
            host = NonEmptyText,
            environments = ArrayOf(NonEmptyText),
            projects = ArrayOf(NonEmptyText),
            pipelineProjects = ArrayOf(NonEmptyText),
            defaultEnvironment = NonEmptyText,
            defaults = Map,
            environmentSchema = Reference("inputSchema"),
            targetSchemas = ArrayOf(Reference("targetSchema")),
            sshProxies = Proxies,
            defaultProxy = NonEmptyText
        }, "name");
        schema["not"] = new { required = new[] { "projects", "pipelineProjects" } };
        return schema;
    }

    private static Dictionary<string, object> Environment() => Object(new
    {
        name = NonEmptyText,
        inputs = Map,
        targets = ArrayOf(Reference("environmentTarget")),
        secretProviders = ArrayOf(Reference("secretProvider")),
        @protected = Boolean,
        sshProxies = Proxies,
        defaultProxy = NonEmptyText,
        defaultUser = NonEmptyText,
        defaultElevate = Boolean
    });

    private static Dictionary<string, object> Project(bool includeTargetSchemas)
    {
        var properties = new Dictionary<string, object>
        {
            ["inputs"] = Map,
            ["targets"] = ArrayOf(Reference("targetOverlay")),
            ["sshProxies"] = Proxies,
            ["defaultProxy"] = NonEmptyText
        };
        if (includeTargetSchemas)
            properties.Add("targetSchemas", ArrayOf(Reference("targetSchema")));
        return Object(properties);
    }

    private static Dictionary<string, object> Definitions()
    {
        var target = new
        {
            id = NonEmptyText,
            address = NonEmptyText,
            os = NamesOf<TargetOs>(),
            port = Port,
            user = NonEmptyText,
            elevate = Boolean,
            groups = ArrayOf(NonEmptyText),
            packageManager = new
            {
                type = "string",
                pattern = "^[A-Za-z][A-Za-z0-9._-]*(?![\\s\\S])",
                description = "Explicit package manager identifier. Portable packages use apt or dnf on Linux and winget on Windows. Omit to inherit a value from a lower layer."
            },
            requiredProtocols = new
            {
                type = "array",
                items = new { type = "string", pattern = "^[A-Za-z][A-Za-z0-9._-]*$" },
                uniqueItems = true,
                description = "Case-insensitive protocol identifiers for explicit ping. Omit to inherit or use an empty array to clear inherited protocols."
            },
            variables = Map,
            proxy = NonEmptyText
        };
        return new()
        {
            ["environmentTarget"] = Object(target, "id", "address", "os"),
            ["targetOverlay"] = Object(target, "id"),
            ["secretProvider"] = Object(new { id = NonEmptyText, kind = NonEmptyText, settings = Map }, "id", "kind"),
            ["sshProxy"] = Object(new
            {
                kind = NamesOf<SshProxyKind>(),
                preset = NamesOf<PamProxyPreset>(),
                host = OptionalText,
                port = Integer,
                hostKeySha256 = NonEmptyText,
                vaultUser = NonEmptyText,
                user = NonEmptyText,
                domain = NonEmptyText,
                service = NonEmptyText,
                identityKey = NonEmptyText,
                usernameTemplate = OptionalText,
                fileTransfer = NamesOf<FileTransferMode>(),
                connectTimeoutSeconds = Integer
            }, "kind"),
            ["inputSchema"] = Object(new { allowUnknownKeys = Boolean, fields = ArrayOf(Reference("inputField")) }),
            ["targetSchema"] = Object(new { group = OptionalText, allowUnknownKeys = Boolean, fields = ArrayOf(Reference("inputField")) }),
            ["inputField"] = Object(new
            {
                name = NonEmptyText,
                type = NamesOf<InputFieldType>(),
                required = Boolean,
                nonEmpty = Boolean,
                format = NamesOf<InputFormat>("ip"),
                pattern = Text,
                sensitive = Boolean
            }, "name", "type")
        };
    }

    private static Dictionary<string, object> Object(object properties, params string[] required)
    {
        var schema = new Dictionary<string, object>
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["additionalProperties"] = false
        };
        if (required.Length > 0)
            schema["required"] = required;
        return schema;
    }

    private static object ArrayOf(object items) => new { type = "array", items };

    private static Dictionary<string, string> Reference(string name) => new() { ["$ref"] = $"#/$defs/{name}" };

    // The configuration loader compares enum names without regard to case. JSON Schema patterns are case-sensitive.
    private static object NamesOf<T>(params string[] aliases) where T : struct, Enum
    {
        var names = Enum.GetNames<T>().Concat(aliases).Select(name => name.ToLowerInvariant()).ToArray();
        var alternatives = names.Select(name => string.Concat(name.Select(character =>
            char.IsAsciiLetter(character) ? $"[{character}{char.ToUpperInvariant(character)}]" : character.ToString())));
        return new { type = "string", pattern = $"^(?:{string.Join('|', alternatives)})$", examples = names };
    }
}
