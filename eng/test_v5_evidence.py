"""Offline fixture tests for the v5 evidence checks. No remote observations."""
import json
from pathlib import Path
import shutil
import sys
from tempfile import TemporaryDirectory
import unittest
from zipfile import ZipFile

from rehearse_v5 import compare_api, output
from verify_v5 import (DLL, PACKAGE, PREVIOUS, REPO, SDK, SOURCE, VERSION,
                       github, nuget, read, versions)


class EvidenceTests(unittest.TestCase):
    def setUp(self):
        self.plan = read(out / "evidence.json")
        self.assertEqual(self.plan["kind"], "LOCAL_REHEARSAL_ONLY")
        self.assertIs(self.plan["releaseAllowed"], False)
        self.assertEqual(self.plan["githubPrerelease"], "NOT_RUN")
        self.assertEqual(self.plan["anonymousNugetRestore"], "NOT_RUN")

    def test_pair(self):
        versions(PREVIOUS, VERSION)
        for previous, version in (("4.0.0", VERSION), ("4.0.1-preview.1", VERSION),
                                  (PREVIOUS, "5.0.0"), (PREVIOUS, "5.0.0-Beta.1"),
                                  (PREVIOUS, "5.0.0-beta.10"), (PREVIOUS, VERSION + "+build"),
                                  (PREVIOUS, VERSION + "\n"), (PREVIOUS, PREVIOUS)):
            with self.subTest(previous=previous, version=version), self.assertRaises(ValueError):
                versions(previous, version)

    def test_api(self):
        old = "TypeA\n  Foo()\nTypeB\n"
        self.assertEqual(compare_api(old, old + "  Bar()\n")["added"], 1)
        for changed in ("TypeA\nTypeB\n  Foo()\n", "TypeA\n  Foo(int)\nTypeB\n"):
            with self.assertRaises(ValueError):
                compare_api(old, changed)

    def test_github(self):
        tag = "v" + VERSION
        release = {"html_url": REPO + "/releases/tag/" + tag, "tag_name": tag,
                   "draft": False, "prerelease": True, "assets": [
                       {"name": name, "browser_download_url": REPO + "/releases/download/" + tag + "/" + name}
                       for name in self.plan["assets"]]}
        commit = self.plan["commit"]
        folder = out / "dist"
        github(self.plan, release, commit, folder)
        for change in ({"draft": True}, {"prerelease": False}, {"assets": release["assets"][:-1]},
                       {"tag_name": "v5.0.0"}, {"html_url": "wrong"}):
            with self.assertRaises(ValueError):
                github(self.plan, release | change, commit, folder)
        with self.assertRaises(ValueError):
            github(self.plan, release, "0" * 64, folder)
        with TemporaryDirectory() as d:
            bad = Path(d) / "dist"
            shutil.copytree(folder, bad)
            (bad / PACKAGE).write_bytes(b"test mismatch")
            with self.assertRaises(ValueError):
                github(self.plan, release, commit, bad)

    def test_nuget(self):
        consumer = out / ("consumer-" + VERSION)
        files = output(consumer)
        assets = read(consumer / "obj/project.assets.json")
        with self.assertRaises(ValueError):
            nuget(self.plan, assets, out / "cache", files)
        # Only a synthetic in-memory source and throwaway package tree. Never alter restore evidence.
        assets["project"]["restore"]["sources"] = {SOURCE: {}}
        with self.assertRaises(ValueError):
            nuget(self.plan, assets, out / "cache", files)
        with TemporaryDirectory() as d:
            cache = Path(d)
            folder = cache / SDK.lower() / VERSION
            folder.mkdir(parents=True)
            (folder / ".nupkg.metadata").write_text(json.dumps({"source": SOURCE}))
            restored = folder / PACKAGE.lower()
            with ZipFile(out / "dist" / PACKAGE) as src, ZipFile(restored, "w") as dst:
                for name in src.namelist():
                    dst.writestr(name, src.read(name))
            nuget(self.plan, assets, cache, files)
            with self.assertRaises(ValueError):
                nuget(self.plan, assets, cache, output(out / ("consumer-" + PREVIOUS)))
            with self.assertRaises(ValueError):
                nuget(self.plan, assets | {"libraries": {SDK + "/5.0.0": {}}}, cache, files)
            with ZipFile(restored, "a") as dst:
                dst.writestr("extra.txt", "unexpected")
            with self.assertRaises(ValueError):
                nuget(self.plan, assets, cache, files)


if __name__ == "__main__":
    out = Path(sys.argv.pop(1)).resolve()
    unittest.main(verbosity=2)
