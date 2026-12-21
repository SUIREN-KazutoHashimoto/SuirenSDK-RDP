"""Make an offline test kit. Never publish or change the official package verification gates."""
import argparse
import io
import json
from pathlib import Path
import shutil
from zipfile import ZipFile, ZIP_DEFLATED

from rehearse_v5 import Build, TESTS, CLI, ROOT, compare_api, git, hashes, output
from verify_v5 import (BASE, CHECKSUMS, DLL, PACKAGE, PREVIOUS, SDK, VERSION,
                       digest, inspect_package, read, require)

KEY = "lib/net10.0/" + DLL
NOTES = "release-" + VERSION + ".md"
PORTABLE = f"SuirenSDK-RDP-v{VERSION}-windows-dotnet.zip"


def tree(path, commit):
    path.mkdir()
    b = Build(path, commit)
    b.env.pop("NUGET_CERT_REVOCATION_MODE", None)
    b.props.append("-p:SourceRevisionId=" + commit)
    with ZipFile(io.BytesIO(git("archive", "--format=zip", commit, "src", "tools", "tests", "docs", "LICENSE"))) as src:
        src.extractall(b.src)
    return b


def local_cli(b, runner, expected):
    stage = b.root / "stage"
    project = b.src / "tools" / CLI
    opts = ["-p:UseAppHost=false", "-p:SelfContained=false"]
    b.restore(project, *opts)
    b.dotnet("publish", project, "-c", "Release", "--no-restore", "-o", stage, *b.props, *opts)
    require(set(hashes(stage)) == {DLL, CLI + ".dll", CLI + ".deps.json", CLI + ".runtimeconfig.json"},
            "Unexpected apphost or CLI files")
    require(read(stage / (CLI + ".deps.json"))["runtimeTarget"]["name"] == ".NETCoreApp,Version=v10.0",
            "Unexpected platform binding")
    shutil.copy(b.src / "LICENSE", stage)
    shutil.copy(b.src / "docs" / NOTES, stage)
    with ZipFile(b.dist / PORTABLE, "w", ZIP_DEFLATED) as z:
        for f in sorted(stage.iterdir()):
            z.write(f, f.name)
    unpacked = b.root / "unpacked"
    with ZipFile(b.dist / PORTABLE) as z:
        z.extractall(unpacked)
    require(hashes(stage) == hashes(unpacked) and digest(unpacked / DLL) == expected, "CLI payload mismatch")
    cli = unpacked / (CLI + ".dll")
    require(b.dotnet(cli, "--version").strip() == SDK + " " + VERSION, "Wrong CLI version")
    require("--diagnostics" in b.dotnet(cli, "--help"), "Missing diagnostic switch")
    require("Offline SDK checks passed" in b.dotnet(cli, "--self-test"), "Self-test failed")
    require(b.dotnet(runner, "--verify-cli", cli).count("PASS packaged CLI") == 3, "Missing CLI checks")
    return dict(managedEntry="PASS", loopback=3, windowsApphost="NOT_INCLUDED",
                cliDll=digest(cli), sdkDll=expected)


def run(out):
    source = git("rev-parse", "HEAD").decode().strip()
    require(git("rev-parse", "v4.0.1^{commit}").decode().strip() == BASE, "Wrong base")
    git("merge-base", "--is-ancestor", BASE, source)
    git("diff", "--check", BASE, source)
    git("diff", "--exit-code", BASE, source, "--", ".github", "eng/*.ps1", "eng/*.json")
    require(not out.is_relative_to(ROOT), "Destination must be outside the checkout")
    out.mkdir()
    old = tree(out / "base", BASE)
    b = tree(out / "candidate", source)
    api = TESTS / "PublicApi.txt"
    require((old.src / TESTS / "PublicApi.cs").read_bytes() == (b.src / TESTS / "PublicApi.cs").read_bytes(),
            "API generation changed")
    base = old.src / "src" / SDK
    old.restore(base)
    old.compile(base)
    old.dotnet("pack", base, "--no-build", "--no-restore", "-c", "Release", "-o", old.dist, *old.props)
    reference = old.dist / f"{SDK}.{PREVIOUS}.nupkg"
    old_files = inspect_package(reference, PREVIOUS, BASE)
    print("PASS rebuilt baseline from pinned tag, not a registry download", flush=True)

    tests = b.src / TESTS
    b.restore(tests)
    b.compile(tests)
    runner = output(tests) / (SDK + ".Tests.dll")
    results = {}
    for name in ("release", "noHardwareIntrinsics"):
        if name != "release":
            b.env["DOTNET_EnableHWIntrinsic"] = "0"
        log = b.dotnet(runner)
        b.env.pop("DOTNET_EnableHWIntrinsic", None)
        passed = sum(line.startswith("PASS ") for line in log.splitlines())
        require(passed >= 660 and log.count("PASS Classic repaint startWidth=") == 30 and
                "FAIL " not in log, "Regression test incomplete")
        (out / (name + ".txt")).write_text(log)
        results[name] = passed
        print("PASS", name, passed, flush=True)
    actual = b.dotnet(runner, "--print-api")
    require(actual == (b.src / api).read_text(), "Unreviewed API")
    comparison = compare_api((old.src / api).read_text(), actual)
    sdk = b.src / "src" / SDK
    b.dotnet("pack", sdk, "--no-build", "--no-restore", "-c", "Release", "-o", b.dist, *b.props,
             "-p:EnablePackageValidation=true", "-p:RunApiCompat=true",
             "-p:ApiCompatEnableRuleCannotChangeParameterName=true",
             "-p:PackageValidationBaselinePath=" + str(reference))
    require((sdk / "obj/Release/net10.0/Microsoft.NET.ApiCompat.ValidatePackage.semaphore").is_file(),
            "ApiCompat did not run")
    comparison["packageApiCompatVsTagBuild"] = "PASS"
    payload = inspect_package(b.dist / PACKAGE, VERSION, source)
    require(digest(runner.parent / DLL) == payload[KEY], "Tests did not use packaged SDK")
    print("PASS pack", comparison, flush=True)

    shutil.copy(reference, b.feed)
    original = b.consumer(PREVIOUS, old_files[KEY])
    shutil.copy(b.dist / PACKAGE, b.feed)
    require(not (b.root / "cache" / SDK.lower() / VERSION).exists(), "Candidate cache not empty")
    fresh = b.consumer(VERSION, payload[KEY])
    restored = b.root / "cache" / SDK.lower() / VERSION / PACKAGE.lower()
    require(digest(restored) == digest(b.dist / PACKAGE), "Package restore changed content")
    swap = b.swap(original, fresh / DLL)
    print("PASS 4.0.1 app with SDK-only replacement and clean beta consumer", flush=True)
    cli = local_cli(b, runner, payload[KEY])
    for build in (b, old):
        for assets in build.root.rglob("project.assets.json"):
            require(list(read(assets)["project"]["restore"]["sources"]) == [str(build.feed)], "Unexpected source")
        for meta in (build.root / "cache").rglob(".nupkg.metadata"):
            require(read(meta)["source"] == str(build.feed), "Unexpected cache source")
    shutil.copy(b.src / "docs" / NOTES, b.dist)
    (b.dist / CHECKSUMS).write_text("".join(f"{h}  {n}\n" for n, h in sorted(hashes(b.dist).items())))
    plan = dict(kind="LOCAL_TEST_KIT", previous=PREVIOUS, previousCommit=BASE, version=VERSION, commit=source,
                dotnet=b.dotnet("--version").strip(), baseline="BUILT_FROM_TAG", baselinePackage=digest(reference),
                publishedBaselineComparison="NOT_RUN", source="local-only", tests=results, api=comparison,
                swap=swap, cli=cli, assets=hashes(b.dist), payload=payload, githubPrerelease="NOT_RUN",
                anonymousNugetRestore="NOT_RUN", remoteSession="NOT_RUN", releaseAllowed=False)
    (out / "evidence.json").write_text(json.dumps(plan, indent=2, sort_keys=True) + "\n")
    print("PASS local-only kit, no publishing", flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("destination", type=Path)
    run(parser.parse_args().destination.resolve())
