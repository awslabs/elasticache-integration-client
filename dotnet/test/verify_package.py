# Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
# SPDX-License-Identifier: Apache-2.0

"""Build, inspect and consume the NuGet package using the SDK pinned in global.json."""

import re
import shutil
import subprocess
import tempfile
import xml.etree.ElementTree as ET
from pathlib import Path
from zipfile import ZipFile

DOTNET_DIR = Path(__file__).resolve().parents[1]
PACKAGE_ID = "Amazon.ElastiCache.Integrations"
PROJECT = DOTNET_DIR / "src" / PACKAGE_ID / f"{PACKAGE_ID}.csproj"
ASSEMBLY = f"lib/net8.0/{PACKAGE_ID}.dll"
NUSPEC = f"{PACKAGE_ID}.nuspec"


def dotnet(*args, cwd=DOTNET_DIR):
    subprocess.run(["dotnet", *args], cwd=cwd, check=True)


def pack(build_dir):
    dotnet(
        "pack", PROJECT, "-c", "Release", "-warnaserror",
        "--artifacts-path", build_dir, "-p:ContinuousIntegrationBuild=true",
    )
    (package,) = build_dir.rglob("*.nupkg")
    (pdb,) = (build_dir / "bin").rglob(f"{PACKAGE_ID}.pdb")
    return package, pdb


def inspect_package(package):
    payload_paths = {
        ASSEMBLY, NUSPEC, "LICENSE", "NOTICE", "README.md",
        "lib/net8.0/AWS.DeveloperToolkit.ElastiCache.dll",
        "licenses/developer-toolkit-elasticache/LICENSE",
        "licenses/developer-toolkit-elasticache/NOTICE",
    }
    required = payload_paths | {"[Content_Types].xml", "_rels/.rels"}
    with ZipFile(package) as archive:
        names = archive.namelist()
        core_properties = [
            name for name in names
            if re.fullmatch(r"package/services/metadata/core-properties/[^/]+\.psmdcp", name)
        ]
        if len(core_properties) != 1 or sorted(names) != sorted(required | set(core_properties)):
            raise SystemExit(f"Unexpected package contents in {package.name}: {names}")
        payload = {path: archive.read(path) for path in payload_paths}

    metadata = ET.fromstring(payload[NUSPEC]).find("{*}metadata")
    expected = {"id": PACKAGE_ID, "license": "Apache-2.0", "readme": "README.md"}
    for element, value in expected.items():
        if metadata.findtext(f"{{*}}{element}") != value:
            raise SystemExit(f"Expected {element}={value} in {package.name}")
    if any(dependency.get("id") == "AWS.DeveloperToolkit.ElastiCache"
           for dependency in metadata.findall(".//{*}dependency")):
        raise SystemExit("The bundled toolkit must not be listed as a NuGet dependency.")
    return payload, metadata.findtext("{*}version")


def smoke(package, version, directory):
    # Copy the consumer outside the checkout. Only the local feed can supply the
    # client package, and an empty packages directory prevents cache hits.
    shutil.copytree(
        DOTNET_DIR / "test" / "PackageSmoke", directory,
        ignore=shutil.ignore_patterns("bin", "obj"),
    )
    shutil.copyfile(DOTNET_DIR / "global.json", directory / "global.json")
    config = ET.parse(DOTNET_DIR / "nuget.config")
    sources = config.find("packageSources")
    ET.SubElement(sources, "add", key="local", value=str(package.parent))
    mapping = ET.SubElement(config.getroot(), "packageSourceMapping")
    ET.SubElement(ET.SubElement(mapping, "packageSource", key="local"), "package", pattern=PACKAGE_ID)
    ET.SubElement(ET.SubElement(mapping, "packageSource", key="nuget.org"), "package", pattern="*")
    config_file = directory / "NuGet.Config"
    config.write(config_file, encoding="utf-8", xml_declaration=True)

    dotnet("add", "package", PACKAGE_ID, "--version", f"[{version}]", "--no-restore", cwd=directory)
    dotnet(
        "restore", "-warnaserror", "--configfile", config_file,
        "--packages", directory / "packages", cwd=directory,
    )
    dotnet("build", "-c", "Release", "-warnaserror", "--no-restore", cwd=directory)
    dotnet("run", "-c", "Release", "--no-build", "--no-restore", cwd=directory)


def main():
    with tempfile.TemporaryDirectory(prefix="dotnet-package-") as temp:
        directory = Path(temp).resolve()
        first_package, first_pdb = pack(directory / "first")
        second_package, second_pdb = pack(directory / "second")
        first_payload, version = inspect_package(first_package)
        second_payload, _ = inspect_package(second_package)
        # Compare the package payload and compiler outputs. ZIP timestamps
        # and NuGet-generated container metadata can vary between packs.
        for path in sorted(first_payload):
            if first_payload[path] != second_payload[path]:
                raise SystemExit(f"Package payload differs between builds: {path}")
        if first_pdb.read_bytes() != second_pdb.read_bytes():
            raise SystemExit("Portable PDB differs between builds.")
        smoke(first_package, version, directory / "consumer")
        print(f"Validated reproducible payload and clean install of {first_package.name}.")


if __name__ == "__main__":
    main()
