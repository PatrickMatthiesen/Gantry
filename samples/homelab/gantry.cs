#!/usr/bin/env dotnet
#:property PublishAot=false
#:project ../../src/Gantry.Host/Gantry.Host.csproj

// Use the built-in homelab registry.
return await Gantry.Cli.Program.Main(args);
