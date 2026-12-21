# Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
# SPDX-License-Identifier: Apache-2.0

import tempfile
import unittest
import xml.etree.ElementTree as ET
from pathlib import Path
from unittest.mock import patch

import verify_package


class ReleasePackageTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.directory = Path(temp.name)
        self.output = self.directory / "release"

    def test_release_exports_the_package_used_in_the_smoke_test(self):
        first = self.directory / "first" / "client.nupkg"
        second = self.directory / "second" / first.name
        first.parent.mkdir()
        second.parent.mkdir()
        first.write_bytes(b"smoke-tested archive")
        second.write_bytes(b"reproducibility archive")
        pdb = self.directory / "client.pdb"
        pdb.write_bytes(b"debug information")

        with (
            patch.object(verify_package, "pack", side_effect=[(first, pdb), (second, pdb)]),
            patch.object(verify_package, "inspect_package", return_value=({}, "1.2.3")),
            patch.object(verify_package, "smoke", side_effect=self.assert_package_not_exported) as smoke,
        ):
            verify_package.validate(self.directory, "1.2.3", self.output)

        smoke.assert_called_once_with("1.2.3", self.directory / "consumer", local_feed=first.parent)
        self.assertEqual((self.output / first.name).read_bytes(), first.read_bytes())

    def assert_package_not_exported(self, *args, **kwargs):
        self.assertFalse(self.output.exists())

    def test_release_rejects_a_package_with_the_wrong_version(self):
        with (
            patch.object(verify_package, "pack", return_value=(Path("client.nupkg"), Path("client.pdb"))),
            patch.object(verify_package, "inspect_package", return_value=({}, "1.2.3")),
            self.assertRaisesRegex(SystemExit, "does not match package version"),
        ):
            verify_package.validate(self.directory, "2.3.4", self.output)
        self.assertFalse(self.output.exists())

    def test_release_requires_an_exact_changelog_heading(self):
        with (
            patch.object(verify_package, "DOTNET_DIR", self.directory),
            self.assertRaisesRegex(SystemExit, "No .NET changelog entry for version"),
        ):
            (self.directory / "CHANGELOG.md").write_text("## 1.2.3-preview\n", encoding="utf-8")
            verify_package.main(["--release", "1.2.3", "--output-dir", str(self.output)])
        self.assertFalse(self.output.exists())

    def test_published_smoke_restores_the_exact_version_from_nuget_org(self):
        directory = self.directory / "consumer"
        version = "1.2.3-preview"
        with patch.object(verify_package, "dotnet") as dotnet:
            verify_package.smoke(version, directory)

        config = ET.parse(directory / "NuGet.Config")
        sources = {source.get("value") for source in config.findall("packageSources/add")}
        self.assertEqual(sources, {"https://api.nuget.org/v3/index.json"})
        self.assertIn(f"[{version}]", dotnet.call_args_list[0].args)
        self.assertIn(directory / "packages", dotnet.call_args_list[1].args)
