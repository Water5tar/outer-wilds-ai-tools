"""Compile and exercise the review snapshot inside a temporary working directory."""
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest


def main():
    repo = Path(__file__).resolve().parents[1]
    for variable, required in (("OW_GAME_DIR", "OuterWilds_Data/Managed/Assembly-CSharp.dll"),
                               ("OWML_DIR", "OWML.ModHelper.dll")):
        directory = os.environ.get(variable)
        if not directory or not (Path(directory) / required).is_file():
            raise SystemExit(f"Set {variable} to the directory containing {required}.")
        os.environ[variable] = str(Path(directory).resolve())

    with tempfile.TemporaryDirectory(prefix="outer-wilds-tools-") as folder:
        scratch = Path(folder)
        os.environ["OW_BUILD_PYTHON"] = sys.executable
        for subdir, patterns in (("mod", ("*.cs", "*.ps1", "*.py")), ("tools", ("*.py", "input.cs")),
                                 ("tests", ("test_*.py", "replay_rock_landing.py", "approach_planner.py",
                                            "verify-capture-harmony.py", "audit-movement.ps1"))):
            for pattern in patterns:
                for source in (repo / subdir).glob(pattern):
                    shutil.copyfile(source, scratch / source.name)
        shutil.copytree(repo / "tests/fixtures", scratch / "test-fixtures")
        for log in (repo / "cases/ep06-rock-landing").rglob("*.jsonl"):
            dest = scratch / log.relative_to(repo)
            dest.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(log, dest)
        compiler = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"
        subprocess.run([str(compiler), "/nologo", "/unsafe", "/target:exe",
                        "/out:" + str(scratch / "input.exe"), str(scratch / "input.cs")], check=True)
        dll = scratch / "CameraInput-wake.dll"
        subprocess.run(["powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
                        str(scratch / "build-mod.ps1"), "-CompileOnly", "-OutputDll", str(dll)], check=True)
        os.environ["OW_SILENT_FLIGHT_DLL"] = str(dll)
        subprocess.run([sys.executable, str(scratch / "verify-capture-harmony.py"), str(dll)],
                       cwd=scratch, check=True, timeout=90)
        sys.path.insert(0, str(scratch))
        previous = Path.cwd()
        try:
            os.chdir(scratch)
            suite = unittest.defaultTestLoader.discover(str(scratch), pattern="test_*.py")
            return 0 if unittest.TextTestRunner(verbosity=2).run(suite).wasSuccessful() else 1
        finally:
            os.chdir(previous)


if __name__ == "__main__":
    raise SystemExit(main())
