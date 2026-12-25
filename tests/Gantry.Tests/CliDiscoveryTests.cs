using System.Text.Json;
using Gantry.Cli;
using Gantry.Core.Dsl;
using Gantry.Host;
using Gantry.Modules.Apt;
using Gantry.Modules.Dnf;
using Gantry.Modules.Docker;
using Gantry.Modules.Linux;
using Gantry.Modules.Packages;
using Gantry.Modules.Windows;
using Gantry.Secrets.AzureKeyVault;
using Gantry.Secrets.CyberArk;
using Gantry.Secrets.Infisical;
using Gantry.Secrets.OpenBao;
using Gantry.Secrets.Passbolt;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Spectre.Console;
using Xunit;

namespace Gantry.Tests;

public sealed class CliDiscoveryTests
{
    [Fact]
    public async Task DiscoveryWorksWithoutASdkOrRunningTheDeclaredHost()
    {
        var directory = Directory.CreateTempSubdirectory("gantry-discovery-");
        try
        {
            File.WriteAllText(Path.Combine(directory.FullName, "gantry.solution.yaml"), "name: example\nhost: gantry.cs\n");
            File.WriteAllText(Path.Combine(directory.FullName, "gantry.cs"), "#error Discovery must never build this host");
            var emptyPath = directory.CreateSubdirectory("empty-path");
            string[][] requests = [["modules"], ["docs", "dnf.EnsureDnfPackage"], ["docs", "packages.EnsurePackage"],
                ["capabilities"], ["schema"], ["completion", "bash"]];
            foreach (var request in requests)
            {
                var result = await CliLauncherTests.RunFromAsync(directory.FullName, [.. request, "--json"],
                    isolatedPath: emptyPath.FullName);
                Assert.True(result.ExitCode == 0, $"{result.Error}\n{result.Output}");
                Assert.Empty(result.Error);
                using var response = JsonDocument.Parse(result.Output);
                AssertEnvelope(response.RootElement, request[0], success: true);
            }
            Assert.False(Directory.Exists(Path.Combine(directory.FullName, "obj")));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ModuleAndCapabilityMetadataDescribeAvailablePackagesAndTargets()
    {
        var modules = await RunJson("modules");
        var catalog = modules.GetProperty("modules").EnumerateArray().ToArray();
        Assert.Equal(["apt", "azureKeyVault", "core", "cyberark", "dnf", "docker", "infisical", "linux", "openbao", "packages", "passbolt", "windows"],
            catalog.Select(module => module.GetProperty("id").GetString()).Order(StringComparer.Ordinal));
        var dnf = Assert.Single(catalog, module => module.GetProperty("id").GetString() == "dnf");
        Assert.Equal("Gantry.Modules.Dnf", dnf.GetProperty("package").GetString());
        Assert.Equal(["linux"], Strings(dnf.GetProperty("platforms")));
        Assert.Contains("EnsureDnfPackages", Strings(dnf.GetProperty("operations")));
        Assert.Contains("ReadDnfRebootRequired", Strings(dnf.GetProperty("operations")));
        var packages = Assert.Single(catalog, module => module.GetProperty("id").GetString() == "packages");
        Assert.Equal("Gantry.Modules.Packages", packages.GetProperty("package").GetString());
        Assert.Equal("Gantry.Modules.Packages", packages.GetProperty("namespace").GetString());
        Assert.Equal(["linux", "windows"], Strings(packages.GetProperty("platforms")));
        Assert.Equal(["packages.EnsurePackage", "packages.EnsurePackages"], Strings(packages.GetProperty("operations")));
        var linux = Assert.Single(catalog, module => module.GetProperty("id").GetString() == "linux");
        Assert.Contains("EnsureLinuxGroupMember", Strings(linux.GetProperty("operations")));
        var windows = Assert.Single(catalog, module => module.GetProperty("id").GetString() == "windows");
        var windowsOperations = Strings(windows.GetProperty("operations"));
        Assert.Contains("EnsureWinGetPackage", windowsOperations);
        Assert.Contains("EnsureWinGetPackages", windowsOperations);
        Assert.Contains("ReadWindowsRebootRequired", windowsOperations);
        Assert.Contains("EnsureRegistryValue", windowsOperations);
        Assert.Contains("EnsureScheduledTask", windowsOperations);
        Assert.Contains("EnsureWindowsLocalUser", windowsOperations);
        Assert.Contains("EnsureWindowsLocalGroupMember", windowsOperations);
        Assert.Contains("EnsureWindowsUserRight", windowsOperations);
        Assert.Contains("EnsureWindowsFirewallRule", windowsOperations);
        Assert.Contains("EnsureWindowsCertificate", windowsOperations);
        var rebootDocs = await RunJson("docs", "windows.ReadWindowsRebootRequired");
        Assert.Equal("WindowsRebootExtensions", rebootDocs.GetProperty("declaringType").GetString());
        Assert.Equal(["windows"], Strings(rebootDocs.GetProperty("platforms")));
        var core = Assert.Single(catalog, module => module.GetProperty("id").GetString() == "core");
        var coreOperations = Strings(core.GetProperty("operations"));
        Assert.Contains("EnsureFileAccess", coreOperations);
        Assert.Contains("DeleteFile", coreOperations);
        Assert.Contains("ElevatedSession", coreOperations);
        Assert.Contains("RunAsSession", coreOperations);
        Assert.Contains("WhenOs", coreOperations);
        Assert.Contains("ReconcileByTarget", coreOperations);

        var (exitCode, output, terminal) = await Run("modules");
        Assert.Equal(0, exitCode);
        Assert.Empty(output);
        Assert.Contains("gantry add package Gantry.Modules.Dnf", terminal);
        Assert.Contains("gantry add package Gantry.Modules.Packages", terminal);
        Assert.DoesNotContain("gantry add package Gantry.Core", terminal);

        var capabilities = await RunJson("capabilities");
        Assert.Equal(["linux", "windows"], Strings(capabilities.GetProperty("platforms")));
        Assert.Equal(["check", "plan", "apply"], Strings(capabilities.GetProperty("phases")));
        Assert.Equal(["env", "file", "azureKeyVault", "cyberark", "infisical", "openbao", "passbolt"], Strings(capabilities.GetProperty("secretProviders")));
        var transports = capabilities.GetProperty("transports").EnumerateArray().ToArray();
        Assert.Equal("ssh", Assert.Single(transports, transport => transport.GetProperty("default").GetBoolean())
            .GetProperty("name").GetString());
        Assert.Equal(["windows"], Strings(Assert.Single(transports, transport => transport.GetProperty("name").GetString() == "winrm")
            .GetProperty("platforms")));
    }

    [Theory]
    [InlineData("azureKeyVault", "AzureKeyVault")]
    [InlineData("infisical", "Infisical")]
    [InlineData("openbao", "OpenBao")]
    [InlineData("passbolt", "Passbolt")]
    public async Task DiscoveryDescribesOptionalControllerSecretProviders(string kind, string provider)
    {
        var package = $"Gantry.Secrets.{provider}";
        var operation = $"Add{provider}SecretProvider";
        var extensions = $"{provider}HostExtensions";
        var modules = await RunJson("modules");
        var module = Assert.Single(modules.GetProperty("modules").EnumerateArray(),
            item => item.GetProperty("id").GetString() == kind);
        Assert.Equal(package, module.GetProperty("package").GetString());
        Assert.Equal(package, module.GetProperty("namespace").GetString());
        Assert.Equal(["controller"], Strings(module.GetProperty("platforms")));
        Assert.Equal([operation], Strings(module.GetProperty("operations")));

        var (exitCode, output, terminal) = await Run("modules");
        Assert.Equal(0, exitCode);
        Assert.Empty(output);
        Assert.Contains($"gantry add package {package}", terminal);

        var docs = await RunJson("docs", $"{kind}.{operation}");
        Assert.Equal(kind, docs.GetProperty("module").GetString());
        Assert.Equal(extensions, docs.GetProperty("declaringType").GetString());
        Assert.Equal(["controller"], Strings(docs.GetProperty("platforms")));
        Assert.Equal([$"builder.{operation}();"], Strings(docs.GetProperty("examples")));
        Assert.Contains("--skip-secrets", docs.GetProperty("plan").GetString());
    }

    [Fact]
    public async Task DocsFindsQualifiedNamesAndDisplaysSignaturesAndBehavior()
    {
        var docs = await RunJson("docs", "Gantry.Modules.Apt.aptpackageextensions.ensureaptpackages");
        Assert.Equal("apt", docs.GetProperty("module").GetString());
        Assert.Equal("EnsureAptPackages", docs.GetProperty("name").GetString());
        Assert.Equal(2, docs.GetProperty("signatures").GetArrayLength());
        Assert.Contains("IReadOnlyDictionary<string, string> versions", docs.GetProperty("signatures")[1].GetString());
        Assert.Contains("scope.EnsureAptPackages", docs.GetProperty("examples")[0].GetString());
        Assert.Contains("Converges", docs.GetProperty("idempotency").GetString());
        Assert.Contains("cache", docs.GetProperty("plan").GetString());

        var (exitCode, output, terminal) = await Run("docs", "EnsureDnfPackage");
        Assert.Equal(0, exitCode);
        Assert.Empty(output);
        Assert.Contains("Gantry.Modules.Dnf", terminal);
        var signature = (await RunJson("docs", "EnsureDnfPackage")).GetProperty("signatures")[0].GetString();
        Assert.Contains($"  {signature}{Environment.NewLine}", terminal);
        Assert.Contains($"Plan{Environment.NewLine}", terminal);
    }

    [Theory]
    [InlineData("EnsurePackage", "windows", "EnsurePackage", "WindowsInstallerExtensions", 1)]
    [InlineData("windows.EnsurePackage", "windows", "EnsurePackage", "WindowsInstallerExtensions", 1)]
    [InlineData("windows.EnsureWinGetPackage", "windows", "EnsureWinGetPackage", "WinGetPackageExtensions", 1)]
    [InlineData("EnsureWinGetPackages", "windows", "EnsureWinGetPackages", "WinGetPackageExtensions", 1)]
    [InlineData("packages.EnsurePackage", "packages", "EnsurePackage", "PackageExtensions", 3)]
    [InlineData("Gantry.Modules.Packages.PackageExtensions.EnsurePackage", "packages", "EnsurePackage", "PackageExtensions", 3)]
    [InlineData("packages.EnsurePackages", "packages", "EnsurePackages", "PackageExtensions", 2)]
    [InlineData("linux.EnsureLinuxGroupMember", "linux", "EnsureLinuxGroupMember", "LinuxGroupMembershipExtensions", 1)]
    [InlineData("dnf.ReadDnfRebootRequired", "dnf", "ReadDnfRebootRequired", "DnfRebootExtensions", 1)]
    public async Task DocsFindsPackageAndLinuxOperations(string lookup, string module, string operation,
        string declaringType, int signatureCount)
    {
        var docs = await RunJson("docs", lookup);
        Assert.Equal(module, docs.GetProperty("module").GetString());
        Assert.Equal(operation, docs.GetProperty("name").GetString());
        Assert.Equal(declaringType, docs.GetProperty("declaringType").GetString());
        Assert.Equal(signatureCount, docs.GetProperty("signatures").GetArrayLength());
        string[] platforms = module switch
        {
            "packages" => ["linux", "windows"],
            "windows" => ["windows"],
            _ => ["linux"]
        };
        Assert.Equal(platforms, Strings(docs.GetProperty("platforms")));
    }

    [Theory]
    [InlineData("ElevatedSession", "linux,windows", "non-interactive sudo", "verifies root or Administrator elevation")]
    [InlineData("RunAsSession", "linux", "non-interactive sudo as that account", "verifies the requested account")]
    [InlineData("WhenOs", "linux,windows", "operating system configured in inventory", "only the branch for each target")]
    [InlineData("ReconcileByTarget", "linux,windows", "static probe and no dependencies", "Offline validation resolves the variant")]
    public async Task CoreDocsDescribeDependenciesAndPlanBehavior(
        string operation, string platforms, string requirement, string plan)
    {
        var docs = await RunJson("docs", $"core.{operation}");
        Assert.Equal("core", docs.GetProperty("module").GetString());
        Assert.Equal(operation, docs.GetProperty("name").GetString());
        Assert.Equal("StepBuilder", docs.GetProperty("declaringType").GetString());
        Assert.Equal(platforms.Split(','), Strings(docs.GetProperty("platforms")));
        Assert.Contains(requirement, docs.GetProperty("summary").GetString());
        Assert.Contains(plan, docs.GetProperty("plan").GetString());
    }

    [Theory]
    [InlineData("docs", "UnknownOperation", "OPERATION_UNKNOWN")]
    [InlineData("schema", "UnknownSchema", "SCHEMA_UNKNOWN")]
    [InlineData("completion", "UnknownShell", "SHELL_UNKNOWN")]
    [InlineData("docs", "--invalid-option", "CLI_ARGUMENTS_INVALID")]
    public async Task InvalidDiscoveryRequestsProduceVersionedErrors(string command, string argument, string code)
    {
        var (exitCode, output, terminal) = await Run(command, argument, "--json");
        Assert.Equal(1, exitCode);
        Assert.Empty(terminal);
        using var response = JsonDocument.Parse(output);
        AssertEnvelope(response.RootElement, command, success: false);
        Assert.Equal(code, response.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task SchemasDescribeDistinctConfigurationFileShapes()
    {
        var (exitCode, output, terminal) = await Run("schema");
        Assert.Equal(0, exitCode);
        Assert.Empty(terminal);
        using var response = JsonDocument.Parse(output);
        var solution = response.RootElement;
        Assert.Equal("https://json-schema.org/draft/2020-12/schema", solution.GetProperty("$schema").GetString());
        Assert.Equal(["name"], Strings(solution.GetProperty("required")));
        Assert.True(solution.GetProperty("properties").TryGetProperty("projects", out _));
        Assert.False(solution.GetProperty("properties").TryGetProperty("pipelineProjects", out _));

        var environment = (await RunJson("schema", "environment")).GetProperty("schema");
        Assert.True(environment.GetProperty("properties").TryGetProperty("defaultElevate", out _));
        Assert.Equal(["id", "address", "os"],
            Strings(environment.GetProperty("$defs").GetProperty("environmentTarget").GetProperty("required")));
        var project = (await RunJson("schema", "project")).GetProperty("schema");
        Assert.True(project.GetProperty("properties").TryGetProperty("targetSchemas", out _));
        var overlay = (await RunJson("schema", "project-environment")).GetProperty("schema");
        Assert.False(overlay.GetProperty("properties").TryGetProperty("targetSchemas", out _));
        Assert.Equal(["id"], Strings(overlay.GetProperty("$defs").GetProperty("targetOverlay").GetProperty("required")));
    }

    [Theory]
    [InlineData("environment", "environmentTarget")]
    [InlineData("project", "targetOverlay")]
    [InlineData("project-environment", "targetOverlay")]
    public async Task DiscoverySchemasDescribeOptionalRequiredProtocols(string name, string targetDefinition)
    {
        var schema = (await RunJson("schema", name)).GetProperty("schema");
        var target = schema.GetProperty("$defs").GetProperty(targetDefinition);
        var protocols = target.GetProperty("properties").GetProperty("requiredProtocols");
        Assert.DoesNotContain("requiredProtocols", Strings(target.GetProperty("required")));
        Assert.Equal("array", protocols.GetProperty("type").GetString());
        Assert.True(protocols.GetProperty("uniqueItems").GetBoolean());
        Assert.False(protocols.TryGetProperty("minItems", out _));
        var items = protocols.GetProperty("items");
        Assert.Equal("string", items.GetProperty("type").GetString());
        var pattern = items.GetProperty("pattern").GetString()!;
        Assert.Matches(pattern, "Corp.Shell_V2");
        Assert.DoesNotMatch(pattern, "ssh/tcp");
    }

    [Theory]
    [InlineData("bash", "bash", "complete -o filenames")]
    [InlineData("zsh", "zsh", "compdef _gantry_complete")]
    [InlineData("fish", "fish", "complete -c gantry")]
    [InlineData("powershell", "powershell", "Register-ArgumentCompleter")]
    [InlineData("pwsh", "powershell", "Register-ArgumentCompleter")]
    public async Task CompletionIncludesCommandsFlagsAndDiscoveryValues(string shell, string canonicalName, string directive)
    {
        var metadata = await RunJson("completion", shell);
        Assert.Equal(canonicalName, metadata.GetProperty("shell").GetString());
        var script = metadata.GetProperty("script").GetString();
        Assert.NotNull(script);
        Assert.Contains(directive, script);
        Assert.Contains(shell == "fish" ? "-l skip-secrets" : "--skip-secrets", script);
        Assert.Contains("EnsureDnfPackages", script);
        Assert.Contains("EnsureWinGetPackages", script);
        Assert.Matches(@"\bpackages\.EnsurePackage\b", script);
        Assert.Contains("packages.EnsurePackages", script);
        Assert.Contains("ReadDnfRebootRequired", script);
        Assert.Contains("EnsureLinuxGroupMember", script);
        Assert.Contains("WhenOs", script);
        Assert.Contains("ReconcileByTarget", script);
        Assert.Contains("DeleteFile", script);
        Assert.Contains("ElevatedSession", script);
        Assert.Contains("RunAsSession", script);
        Assert.Contains("AddInfisicalSecretProvider", script);
        Assert.Contains("AddOpenBaoSecretProvider", script);
        Assert.Contains("AddPassboltSecretProvider", script);
        Assert.Contains("project-environment", script);
        foreach (var (command, value) in new[]
        {
            ("add", "module package project skills template"),
            ("add template", "backups docker monitoring nginx")
        })
        {
            var candidates = canonicalName switch
            {
                "fish" => $"__gantry_completion_context '{command}' positional\" -a '{value}'",
                "powershell" => $@"'{command}' = @\('[^'\n]*', '{value}'\)",
                _ => $@"'{command}'\) candidates='[^'\n]*'; positional='{value}' ;;"
            };
            if (shell == "fish")
                Assert.Contains(candidates, script);
            else
                Assert.Matches(candidates, script);
        }
        Assert.Contains(shell == "fish" ? "-a 'add'" : "add apply capabilities", script);
        Assert.DoesNotContain("'new'", script);
        Assert.DoesNotContain("new project", script);
        Assert.DoesNotContain("new module", script);
        AssertFlag("init", "skills");
        AssertFlag("init", "template");
        AssertFlag("add", "skills", present: false);
        AssertFlag("add", "template", present: false);
        AssertFlag("add", "version", present: false);
        AssertFlag("add module", "folder");
        AssertFlag("add package", "version");
        AssertFlag("add project", "force");
        AssertFlag("add skills", "solution");
        AssertFlag("add template", "solution");
        AssertFlag("doctor", "offline");
        AssertFlag("show", "details");
        AssertFlag("check", "details", present: false);
        AssertFlag("inventory", "offline", present: false);
        AssertFlag("ping", "offline", present: false);
        AssertFlag("ping", "target");
        Assert.DoesNotContain("default-ssh", script);
        foreach (var command in new[] { "plan", "apply" })
            AssertFlag(command, "history");
        Assert.DoesNotContain("history-", script);

        var (exitCode, output, terminal) = await Run("completion", shell);
        Assert.Equal(0, exitCode);
        Assert.Empty(terminal);
        Assert.Equal(script, output);

        void AssertFlag(string command, string flag, bool present = true)
        {
            var pattern = canonicalName switch
            {
                "fish" => $"__gantry_completion_context '{command}'\" -l {flag}(?: |\n)",
                "powershell" => $@"'{command}' = @\('[^'\n]* --{flag}(?: |')",
                _ => $@"'{command}'\) candidates='[^'\n]* --{flag}(?: |')"
            };
            if (present)
                Assert.Matches(pattern, script);
            else
                Assert.DoesNotMatch(pattern, script);
        }
    }

    [Fact]
    public void CatalogCoversEveryPublicBuilderOperationAndModuleExtension()
    {
        foreach (var module in DiscoveryCatalog.Modules)
        {
            var assembly = System.Reflection.Assembly.Load(module.Package);
            var expected = assembly.GetExportedTypes()
                .SelectMany(type => type.GetMethods(System.Reflection.BindingFlags.DeclaredOnly |
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static |
                    System.Reflection.BindingFlags.Instance))
                .Where(method => !method.IsSpecialName &&
                    (method.IsDefined(typeof(System.Runtime.CompilerServices.ExtensionAttribute), false) ||
                     method.DeclaringType == typeof(HostFactsBuilder) ||
                     typeof(StepBuilder).IsAssignableFrom(method.DeclaringType) && method.Name != nameof(PipelineBuilder.Build)))
                .Select(method => $"{method.DeclaringType!.Name}.{method.Name}")
                .Distinct().Order(StringComparer.Ordinal);
            var listed = module.Operations.Select(operation =>
                $"{operation.DeclaringType}.{operation.Name.Split('.').Last()}").Order(StringComparer.Ordinal);
            Assert.Equal(expected, listed);
        }
    }

    [Fact]
    public void CatalogSignaturesMatchThePublishedApiAndExamplesCompile()
    {
        Type[] apiTypes = [typeof(StepBuilder), typeof(GantryHostBuilder), typeof(AptPackageExtensions),
            typeof(DnfPackageExtensions), typeof(PackageExtensions), typeof(ComposeStackExtensions), typeof(LinuxAccountExtensions),
            typeof(WindowsInstallerExtensions), typeof(AzureKeyVaultHostExtensions), typeof(CyberArkHostExtensions), typeof(InfisicalHostExtensions),
            typeof(OpenBaoHostExtensions), typeof(PassboltHostExtensions)];
        var platformAssemblies = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        var references = platformAssemblies.Concat(apiTypes.Select(type => type.Assembly.Location))
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create("DiscoveryExamples",
            DiscoveryCatalog.Modules.Select(module => CSharpSyntaxTree.ParseText(ExampleSource(module))), references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary).WithNullableContextOptions(NullableContextOptions.Enable));
        Assert.Empty(compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error));

        var format = new SymbolDisplayFormat(
                typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypes,
                genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
                miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes)
            .WithMemberOptions(SymbolDisplayMemberOptions.IncludeType | SymbolDisplayMemberOptions.IncludeParameters |
                SymbolDisplayMemberOptions.IncludeContainingType)
            .WithParameterOptions(SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeName |
                SymbolDisplayParameterOptions.IncludeDefaultValue | SymbolDisplayParameterOptions.IncludeExtensionThis)
            .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);
        foreach (var module in DiscoveryCatalog.Modules)
        {
            foreach (var operation in module.Operations)
            {
                var type = compilation.GetTypeByMetadataName($"{module.Namespace}.{operation.DeclaringType}");
                Assert.NotNull(type);
                var name = operation.Name[(operation.Name.LastIndexOf('.') + 1)..];
                var signatures = type.GetMembers(name).OfType<IMethodSymbol>().Select(method => method.ToDisplayString(format)
                    .Replace($" {type.Name}.{name}", $" {name}", StringComparison.Ordinal));
                Assert.Equal(string.Join('\n', signatures.Order(StringComparer.Ordinal)),
                    string.Join('\n', operation.Signatures.Order(StringComparer.Ordinal)));
            }
        }
    }

    private static string ExampleSource(DiscoveryModule module)
    {
        var methods = module.Operations.Select((operation, index) => $$"""
            public static void Example{{index}}(ScopeBuilder scope, SessionBuilder session, PipelineBuilder pipeline,
                GantryHostBuilder builder, string sha256, string publicKey, string productCode)
            {
                {{string.Join('\n', operation.Examples)}}
            }
            """);
        var import = module.Id == "core" ? "" : $"using {module.Namespace};";
        return $$"""
            using System;
            using System.Collections.Generic;
            using System.IO;
            using Gantry.Core.Dsl;
            using Gantry.Core.Ir;
            using Gantry.Core.Model;
            using Gantry.Core.Platform;
            using Gantry.Host;
            {{import}}
            public static class Examples_{{module.Id}}
            {
                {{string.Join('\n', methods)}}
            }
            """;
    }

    private static string[] Strings(JsonElement array) => array.EnumerateArray().Select(value => value.GetString()!).ToArray();

    private static async Task<JsonElement> RunJson(params string[] args)
    {
        var (exitCode, output, terminal) = await Run([.. args, "--json"]);
        Assert.Equal(0, exitCode);
        Assert.Empty(terminal);
        using var response = JsonDocument.Parse(output);
        AssertEnvelope(response.RootElement, args[0], success: true);
        return response.RootElement.GetProperty("result").Clone();
    }

    private static async Task<(int ExitCode, string Output, string Terminal)> Run(params string[] args)
    {
        using var output = new StringWriter();
        using var terminal = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(terminal)
        });
        var exitCode = await ProjectLauncher.RunAsync(args, console: console, jsonOutput: output);
        return (exitCode, output.ToString(), terminal.ToString());
    }

    private static void AssertEnvelope(JsonElement response, string command, bool success)
    {
        Assert.Equal(1, response.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(command, response.GetProperty("command").GetString());
        Assert.Equal(success, response.GetProperty("success").GetBoolean());
    }
}
