"""Build an isolated, offline 5.0.0-beta.1 rehearsal from a committed source tree."""
import argparse
from collections import Counter
import io
import json
import os
from pathlib import Path
import shutil
import subprocess
import xml.etree.ElementTree as ET
from zipfile import ZipFile, ZIP_DEFLATED

from verify_v5 import (BASE, BASE_PACKAGE, CHECKSUMS, CLI_ZIP, DLL, PACKAGE, PREVIOUS,
                       SDK, VERSION, digest, inspect_package, read, require, versions)

ROOT = Path(__file__).resolve().parents[1]
TESTS = Path("tests") / (SDK + ".Tests")
APP = SDK + ".PackageTests"
CLI = SDK + ".Cli"
HOST = "microsoft.netcore.app.host.win-x64.10.0.16.nupkg"
HOST_SHA = "d62e00bbc67dcf36519f938fc36cda246da8db8c06ac9df98f31bac9b3206555"


def git(*args):
    return subprocess.check_output(["git", *args], cwd=ROOT)


def snapshot(text):
    keys = Counter()
    for line in text.splitlines():
        if not line.startswith(" "):
            owner = line
        keys[owner, line] += 1
    return keys


def compare_api(old, current):
    a, b = snapshot(old), snapshot(current)
    require(a and not a - b, "Removed or changed API entries")
    return {"previousEntries": a.total(), "added": (b - a).total(), "removed": 0}


def output(project):
    return project / "bin/Release/net10.0"


def hashes(path):
    return {f.name: digest(f) for f in path.iterdir() if f.is_file()}


class Build:
    def __init__(self, out, commit):
        self.root = out
        self.src = out / "source"
        self.feed = out / "feed"
        self.dist = out / "dist"
        for path in (self.src, self.feed, self.dist):
            path.mkdir()
        self.config = out / "NuGet.Config"
        # Supply one explicit local source on each restore. Ignore user feeds and credential plugins.
        self.config.write_text("<configuration><packageSources><clear/></packageSources>"
                               "<fallbackPackageFolders><clear/></fallbackPackageFolders></configuration>")
        self.props = ["-p:EnableSourceControlManagerQueries=false", "-p:DebugType=None",
                      "-p:DebugSymbols=false", "-p:NuGetAudit=false", "-p:ImportDirectoryBuildProps=false",
                      "-p:ImportDirectoryBuildTargets=false", "-p:RepositoryCommit=" + commit]
        self.env = {key: os.environ[key] for key in
                    ("PATH", "DOTNET_ROOT", "SystemRoot", "TEMP", "TMP", "TMPDIR", "COMSPEC")
                    if key in os.environ}
        self.env.update(HOME=str(out), USERPROFILE=str(out), DOTNET_CLI_HOME=str(out),
                        DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_NOLOGO="1",
                        DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE="true", NUGET_CERT_REVOCATION_MODE="offline",
                        NUGET_PACKAGES=str(out / "cache"))

    def dotnet(self, *args):
        result = subprocess.run(["dotnet", *args], cwd=self.src, env=self.env,
                                stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, timeout=300)
        if result.returncode:
            raise RuntimeError(result.stdout[-2000:])
        return result.stdout

    def restore(self, project, *extra):
        self.dotnet("restore", project, "--configfile", self.config, "--source", self.feed,
                    "--no-http-cache", *self.props, *extra)
        assets = read(project / "obj/project.assets.json")
        require(list(assets["project"]["restore"]["sources"]) == [str(self.feed)], "Non-local source")
        return assets

    def compile(self, project):
        self.dotnet("build", project, "-c", "Release", "--no-restore", *self.props)

    def consumer(self, version, expected):
        project = self.root / ("consumer-" + version)
        project.mkdir()
        for name in (APP + ".csproj", "Program.cs"):
            original = git("show", f"{BASE}:tests/{APP}/{name}")
            if name.endswith(".csproj"):
                original = original.replace(b"[4.0.1]", f"[{version}]".encode())
                reference = ET.fromstring(original).find(".//PackageReference")
                require(reference.get("Version") == f"[{version}]", "Unpinned consumer")
            (project / name).write_bytes(original)
        assets = self.restore(project)
        require(list(assets["libraries"]) == [SDK + "/" + version], "Unexpected consumer graph")
        self.compile(project)
        files = output(project)
        require(digest(files / DLL) == expected, "Consumer DLL mismatch")
        self.run_consumer(files)
        return files

    def run_consumer(self, files):
        require("PASS standalone SuirenSDK.RDP PackageReference" in self.dotnet(files / (APP + ".dll")),
                "Consumer check failed")

    def swap(self, old_output, candidate):
        swapped = self.root / "swap"
        shutil.copytree(old_output, swapped)
        before = hashes(old_output)
        shutil.copyfile(candidate, swapped / DLL)
        self.run_consumer(swapped)
        after = hashes(swapped)
        require(after == {**before, DLL: digest(candidate)} and before != after, "Unexpected substitution")
        return {"consumerBefore": before[APP + ".dll"], "consumerAfter": after[APP + ".dll"],
                "sdkBefore": before[DLL], "sdkAfter": after[DLL], "runBefore": "PASS", "runAfter": "PASS"}

    def cli(self, tests, expected):
        project = self.src / "tools" / CLI
        stage = self.root / "stage"
        rid = ["-p:DefaultAppHostRuntimeIdentifier=win-x64", "-p:UseAppHost=true",
               "-p:SelfContained=false", "-p:Version=" + VERSION]
        self.restore(project, *rid)
        self.dotnet("publish", project, "-c", "Release", "--no-restore", "-o", stage, *self.props, *rid)
        files = {CLI + ext for ext in (".exe", ".dll", ".deps.json", ".runtimeconfig.json")} | {DLL}
        require({f.name for f in stage.iterdir()} == files, "Unexpected CLI files")
        for name in ("LICENSE", "docs/diagnostics-v5.md"):
            shutil.copy(self.src / name, stage)
        unpacked = self.root / "unpacked"
        with ZipFile(self.dist / CLI_ZIP, "w", ZIP_DEFLATED) as archive:
            for file in sorted(stage.iterdir()):
                archive.write(file, file.name)
        with ZipFile(self.dist / CLI_ZIP) as archive:
            archive.extractall(unpacked)
        require(hashes(unpacked) == hashes(stage) and digest(unpacked / DLL) == expected, "ZIP mismatch")
        binary = (unpacked / (CLI + ".exe")).read_bytes()
        pe = int.from_bytes(binary[60:64], "little")
        require(binary[pe:pe+6] == b"PE\0\0\x64\x86" and (CLI + ".dll").encode() in binary, "Expected x64 apphost")
        entry = unpacked / (CLI + ".dll")
        require(self.dotnet(entry, "--version").strip() == SDK + " " + VERSION, "Wrong CLI version")
        self.dotnet(entry, "--help")
        self.dotnet(entry, "--self-test")
        verify = self.dotnet(tests, "--verify-cli", entry)
        require(verify.count("PASS packaged CLI") == 3, "CLI loopback checks missing")
        return {"x64Apphost": "PE_CHECK_ONLY", "managedEntry": "PASS", "loopback": 3}


def rehearse(args):
    versions(args.previous, args.candidate)
    require(git("rev-parse", "v4.0.1^{commit}").decode().strip() == BASE, "Unexpected baseline")
    commit = git("rev-parse", "HEAD").decode().strip()
    git("merge-base", "--is-ancestor", BASE, commit)
    git("diff", "--check", BASE, commit)
    git("diff", "--exit-code", BASE, commit, "--", ".github", "eng/*.ps1", "eng/*.json")
    require(digest(args.baseline) == BASE_PACKAGE and digest(args.host) == HOST_SHA, "Unexpected input")
    base_payload = inspect_package(args.baseline, PREVIOUS, BASE)
    out = args.destination.resolve()
    require(not out.is_relative_to(ROOT), "Use a new folder outside the repository")
    out.mkdir()
    require(git("show", f"{BASE}:tests/SuirenSDK.RDP.Tests/PublicApi.cs") ==
            git("show", f"{commit}:tests/SuirenSDK.RDP.Tests/PublicApi.cs"), "API generator changed")
    build = Build(out, commit)
    shutil.copyfile(args.baseline, build.feed / f"{SDK}.{PREVIOUS}.nupkg")
    shutil.copyfile(args.host, build.feed / HOST)
    with ZipFile(io.BytesIO(git("archive", "--format=zip", commit, "src", "tools", "tests",
                                "LICENSE", "docs/diagnostics-v5.md"))) as source:
        source.extractall(build.src)
    sdk = build.src / "src" / SDK
    project = sdk / (SDK + ".csproj")
    value = project.read_text()
    require(value.count(f"<Version>{VERSION}</Version>") == 1, "Unexpected SDK version")
    api = TESTS / "PublicApi.txt"
    tests = build.src / TESTS
    build.restore(tests)
    build.compile(tests)
    runner = output(tests) / (SDK + ".Tests.dll")
    log = build.dotnet(runner)
    passed = sum(line.startswith("PASS ") for line in log.splitlines())
    require(passed >= 628, "Incomplete test run")
    actual = build.dotnet(runner, "--print-api")
    require(actual == (build.src / api).read_text(), "Unreviewed API snapshot")
    comparison = compare_api(git("show", BASE + ":" + api.as_posix()).decode(), actual)
    print("PASS tests", passed, "API", comparison, flush=True)
    build.dotnet("pack", sdk, "-c", "Release", "--no-build", "--no-restore", "-o", build.dist,
                 *build.props, "-p:EnablePackageValidation=true", "-p:RunApiCompat=true",
                 "-p:ApiCompatEnableRuleCannotChangeParameterName=true",
                 "-p:PackageValidationBaselinePath=" + str(args.baseline.resolve()))
    marker = sdk / "obj/Release/net10.0/Microsoft.NET.ApiCompat.ValidatePackage.semaphore"
    require(marker.is_file(), "SDK package validation did not run")
    comparison["packageApiCompat"] = "PASS"
    payload = inspect_package(build.dist / PACKAGE, VERSION, commit)
    key = "lib/net10.0/" + DLL
    require(digest(runner.parent / DLL) == payload[key], "Test binary differs from package")
    shutil.copy(build.dist / PACKAGE, build.feed)
    original = build.consumer(PREVIOUS, base_payload[key])
    fresh = build.consumer(VERSION, payload[key])
    substitution = build.swap(original, fresh / DLL)
    print("PASS isolated consumers and 4.0.1 DLL substitution", flush=True)
    cli = build.cli(runner, payload[key])
    for assets in out.rglob("project.assets.json"):
        sources = read(assets)["project"]["restore"]["sources"]
        require(list(sources) == [str(build.feed)], "Unexpected transitive source")
    for metadata in (out / "cache").rglob(".nupkg.metadata"):
        require(read(metadata)["source"] == str(build.feed), "Unexpected package source")
    (build.dist / CHECKSUMS).write_text("".join(f"{h}  {name}\n" for name, h in sorted(hashes(build.dist).items())))
    plan = {"kind": "LOCAL_REHEARSAL_ONLY", "previous": PREVIOUS, "previousCommit": BASE, "version": VERSION,
            "commit": commit, "dotnet": build.dotnet("--version").strip(), "baselinePackage": BASE_PACKAGE,
            "source": "local-only", "tests": passed, "api": comparison, "swap": substitution, "cli": cli,
            "assets": hashes(build.dist), "payload": payload, "githubPrerelease": "NOT_RUN",
            "anonymousNugetRestore": "NOT_RUN", "releaseAllowed": False}
    (out / "evidence.json").write_text(json.dumps(plan, indent=2, sort_keys=True) + "\n")
    print("PASS local rehearsal only", out / "evidence.json")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("previous")
    parser.add_argument("candidate")
    parser.add_argument("baseline", type=Path)
    parser.add_argument("host", type=Path)
    parser.add_argument("destination", type=Path)
    rehearse(parser.parse_args())
