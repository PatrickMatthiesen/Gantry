# Gantry.Modules.Packages

Portable declarative package management for Gantry using APT, DNF, and WinGet.

Import `Gantry.Modules.Packages` in your pipeline. Set `packageManager` on each target. Declare a `PackageSpec` and pass it to `EnsurePackage` to select the matching implementation at runtime.

[Gantry documentation](https://github.com/PatrickMatthiesen/Gantry/blob/main/docs/packages.md)
