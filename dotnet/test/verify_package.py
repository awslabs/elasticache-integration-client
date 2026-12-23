# Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
# SPDX-License-Identifier: Apache-2.0

"""Build, inspect and consume the NuGet package using the SDK pinned in global.json."""

import argparse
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


def smoke(version, directory, local_feed=None):
    # Use an isolated consumer and an empty packages directory to prevent cache hits.
    shutil.copytree(
        DOTNET_DIR / "test" / "PackageSmoke", directory,
        ignore=shutil.ignore_patterns("bin", "obj"),
    )
    shutil.copyfile(DOTNET_DIR / "global.json", directory / "global.json")
    config = ET.parse(DOTNET_DIR / "nuget.config")
    if local_feed is not None:
        sources = config.find("packageSources")
        ET.SubElement(sources, "add", key="local", value=str(local_feed))
        mapping = ET.SubElement(config.getroot(), "packageSourceMapping")
        ET.SubElement(ET.SubElement(mapping, "packageSource", key="local"), "package", pattern=PACKAGE_ID)
        ET.SubElement(ET.SubElement(mapping, "packageSource", key="nuget.org"), "package", pattern="*")
    config_file = directory / "NuGet.Config"
    config.write(config_file, encoding="utf-8", xml_declaration=True)

    dotnet("add", "package", PACKAGE_ID, "--version", f"[{version}]", "--no-restore", cwd=directory)
    dotnet("restore", "--configfile", config_file, "--packages", directory / "packages", cwd=directory)
    dotnet("run", "-c", "Release", "--no-restore", cwd=directory)


def validate(directory, release_version=None, output_dir=None):
    first_package, first_pdb = pack(directory / "first")
    first_payload, version = inspect_package(first_package)
    if release_version is not None and version != release_version:
        raise SystemExit(f"Requested version {release_version} does not match package version {version}.")
    second_package, second_pdb = pack(directory / "second")
    second_payload, _ = inspect_package(second_package)
    # ZIP timestamps and NuGet-generated container metadata can vary between packs.
    for path in sorted(first_payload):
        if first_payload[path] != second_payload[path]:
            raise SystemExit(f"Package payload differs between builds: {path}")
    if first_pdb.read_bytes() != second_pdb.read_bytes():
        raise SystemExit("Portable PDB differs between builds.")
    smoke(version, directory / "consumer", local_feed=first_package.parent)
    if output_dir is not None:
        output_dir.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(first_package, output_dir / first_package.name)
    print(f"Validated reproducible payload and clean install of {first_package.name}.")


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--release", metavar="VERSION", help="validate and export a release candidate")
    mode.add_argument("--published", metavar="VERSION", help="smoke test an exact version from NuGet.org")
    parser.add_argument("--output-dir", type=Path, help="directory for the validated release package")
    args = parser.parse_args(argv)
    if (args.release is None) != (args.output_dir is None):
        parser.error("--release and --output-dir must be provided together")
    if args.release is not None:
        changelog_lines = (DOTNET_DIR / "CHANGELOG.md").read_text(encoding="utf-8").splitlines()
        if f"## {args.release}" not in changelog_lines:
            raise SystemExit(f"No .NET changelog entry for version {args.release}.")

    with tempfile.TemporaryDirectory(prefix="dotnet-package-") as temp:
        directory = Path(temp).resolve()
        if args.published is not None:
            smoke(args.published, directory / "consumer")
        else:
            validate(directory, args.release, args.output_dir)


if __name__ == "__main__":
    main()
