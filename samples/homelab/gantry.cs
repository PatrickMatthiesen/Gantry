#!/usr/bin/env dotnet
#:property TargetFramework=net11.0
#:property PublishAot=false
#:project ../../src/Gantry.Host/Gantry.Host.csproj
#:project ../../src/modules/Gantry.Secrets.AzureKeyVault/Gantry.Secrets.AzureKeyVault.csproj
#:include Pipelines/*.cs
using Gantry.Samples.Homelab;
using Gantry.Secrets.AzureKeyVault;

return await HomelabPipelines.CreateBuilder(args)
    .AddAzureKeyVaultSecretProvider()
    .RunAsync();
