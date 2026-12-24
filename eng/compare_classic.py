"""Replay identical Classic updates against the pinned v4.0.1 SDK and a local commit."""
import io
import json
from pathlib import Path
import subprocess
import tempfile
from zipfile import ZipFile

from rehearse_v5 import Build, TESTS, git, output
from verify_v5 import BASE, SDK, require


def replay(commit, candidate):
    with tempfile.TemporaryDirectory() as work:
        build = Build(Path(work), commit)
        with ZipFile(io.BytesIO(git("archive", "--format=zip", commit, "src", "tests", "tools", "LICENSE"))) as archive:
            archive.extractall(build.src)
        project = build.src / TESTS
        if commit == BASE:
            # Apply the candidate's test entry point and fixtures only. Never edit the SDK under test.
            for name in ("ClassicRepaintTests.cs", "ClassicRepaintWire.cs"):
                (project / name).write_bytes(git("show", f"{candidate}:{TESTS.as_posix()}/{name}"))
            session = project / "SessionTests.cs"
            session.write_text(session.read_text().replace("static class SessionTests", "static partial class SessionTests"))
            program = project / "Program.cs"
            anchor = 'if (args is ["--print-api"])'
            entry = git("show", f"{candidate}:{TESTS.as_posix()}/Program.cs").decode().split(anchor)[0]
            require("--classic-repaint" in entry and anchor in program.read_text(), "Test entry point changed")
            program.write_text(entry + anchor + program.read_text().split(anchor, 1)[1])

        build.dotnet("restore", project, "--configfile", build.config, "--no-http-cache", *build.props)
        assets = json.loads((project / "obj/project.assets.json").read_text())
        require(not assets["project"]["restore"].get("sources"), "Unexpected NuGet source")
        build.compile(project)
        result = subprocess.run(["dotnet", output(project) / (SDK + ".Tests.dll"), "--classic-repaint"],
                                cwd=build.src, env=build.env, text=True, capture_output=True, timeout=120)
        require(result.returncode == (1 if commit == BASE else 0), "Unexpected Classic test exit code")
        rows = result.stdout.splitlines()
        expected = []
        counts = {}
        for width in (1920, 1172, 1912):
            passed = 0
            for update in ("raw32", "raw24", "rle24", "noHeaderRaw32", "palette"):
                for fast in (False, True):
                    reason = {"raw24": "BitmapDepth", "rle24": "BitmapDepth", "noHeaderRaw32": "BitmapFlags",
                              "palette": None if fast else "GraphicsUpdate"}.get(update)
                    if commit == BASE and reason:
                        expected.append(f"FAIL Classic after first bitmap width={width} {update} fast={fast} "
                                        f"Unsupported/ProtocolError {reason}")
                    else:
                        expected.append(f"PASS Classic repaint startWidth={width} {update} fast={fast}, pixels and input")
                        passed += 1
            counts[str(width)] = passed
        require(rows == expected, "Classic results differ from the documented cases")
        return dict(commit=commit, passedByFirstWidth=counts, passed=sum(counts.values()), total=len(rows))


if __name__ == "__main__":
    head = git("rev-parse", "HEAD").decode().strip()
    require(git("rev-parse", "v4.0.1^{commit}").decode().strip() == BASE, "Unexpected base")
    require(head != BASE and git("merge-base", BASE, head).decode().strip() == BASE, "Unrelated HEAD")
    print(json.dumps(dict(syntheticOnly=True, baseline=replay(BASE, head), candidate=replay(head, head)), indent=2))
