import mmap
import os
import re
import shutil
import struct
import subprocess
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import act
import point


class MotionFinishTests(unittest.TestCase):
    def test_cabin_routes_use_one_live_step(self):
        for action, kind in point.CABIN_ACTIONS.items():
            runner = act.parse_inprocess_action(act.resolve_command(["point.py", action]))
            self.assertEqual((runner.kind, runner.action), (kind, action))

    def test_repeated_hatch_prompt_is_one_native_press(self):
        with mmap.mmap(-1, 80) as channel, patch.object(point.subprocess, "run") as send:
            previous = 0
            for request in (0, 1, 1, 2, 2):
                struct.pack_into("<i", channel, 72, request)
                previous = point.cabin_input(channel, previous)
        self.assertEqual([args.args[0][2] for args in send.call_args_list], ["Q", "E"])

    def test_transit_gaze_uses_a_bounded_pitch_even_without_an_object(self):
        code = Path(__file__).with_name("Approach.cs").read_text("utf8")
        bound = re.search(r"Face\(gaze,true,inspect \? FocusPitch\(view\.transform\.position\) : (\d+)f,bearingRate\)", code)
        self.assertIn("Mathf.Lerp(68f,approachPitchLimit,Mathf.InverseLerp(2f,9f,distance))", code)
        self.assertIsNotNone(bound)
        self.assertGreater(int(bound[1]),0)
        self.assertLessEqual(int(bound[1]),15)
        self.assertNotIn("ray.GetPoint(depth", code)
        nav = Path(__file__).with_name("PointNavigation.cs").read_text("utf8")
        self.assertIn("Mathf.Clamp(desired*Mathf.Rad2Deg,-pitchLimit,pitchLimit)", nav)

    def test_native_support_controls_arrival(self):
        foot = Path(__file__).with_name("Approach.cs").read_text("utf8")
        self.assertIn("grounded && !slippery && !wet && approachLanding", foot)
        self.assertNotIn("settledSince", foot)
        ship = Path(__file__).with_name("SelectedFlight.cs").read_text("utf8")
        self.assertIn("if(gear.IsLanded() && !liftingClear)", ship)
        self.assertNotIn("contactTime", ship)

    def test_turning_level_and_touchdown_decisions(self):
        root = Path(__file__).resolve().parent
        nav = (root/"PointNavigation.cs").read_text("utf8")
        foot = (root/"Approach.cs").read_text("utf8")
        ship = (root/"SelectedFlight.cs").read_text("utf8")
        turn = nav[nav.index("internal static float SmoothTurnRate"):nav.index("private void Face(")]
        pitch = re.search(r"pitch = (Mathf.Clamp\(desired[^;]+);", nav).group(1)
        planted = re.search(r"bool planted=([^;]+);", foot).group(1)
        arrival = re.search(r"^\s*if\(near && ([^\r\n]+)\)\s*\{", foot, re.MULTILINE).group(1)
        self.assertIn("-ApproachGeometry.LandingSink(altitudeNow)",ship)
        planet = (root/"PlanetLanding.cs").read_text("utf8")
        self.assertIn("sink=ApproachGeometry.LandingSink(altitude);",planet)
        self.assertNotIn("Stop(Survey)",planet)
        harness = """
using System;
using UnityEngine;
using LocalOuterWildsControl;
class Fixture {
    TURN
    static float Pitch(float desired,float current,float pitchLimit) { return PITCH; }
    static bool FinishFoot(bool near,bool grounded,bool slippery,bool wet,bool approachLanding,float currentSpeed,bool touchdown=false) {
        bool planted=PLANTED;
        return near && ARRIVAL;
    }
    static void Test(bool ok) { if(!ok) throw new Exception("Motion envelope"); }
    static void Main() {
        Test(Pitch(80*Mathf.Deg2Rad,45*Mathf.Deg2Rad,11)<-30);
        Test(Pitch(70*Mathf.Deg2Rad,0,80)>69);
        Test(!FinishFoot(true,true,false,false,true,2.6f));
        Test(FinishFoot(true,true,false,false,true,.6f));
        Test(FinishFoot(true,true,false,false,true,2.6f,true));
        Test(!FinishFoot(true,false,false,false,true,2.6f));
        Test(!FinishFoot(true,true,true,false,true,2.6f));
        Test(!FinishFoot(false,true,false,false,true,.1f));
        Test(ApproachGeometry.LandingSink(2)==11f && ApproachGeometry.LandingSink(15)==11f);
        Test(Math.Abs(ApproachGeometry.LandingSink(30)-16.25f)<.01f);
        Test(Math.Abs(ApproachGeometry.LandingSink(42)-20.45f)<.01f);
        Test(ApproachGeometry.LandingSink(60)==24f && ApproachGeometry.LandingSink(120)==24f);
        float left=60f,fastRate=0f;
        for(int i=0;i<21;i++){
            fastRate=SmoothTurnRate(left,fastRate,280f,11f,2600f,.45f,1f/60f);
            left-=fastRate/60f;
        }
        Test(Math.Abs(left)<6f);
        float rate=0;
        for(int i=0;i<45;i++){
            float next=SmoothTurnRate(i<22?45:-45,rate,88,3.6f,260,.6f,1f/60f);
            Test(Math.Abs(next-rate)<4.34f && Math.Abs(next)<=88);
            rate=next;
        }
    }
}
"""
        for key, source in (("TURN",turn),("PITCH",pitch),("PLANTED",planted),("ARRIVAL",arrival)):
            harness = harness.replace(key,source)
        with tempfile.TemporaryDirectory() as folder:
            folder = Path(folder)
            core = shutil.copy2((Path(os.environ["OW_GAME_DIR"]) / "OuterWilds_Data/Managed/UnityEngine.CoreModule.dll"),folder)
            src = folder/"Fixture.cs"
            src.write_text(harness, "utf8")
            exe = folder/"Fixture.exe"
            csc = Path(os.environ["WINDIR"])/"Microsoft.NET/Framework64/v4.0.30319/csc.exe"
            subprocess.run([csc,"/nologo","/reference:"+core,"/out:"+str(exe),src,root/"ApproachGeometry.cs"],check=True)
            subprocess.run([exe],check=True,timeout=10)
