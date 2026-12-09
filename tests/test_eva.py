from pathlib import Path
import os
import shutil
import subprocess
import tempfile
import unittest
from unittest.mock import patch

import act
import eva
import cv2
import numpy as np
from PIL import Image


def xyz(x,y,z):
    return dict(x=x,y=y,z=z)


def surface(v=(0,0,0), a=(0,0,0), height=12, thrust=12):
    return dict(state="surface",frame=1,normal=xyz(0,1,0),velocity=xyz(*v),
                freeAcceleration=xyz(*a),clearance=height,approach=-v[1],thrust=thrust)


class SuitTests(unittest.TestCase):
    def test_pulse_in_different_fields(self):
        for gravity in (0,1.6,9.8):
            speed=9.
            for _ in range(15):
                side,ms,_=eva.brake_pulse(surface(v=(speed,0,0),a=(0,-gravity,0)))
                if side is None:
                    break
                self.assertEqual(side,"left")
                self.assertLessEqual(ms,320)
                new=speed-12*ms/1000
                self.assertLess(abs(new),abs(speed))
                speed=new
            self.assertLess(abs(speed),.5)
        self.assertIsNone(eva.brake_pulse(surface(v=(0,1,0),a=(0,-9.8,0)))[0])
        self.assertEqual(eva.brake_pulse(surface(v=(12,-6,0),a=(0,-25,0),height=5))[:2],("up",320))
        self.assertIn("来不及",eva.brake_pulse(surface(v=(12,-6,0),a=(0,-25,0),height=5))[2])
        self.assertIsNone(eva.brake_pulse(surface(thrust=0))[0])
        self.assertEqual(eva.motion_report(surface(v=(12,0,0)))["沿表面滑动_米每秒"],12)

    def test_visual_flow_limits(self):
        a=np.random.default_rng(123).integers(0,255,(270,480),dtype=np.uint8)
        for dx,expected in ((-5,"left"),(6,"right"),(0,None)):
            b=cv2.warpAffine(a,np.float32([[1,0,dx],[0,1,0]]),(480,270))
            report=eva.view_motion(Image.fromarray(a),Image.fromarray(b),.23)
            self.assertEqual(report.get("横向试刹"),expected)
        turn=cv2.getRotationMatrix2D((240,135),5,1)
        self.assertNotIn("横向试刹",eva.view_motion(Image.fromarray(a),Image.fromarray(cv2.warpAffine(a,turn,(480,270))),.23))
        self.assertNotIn("横向试刹",eva.view_motion(Image.new("L",(480,270)),Image.fromarray(a),.22))

    def test_moving_surface_and_visibility(self):
        vectors=(Path(os.environ["OW_GAME_DIR"]) / "OuterWilds_Data/Managed" / "UnityEngine.CoreModule.dll")
        root=Path(__file__).resolve().parent
        compiler=Path(os.environ["WINDIR"])/"Microsoft.NET/Framework64/v4.0.30319/csc.exe"
        with tempfile.TemporaryDirectory() as tmp:
            exe=Path(tmp)/"air.exe"
            shutil.copy2(vectors,exe.parent)
            subprocess.run([str(compiler),"/nologo","/out:"+str(exe),"/reference:"+str(vectors),
                            str(root/"AirMotion.cs"),str(root/"test-fixtures"/"AirFixture.cs")],check=True)
            subprocess.run([str(exe)],check=True,timeout=5)

    def test_visual_brake_only_at_verified_hold_and_target_lock(self):
        with tempfile.TemporaryDirectory() as tmp:
            p=Path(tmp)/"test.jsonl"
            cache=p.with_suffix(".eva.json")
            cache.write_text('{"pid":7,"dsp":20.25,"side":"left","slide":12}')
            hold=dict(capture_paused=True,checkpoint_locked=False,dsp_time=20.25)
            def record(**kw):
                self.assertEqual(kw["resolved_cmd"][1:],["eva","7","move","A","150","0","0"])
                self.assertTrue(kw["verify_picture"])
                return 0,dict(pid=7,capture_paused=True,dsp_dur=.2)
            with patch.object(eva.capture_pause,"current_process",return_value=(7,0)), \
                 patch.object(eva.capture_pause,"request",return_value=hold), \
                 patch.object(eva.capture_pause,"legacy_game_picture",return_value=None), \
                 patch.object(eva,"inspect",return_value={"state":"visual","can_match":False}):
                kw={"log_path":p,"verify_picture":True}
                self.assertEqual(eva.maneuver("brake",record,None,kw)[0],0)
                with self.assertRaises(ValueError):
                    eva.maneuver("match",record,None,kw)
                hold["dsp_time"]+=.1
                with self.assertRaises(ValueError):
                    eva.maneuver("brake",record,None,kw)
            cmd=["input.exe","eva","7","move","S","180","0","0"]
            self.assertTrue(act.is_locomotion_command(cmd))
            self.assertAlmostEqual(act.estimate_input_exe_sec(cmd),.18)
