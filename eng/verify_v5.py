"""Offline checks on independently collected evidence. Does not fetch or publish."""
import argparse
from hashlib import sha256
import json
from pathlib import Path
import xml.etree.ElementTree as ET
from zipfile import ZipFile

PREVIOUS = "4.0.1"
BASE = "0fde279dd4fe67e2ca67a989df2b33626f4b7e85ae19e89aa6cdeb5f69d6ec18"
BASE_PACKAGE = "2f665eaaabc90a4adaba75e8f6b8df7d04809c8379e8a3d82900d7a575c87944"
VERSION = "5.0.0-beta.1"
REPO = "https://github.com/SUIREN-KazutoHashimoto/SuirenSDK-RDP"
SOURCE = "https://api.nuget.org/v3/index.json"
SDK = "SuirenSDK.RDP"
DLL = SDK + ".dll"
PACKAGE = f"{SDK}.{VERSION}.nupkg"
CLI_ZIP = f"SuirenSDK-RDP-v{VERSION}-win-x64.zip"
CHECKSUMS = "SHA256SUMS.txt"


def require(condition, message):
    if not condition:
        raise ValueError(message)


def versions(previous, candidate):
    require((previous, candidate) == (PREVIOUS, VERSION), "Unexpected release pair")


def digest(file):
    return sha256(file.read_bytes()).hexdigest()


def inspect_package(path, version, commit):
    with ZipFile(path) as package:
        names = package.namelist()
        require(len(names) == len(set(names)), "Duplicate package entries")
        manifest = ET.fromstring(package.read(SDK + ".nuspec")).find("{*}metadata")
        require(manifest.findtext("{*}id") == SDK and manifest.findtext("{*}version") == version,
                "Package identity mismatch")
        origin = manifest.find("{*}repository")
        require(origin.get("url") == REPO and origin.get("commit") == commit, "Unexpected source")
        require(not manifest.findall(".//{*}dependency"), "Unexpected SDK dependency")
        binary = "lib/net10.0/" + DLL
        require([n for n in names if n.lower().endswith((".dll", ".exe", ".pdb"))] == [binary],
                "Unexpected binaries")
        # nuget.org repository signing changes the container, but must preserve its payload.
        return {n: sha256(package.read(n)).hexdigest() for n in names if n != ".signature.p7s"}


def check_plan(plan):
    versions(plan["previous"], plan["version"])
    require(plan["previousCommit"] == BASE, "Wrong baseline")
    require(len(plan["commit"]) == 64 and all(ch in "0123456789abcdef" for ch in plan["commit"]),
            "Missing source commit")


def github(plan, release, resolved_commit, downloads):
    check_plan(plan)
    tag = "v" + VERSION
    require(release["html_url"] == REPO + "/releases/tag/" + tag and release["tag_name"] == tag
            and release["prerelease"] is True and release["draft"] is False, "Not the intended prerelease")
    require(resolved_commit == plan["commit"], "Wrong tag target")
    expected = plan["assets"]
    require({PACKAGE, CLI_ZIP, CHECKSUMS} <= set(expected), "Incomplete asset plan")
    require(sorted(asset["name"] for asset in release["assets"]) == sorted(expected), "Asset set mismatch")
    for asset in release["assets"]:
        require(asset["browser_download_url"] == REPO + "/releases/download/" + tag + "/" + asset["name"],
                "Unexpected asset origin")
    for name, expected_hash in expected.items():
        require(Path(name).name == name and digest(downloads / name) == expected_hash, "Asset hash mismatch")


def nuget(plan, assets, cache, consumer_output):
    check_plan(plan)
    require(list(assets["project"]["restore"]["sources"]) == [SOURCE], "Unexpected restore source")
    require(list(assets["libraries"]) == [SDK + "/" + VERSION], "Unexpected package graph")
    folder = cache / SDK.lower() / VERSION
    metadata = json.loads((folder / ".nupkg.metadata").read_text(encoding="utf-8-sig"))
    require(metadata["source"] == SOURCE, "Unexpected cached package origin")
    payload = inspect_package(folder / PACKAGE.lower(), VERSION, plan["commit"])
    require(payload == plan["payload"], "Restored package contents differ")
    require(digest(consumer_output / DLL) == payload["lib/net10.0/" + DLL], "Restored consumer DLL mismatch")


def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("plan", type=Path)
    commands = parser.add_subparsers(dest="check", required=True)
    gh = commands.add_parser("github")
    gh.add_argument("release", type=Path)
    gh.add_argument("resolved_commit")
    gh.add_argument("downloads", type=Path)
    ng = commands.add_parser("nuget")
    ng.add_argument("assets", type=Path)
    ng.add_argument("cache", type=Path)
    ng.add_argument("consumer_output", type=Path)
    args = parser.parse_args()
    expected = read(args.plan)
    if args.check == "github":
        github(expected, read(args.release), args.resolved_commit, args.downloads)
    else:
        nuget(expected, read(args.assets), args.cache, args.consumer_output)
    print("PASS offline evidence comparison", args.check)
