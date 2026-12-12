#!/usr/bin/env dotnet
#:property TargetFramework=net11.0
#:property PublishAot=false
#:project ../../../src/Gantry.Host/Gantry.Host.csproj
#:include NginxPipeline.cs
using Gantry.Host;
using Gantry.Samples.AnsibleMigration;

return await GantryHost.CreateBuilder(args)
    .AddPipeline(NginxPipeline.Name, NginxPipeline.Build)
    .RunAsync();
