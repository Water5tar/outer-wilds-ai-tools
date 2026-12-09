import os
import struct
import subprocess
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import act
import flight

ROOT = Path(__file__).resolve().parent


class LandmarkTravelTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        temporary = tempfile.TemporaryDirectory()
        cls.addClassCleanup(temporary.cleanup)
        cls.probe = Path(temporary.name) / "Outdoor.exe"
        source = Path(temporary.name) / "Probe.cs"
        source.write_text("""
using LocalOuterWildsControl;
class Probe {
    static int Main(string[] args) {
        switch (args[0]) {
            case "outdoor": return OutdoorLeapRules.CanLaunch(9.8f,.75f,10f,1f) &&
                !OutdoorLeapRules.CanLaunch(9.8f,.1f,10f,1f) &&
                !OutdoorLeapRules.CanLaunch(9.8f,.75f,4f,1f) && OutdoorLeapRules.CanLaunch(9.8f,.75f,4f,1f,true) ? 0:1;
            case "gravity": return OutdoorLeapRules.CanLaunch(16.79f,1,10,0) &&
                !OutdoorLeapRules.CanLaunch(1.4f*12f,1,10,0) && !OutdoorLeapRules.CanLaunch(20,1,10,0) ? 0:1;
            case "timber": {
                float t=OutdoorLeapRules.ClimbSeconds(12,23,36);
                return t>=1.5f && t<=2.1f && OutdoorLeapRules.ClimbSeconds(12,23,9)<t &&
                    OutdoorLeapRules.ClimbSeconds(12,32,36)<t ? 0:1;
            }
            case "satellite": {
                float moon=OutdoorLeapRules.ClimbSeconds(4,23,36), mid=OutdoorLeapRules.ClimbSeconds(8,23,36);
                return moon>=.5f && moon<=.9f && mid>=1f && mid<=1.5f &&
                    OutdoorLeapRules.TravelSpeed(26,4,moon)<5f && OutdoorLeapRules.TravelSpeed(42,12,1.9f)>8f &&
                    !OutdoorLeapRules.ContinueClimb(.1f,moon,1,11,4,5,30,30,5) ? 0:1;
            }
            case "reserve": return OutdoorLeapRules.ContinueClimb(1,2,.31f,6,12,8,18,20,6) &&
                !OutdoorLeapRules.ContinueClimb(1,2,.28f,6,12,8,18,20,6) &&
                !OutdoorLeapRules.ContinueClimb(1,2,1,6,12,8,18,3,6) &&
                !OutdoorLeapRules.ContinueClimb(1,2,1,6,12,8,1,20,6) ? 0:1;
            case "slopes": return OutdoorLeapRules.CanLaunch(12,1,32,8) &&
                OutdoorLeapRules.CanLaunch(12,1,32,-10) && !OutdoorLeapRules.CanLaunch(12,1,10,12) ? 0:1;
            case "running": return !OutdoorLeapRules.CanLaunch(5.24f,1,9.78f,-.5f,true,5.99f) &&
                OutdoorLeapRules.CanLaunch(5.57f,1,25.55f,0,true,.01f) &&
                OutdoorLeapRules.CanLaunch(12,1,35,2,true,6f) ? 0:1;
            case "coast": return !OutdoorLeapRules.Cushion(-5,1,12,23) &&
                !OutdoorLeapRules.Cushion(-13,20,12,23) && OutdoorLeapRules.Cushion(-13,6,12,23) ? 0:1;
        }
        return 1;
    }
}
""", encoding="utf8")
        compiler = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"
        subprocess.run([compiler, "/nologo", "/out:"+str(cls.probe), ROOT/"OutdoorLeapRules.cs", source], check=True)

    def test_outdoor_range_and_fuel(self):
        subprocess.run([self.probe, "outdoor"], check=True)

    def test_high_gravity_boundary(self):
        subprocess.run([self.probe, "gravity"], check=True)

    def test_timber_hearth_climb_time_and_thrust(self):
        subprocess.run([self.probe, "timber"], check=True)

    def test_low_gravity_climb_time_and_apex(self):
        subprocess.run([self.probe, "satellite"], check=True)

    def test_climb_fuel_headroom_and_coast_distance(self):
        subprocess.run([self.probe, "reserve"], check=True)

    def test_outdoor_grade_by_distance(self):
        subprocess.run([self.probe, "slopes"], check=True)

    def test_moving_moon_run_finishes_near_point_on_foot(self):
        subprocess.run([self.probe, "running"], check=True)

    def test_crystal_cabin_and_narrow_ground_excluded(self):
        src = (ROOT / "Approach.cs").read_text("utf8")
        for guard in ("!crystalTurn", "FieldUp(station", "Headroom(station)", "PlayerState.InGiantsDeep()",
                      "PlayerState.IsInsideShip()", "SurfaceType.Planks", "SurfaceType.Crystal", "!startedInsideShip"):
            self.assertIn(guard, src)

    def test_ground_contact_suppresses_immediate_takeoff_and_horizontal_jets(self):
        src = (ROOT / "Approach.cs").read_text("utf8")
        runout = src.split("if(now<arcRunoutUntil", 1)[1].split("bool mayLift=", 1)[0]
        self.assertIn("needAir=false;", runout)
        self.assertIn("jumpHeld=false;", runout)
        self.assertIn("if(needAir && canJet)", src)
        self.assertIn("aheadAtContact<14f?float.PositiveInfinity", src)

    def test_forward_arc_and_vertical_cushion(self):
        subprocess.run([self.probe, "coast"], check=True)

    def test_survey_translates_without_toggling_or_dropping_view(self):
        self.assertEqual(act.pilot_command("scan-right"),["input.exe","cockpit","move","D","950","0","0"])
        self.assertEqual(act.pilot_command("scan-forward")[3],"W")

    def test_landing_view_receipt_is_independent_of_hover(self):
        runner = act.parse_inprocess_action(act.resolve_command(act.pilot_command("landing-view")))
        runner.box = bytearray(48)
        for confirmed in (0, 1):
            struct.pack_into("<q", runner.box, 24, 20)
            struct.pack_into("<i", runner.box, 40, confirmed)
            with patch.object(flight, "send_height_request", return_value=20) as send:
                self.assertEqual(runner.run()[0], 1-confirmed)
                send.assert_called_once_with(runner.box, 2)

    def test_landing_mode_checks_render_camera_before_projecting(self):
        src=(ROOT/"Approach.cs").read_text("utf8")
        method=src.split("var camera=inShip?",1)[1].split("bool found=",1)[0]
        for part in ("Locator.GetActiveCamera()", "InputMode.LandingCam", "landing.owCamera!=camera", "camera.mainCamera.ViewportPointToRay"):
            self.assertIn(part, method)

    def test_monitor_rim_texel_and_outside_cockpit_frame(self):
        dll=os.environ.get("OW_SILENT_FLIGHT_DLL")
        if not dll:
            dll=self.probe.parent / "ScreenTest.dll"
            subprocess.run(["powershell","-ExecutionPolicy","Bypass","-File",ROOT/"build-mod.ps1",
                            "-CompileOnly","-OutputDll",dll],check=True)
        fixture=self.probe.parent / "LandingScreenFixture.exe"
        compiler=Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"
        subprocess.run([compiler,"/nologo","/out:"+str(fixture),ROOT/"test-fixtures/LandingScreenFixture.cs"],check=True)
        managed=(Path(os.environ["OW_GAME_DIR"]) / "OuterWilds_Data/Managed")
        subprocess.run([fixture,dll,managed,Path(os.environ["OWML_DIR"])],check=True)

    def test_pad_search_starts_at_mark_then_checks_nearest_ring(self):
        src=(ROOT/"SelectedFlight.cs").read_text("utf8")
        self.assertLess(src.index("FitsGear(loc,vertical"),src.index("FindAdjacentPad(loc,vertical"))
        self.assertIn("for(int radius=1;radius<=16;radius++)",src)
        self.assertIn("!FitsGear(hit.point,localUp,out padNormal)",src)
        self.assertIn("Physics.OverlapCapsuleNonAlloc",src)

    def test_open_sky_and_stationary_hover_after_unsafe_landing(self):
        walking=(ROOT/"Approach.cs").read_text("utf8")
        self.assertIn("RayHit(center+up*.8f,up,180f",walking)
        self.assertIn("RayHit(station+up*.8f,up,180f",walking)
        flying=(ROOT/"SelectedFlight.cs").read_text("utf8")
        self.assertIn("if(landingRequested && !gear.IsLanded()) BeginAltitudeHold();",flying)

    def test_outdoor_arc_has_forward_or_coast_only(self):
        src=(ROOT/"Approach.cs").read_text("utf8").split("private bool RunOutdoorArc",1)[1].split("private Vector3 PackInput",1)[0]
        self.assertIn("(push?forward:Vector3.zero)+up*lift",src)
        self.assertNotIn("desired-velocity",src)

