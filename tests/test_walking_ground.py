import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest


class WalkingGroundTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        scratch = tempfile.TemporaryDirectory()
        cls.addClassCleanup(scratch.cleanup)
        cls.exe = Path(scratch.name) / "WalkingFixture.exe"
        root = Path(__file__).resolve().parent
        core = (Path(os.environ["OW_GAME_DIR"]) / "OuterWilds_Data/Managed/UnityEngine.CoreModule.dll")
        shutil.copy2(core, cls.exe.parent)
        compiler = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"
        subprocess.run([str(compiler), "/nologo", "/out:" + str(cls.exe), "/reference:" + str(core),
                        str(root / "WalkingGround.cs"), str(root / "test-fixtures/WalkingGroundFixture.cs")], check=True)

    def check_geometry(self, scene):
        result = subprocess.run([str(self.exe), scene], capture_output=True, timeout=10)
        self.assertEqual(result.returncode, 0, result.stderr.decode(errors="replace"))

    def test_plank_and_threshold_seams(self):
        self.check_geometry("seams")

    def test_requested_strafe_survives_gravity_change_at_recorded_stop(self):
        self.check_geometry("gravity-strafe")

    def test_solid_rail_only_protects_floor_up_to_its_face(self):
        self.check_geometry("rail")

    def test_unprotected_cliff_and_sideways_momentum(self):
        self.check_geometry("cliff")

    def test_intentional_descent_only_releases_one_edge_step(self):
        self.check_geometry("drop-step")

    def test_open_ship_hatch_and_exterior_lip(self):
        self.check_geometry("hatch")

    def test_uneven_rock_and_steep_face(self):
        self.check_geometry("rocks")

    def test_stair_riser_does_not_hide_a_cliff(self):
        self.check_geometry("stairs")

    def test_grazing_and_head_on_body_contacts(self):
        self.check_geometry("wall")

    def test_open_sandy_grade_still_checks_walls_and_edges(self):
        self.check_geometry("open-sand")

    def test_connected_downhill_and_drop(self):
        self.check_geometry("down-grade")

    def test_no_progress_still_stops(self):
        self.check_geometry("stall")

    def test_suited_low_steps_and_cliff(self):
        self.check_geometry("low-step")

    def test_suited_normal_steps_and_cliff(self):
        self.check_geometry("normal-step")

    def test_suited_high_steps_and_cliff(self):
        self.check_geometry("high-step")

    def test_unsuited_low_steps_and_cliff(self):
        self.check_geometry("no-pack")

    def test_wet_dangerous_narrow_or_blocked_landing(self):
        self.check_geometry("landing-room")

    def test_forward_landing_probe(self):
        self.check_geometry("visible-landing")

    def test_mode_boundaries(self):
        self.check_geometry("gravity-boundaries")
