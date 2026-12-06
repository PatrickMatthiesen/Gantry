import pathlib
import sys
import xml.etree.ElementTree as ET
import zipfile

package, = pathlib.Path(sys.argv[1]).glob("Gantry.Transport.WinRm.*.nupkg")
with zipfile.ZipFile(package) as archive:
    names = archive.namelist()
    assert "LICENSE" in names, names
    assert "licenses/PSWSMan/LICENSE" in names, names
    assert "licenses/PSWSMan/NOTICE.md" in names, names
    assert b"MIT License" in archive.read("licenses/PSWSMan/LICENSE")
    assemblies = [name for name in names if name.endswith(".dll")]
    assert assemblies == ["lib/net11.0/Gantry.Transport.WinRm.dll"], assemblies
    assert not any(
        name.startswith("runtimes/") or name.lower().endswith((".so", ".dylib", ".exe", ".a", ".lib"))
        for name in names
    ), names
    nuspec, = [name for name in names if name.endswith(".nuspec")]
    dependencies = {
        node.attrib["id"]
        for node in ET.fromstring(archive.read(nuspec)).iter()
        if node.tag.rsplit("}", 1)[-1] == "dependency"
    }
    assert dependencies == {"Gantry.Core"}, dependencies
