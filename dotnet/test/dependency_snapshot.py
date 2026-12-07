# Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
# SPDX-License-Identifier: Apache-2.0

"""Translate committed NuGet lockfiles to a GitHub dependency snapshot."""

import json
import os
from datetime import datetime, timezone
from pathlib import Path
from urllib.parse import quote


def manifest(lockfile, scope):
    resolved = {}
    for framework in json.loads(lockfile.read_text(encoding="utf-8"))["dependencies"].values():
        # Project entries link workspace projects. Their external dependencies
        # already appear in the consuming project's lockfile.
        packages = {name: entry for name, entry in framework.items() if entry["type"] != "Project"}
        urls = {
            name.lower(): f"pkg:nuget/{quote(name, safe='')}@{quote(entry['resolved'], safe='')}"
            for name, entry in packages.items()
        }
        for name, entry in packages.items():
            url = urls[name.lower()]
            package = resolved.setdefault(
                url, {"package_url": url, "relationship": "indirect", "scope": scope, "dependencies": []}
            )
            if entry["type"] == "Direct":
                package["relationship"] = "direct"
            dependencies = (urls[dependency.lower()] for dependency in entry.get("dependencies", {}))
            package["dependencies"] = sorted(set(package["dependencies"]).union(dependencies))

    if not resolved:
        raise SystemExit(f"No NuGet dependencies in {lockfile}")
    # Use the project path so GitHub can match the resolved graph to its manifest.
    (project,) = lockfile.parent.glob("*.csproj")
    name = project.as_posix()
    return {"name": name, "file": {"source_location": name}, "resolved": resolved}


def main():
    manifests = {}
    for directory, scope in (("src", "runtime"), ("test", "development")):
        lockfiles = sorted(Path("dotnet", directory).glob("*/packages.lock.json"))
        if not lockfiles:
            raise SystemExit(f"No NuGet lockfiles in dotnet/{directory}")
        for lockfile in lockfiles:
            project_manifest = manifest(lockfile, scope)
            manifests[project_manifest["name"]] = project_manifest

    print(json.dumps({
        "version": 0,
        "sha": os.environ["SNAPSHOT_SHA"],
        "ref": os.environ["SNAPSHOT_REF"],
        "job": {"correlator": "ci-dotnet", "id": os.environ["GITHUB_RUN_ID"]},
        "detector": {
            "name": "NuGet lockfiles",
            "version": "1",
            "url": os.environ["GITHUB_SERVER_URL"] + "/" + os.environ["GITHUB_REPOSITORY"],
        },
        "scanned": datetime.now(timezone.utc).isoformat(timespec="seconds"),
        "manifests": manifests,
    }))


if __name__ == "__main__":
    main()
