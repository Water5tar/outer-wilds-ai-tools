import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest


class CameraRecenterTests(unittest.TestCase):
    def test_recorded_move_uses_one_camera_route_across_resume(self):
        root = Path(__file__).resolve().parent
        csc = Path(os.environ["WINDIR"])/"Microsoft.NET/Framework64/v4.0.30319/csc.exe"
        with tempfile.TemporaryDirectory() as folder:
            probe = Path(folder)/"camera-test.exe"
            driver = Path(folder)/"input.exe"
            subprocess.run([str(csc), "/nologo", "/unsafe", "/out:"+str(driver), str(root/"input.cs")], check=True)
            subprocess.run([str(csc), "/nologo", "/out:"+str(probe),
                            str(root/"test-fixtures/CameraMoveFixture.cs")], check=True)
            subprocess.run([str(probe), str(driver)], check=True, timeout=10)

    def test_native_pitch_continues_across_recording_hold(self):
        root = Path(__file__).resolve().parent
        managed = (Path(os.environ["OW_GAME_DIR"]) / "OuterWilds_Data/Managed")
        compiler = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"
        with tempfile.TemporaryDirectory() as folder:
            mod = Path(folder) / "CameraInput.dll"
            probe = Path(folder) / "CameraRecenter.exe"
            subprocess.run(["powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass",
                            "-File", str(root / "build-mod.ps1"), "-CompileOnly", "-OutputDll", str(mod)],
                           cwd=root, check=True, timeout=70)
            references = [(Path(os.environ["OWML_DIR"]) / "0Harmony.dll"), managed / "Assembly-CSharp.dll",
                          managed / "UnityEngine.CoreModule.dll", managed / "netstandard.dll"]
            subprocess.run([str(compiler), "/nologo", "/out:" + str(probe),
                            *["/r:" + str(p) for p in references], str(root / "test-fixtures/CameraRecenterFixture.cs")],
                           check=True, timeout=30)
            subprocess.run([sys.executable, str(root / "verify-capture-harmony.py"), "--host", str(probe), str(mod)],
                           cwd=folder, check=True, timeout=45)
