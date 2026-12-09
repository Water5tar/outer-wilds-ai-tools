"""Drive the actual Unity movement callback against a rejecting terrain probe."""
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest


class ContinuousInputTests(unittest.TestCase):
    def test_actor_axes_reach_character_on_every_update(self):
        root = Path(__file__).resolve().parent
        nav = (root / "PointNavigation.cs").read_text(encoding="utf-8-sig")
        callback = nav[nav.index("        private static void OverrideMove("):nav.index("        private bool Ready()")]
        harness = """
using System;
using UnityEngine;
class IInputCommands {}
class InputLibrary { public static IInputCommands moveXZ = new IInputCommands(), look = new IInputCommands(); }
class CapturePause { public static bool IsFrozen = false; }
class Application { public static bool isFocused = true; }
enum CursorLockMode { Locked }
class Cursor { public static CursorLockMode lockState = CursorLockMode.Locked; }
enum InputMode { Character }
class OWInput { public static bool IsInputMode(InputMode m) { return true; } }
class SurvivalControl {
    public static Vector2 AssistedMove(Vector2 move) { return move; }
}
class PointNavigation {
    static PointNavigation instance = new PointNavigation();
    bool walking, leaping = false, approaching, turningView;
    Vector2 move = Vector2.zero;
    void Finish(int phase, string reason) { walking = turningView = false; }
    Vector2 ViewMouseAxes() { return new Vector2(.4f,-.35f); }
    void ApproachEnd(int phase, int reason) { walking = approaching = false; }
    CALLBACK
    static void Main() {
        instance.walking=true; instance.move=new Vector2(-.35f,.6f);
        var side=Vector2.zero;
        OverrideMove(InputLibrary.moveXZ,ref side);
        if(!instance.walking || side!=instance.move) throw new Exception("Expected the selected side with forward input");
        side=Vector2.right;
        OverrideMove(InputLibrary.moveXZ,ref side);
        if(instance.walking || side!=Vector2.right) throw new Exception("Manual movement must take control immediately");
        instance.turningView=true;
        var mouse=Vector2.zero;
        OverrideMove(InputLibrary.look,ref mouse);
        if (mouse!=instance.ViewMouseAxes()) throw new Exception("Missing mouse look increment");
        mouse=Vector2.one;
        OverrideMove(InputLibrary.look,ref mouse);
        if (instance.turningView || mouse!=Vector2.one) throw new Exception("Manual look did not take over");
        // Old preview stopped after 0.31, 0.38, and 0.14 s. A takeover also
        // has to cancel pending navigation before its next steering update.
        foreach (int frames in new[]{174,168,78,174}) {
            instance.walking = true;
            for (int i=0; i<frames; i++) {
                var expected = new Vector2(.05f,1f);
                instance.approaching = i % 2 == 0;
                var axes = expected;
                OverrideMove(InputLibrary.moveXZ, ref axes);
                if (axes != expected || instance.walking || instance.approaching) throw new Exception("Lost movement at frame "+i);
            }
        }
    }
}
"""
        with tempfile.TemporaryDirectory() as folder:
            tmp = Path(folder)
            source = tmp / "Movement.cs"
            source.write_text(harness.replace("CALLBACK", callback), encoding="utf-8-sig")
            core = shutil.copy2((Path(os.environ["OW_GAME_DIR"]) / "OuterWilds_Data/Managed/UnityEngine.CoreModule.dll"), tmp)
            exe = tmp / "Movement.exe"
            csc = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"
            subprocess.run([str(csc), "/nologo", "/reference:"+core, "/out:"+str(exe), str(source)], check=True)
            subprocess.run([str(exe)], check=True, timeout=10)
