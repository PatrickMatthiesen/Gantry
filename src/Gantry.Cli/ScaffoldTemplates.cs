namespace Gantry.Cli;

internal static class ScaffoldTemplates
{
    internal const string GitIgnore = "bin/\nobj/\n.gantry/";

    internal static string Host(string version) => $$"""
        #!/usr/bin/env dotnet
        #:property TargetFramework=net11.0
        #:property PublishAot=false
        #:package Gantry.Host@{{version}}
        #:include modules/**/*.cs
        #:include projects/**/*.cs
        using Gantry.Host;

        return await GantryHost.CreateBuilder(args)
            .AddPipeline("example", ExampleProject.Build, project: "example")
            .RunAsync();
        """;

    internal static string Manifest(string name) => $$"""
        name: '{{name.Replace("'", "''")}}'
        host: gantry.cs
        defaultEnvironment: dev
        environments: [environments/dev.yaml, environments/prod.yaml]
        projects: [example]
        targetSchemas:
          - fields:
              - { name: ip, type: string, required: true, format: ipAddress }
              - { name: fqdn, type: string, required: true, format: fqdn }
        """;

    internal const string Dev = """
        defaultUser: gantry
        defaultElevate: false
        inputs: { dnsDomain: dev.local }
        """;

    internal const string Prod = """
        protected: true
        defaultUser: gantry
        defaultElevate: false
        inputs: { dnsDomain: example.com }
        """;

    internal static string Module(string type) => $$"""
        using Gantry.Core.Dsl;
        using Gantry.Core.Ir;

        static class {{type}}Module
        {
            public static void CheckHostname(ScopeBuilder scope) =>
                scope.ReadExec(new ShellCommand("hostname"), name: "Check hostname");
        }
        """;

    internal static string Pipeline(string name, string type, bool useBaseline)
    {
        var step = useBaseline ? "BaselineModule.CheckHostname(scope)" :
            """scope.ReadExec(new ShellCommand("hostname"), name: "Check hostname")""";
        return $$"""
            using Gantry.Core.Dsl;
            using Gantry.Core.Ir;

            static class {{type}}Project
            {
                public static Pipeline Build() =>
                    PipelineBuilder.Build("{{name}}", pipeline =>
                        pipeline.Scope(new GroupSelector("{{name}}"), scope =>
                            {{step}}));
            }
            """;
    }

    internal const string ProjectConfig = """
        # Shared inputs for this project.
        inputs: {}
        """;

    internal static string ProjectEnvironment(string name, string targetSuffix, string sampleAddress) => $$"""
        # Replace the example address with a reachable target before running plan or apply.
        targets:
          - id: {{name}}-{{targetSuffix}}
            address: {{sampleAddress}}
            os: linux
            groups: [{{(name is "true" or "false" or "null" ? $"'{name}'" : name)}}]
            variables:
              ip: {{sampleAddress}}
              fqdn: {{name}}-{{targetSuffix}}.example.com
        """;
}
