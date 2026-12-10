import mmap
import os
import shutil
import struct
import subprocess
import tempfile
import threading
import time
import unittest
import uuid
from pathlib import Path
from unittest.mock import patch

import act
import actor_frame
import picture_guard
import point


class VisibleApproachTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.build = tempfile.TemporaryDirectory()
        cls.addClassCleanup(cls.build.cleanup)
        root = Path(__file__).resolve().parent
        vectors = (Path(os.environ["OW_GAME_DIR"]) / "OuterWilds_Data/Managed" / "UnityEngine.CoreModule.dll")
        cls.fixture = Path(cls.build.name) / "terrain.exe"
        shutil.copy2(vectors, cls.fixture.parent)
        csc = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"
        subprocess.run([csc, "/nologo", "/out:" + str(cls.fixture), "/reference:" + str(vectors),
                        root / "ApproachGeometry.cs", root / "ApproachTerrain.cs",
                        root / "test-fixtures/ApproachTerrainFixture.cs"], check=True)

    def test_compiled_approach_solver(self):
        root = Path(__file__).resolve().parent
        core = Path(os.environ["OW_GAME_DIR"]) / "OuterWilds_Data/Managed/UnityEngine.CoreModule.dll"
        csc = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"
        with tempfile.TemporaryDirectory() as tmp:
            fixture = Path(tmp) / "approach.exe"
            shutil.copy2(core, tmp)
            subprocess.run([csc, "/nologo", "/out:" + str(fixture), "/r:" + str(core),
                            root / "ApproachMppi.cs", root / "test-fixtures/ApproachMppiFixture.cs"],
                           check=True)
            subprocess.run([fixture], check=True, timeout=10)

    def test_crystal_corner_and_inverted_route(self):
        subprocess.run([self.fixture, "crystal"], check=True, timeout=10)

    def test_boarding_distance_and_actor_receipt(self):
        import actor_feedback
        subprocess.run([self.fixture,"boarding"],check=True,timeout=10)
        page=bytearray(80)
        struct.pack_into("<fffi",page,56,17.,3.,6.,0x42440005)
        reading=point.boarding_reading(page,7)
        self.assertFalse(reading["进过光束"])
        self.assertEqual(actor_feedback.feedback({"登船":reading})["登船"]["距舱门_米"],17.)
        struct.pack_into("<i",page,68,0x42440104)
        self.assertEqual(point.boarding_reading(page,3)["结果"],"已进舱")

    def test_landing_uses_same_mark_at_both_ends_and_preserves_parking_range(self):
        page=bytearray(80)
        struct.pack_into("<f",page,44,27.)
        struct.pack_into("<fffiii",page,56,40.,0.,42.29,5,5,256 | 32)
        reading=point.approach_reading(page,7)
        self.assertEqual((reading["本次靠近_米"],reading["离停车点_米"]),(2.29,27.))
        self.assertFalse(reading["起落架已落稳"])
        self.assertIn("未能明显靠近",reading["结果"])
        struct.pack_into("<i",page,72,19)
        self.assertIn("推不动",point.approach_reading(page,7)["结果"])

    def test_clear_floor_uses_the_clicked_point(self):
        subprocess.run([self.fixture,"footing"],check=True,timeout=10)

    def test_ordinary_walk_brakes_before_completion(self):
        subprocess.run([self.fixture,"stop"],check=True,timeout=10)

    def test_turning_away_releases_the_walk_input(self):
        subprocess.run([self.fixture,"heading"],check=True,timeout=10)

    def test_horizon_uses_a_zero_pitch_target(self):
        with patch("sys.argv",["act.py","look","--take","isolated-test","horizon","--no-shot"]), \
                patch.object(act,"execute_interval",return_value=(0,{})) as execute:
            self.assertEqual(act.main(),0)
        runner=act.parse_inprocess_action(execute.call_args.kwargs["resolved_cmd"])
        self.assertEqual((runner.kind,runner.x,runner.y),(14,0.,0.))
        for angles in [("nan","0"),("181","2"),("0","-81")]:
            with self.assertRaises(ValueError):
                act.parse_inprocess_action(act.resolve_command(["point.py","look",*angles]))

    def test_camera_limits_and_native_transitions(self):
        subprocess.run([self.fixture, "camera"], check=True, timeout=10)

    def test_post_on_target_line_left(self):
        subprocess.run([self.fixture,"post-left"],check=True,timeout=10)

    def test_post_on_target_line_right(self):
        subprocess.run([self.fixture,"post-right"],check=True,timeout=10)

    def test_corner_start_alignment_and_unassisted_hop(self):
        subprocess.run([self.fixture,"corner"],check=True,timeout=10)

    def test_previous_dll_suit_request_and_acknowledgement(self):
        channel=bytearray(80)
        struct.pack_into("<i",channel,72,3)
        with patch.object(point.subprocess,"run") as send:
            previous=point.cabin_input(channel,0)
            point.cabin_input(channel,previous)
        self.assertEqual(send.call_count,1)
        self.assertEqual(send.call_args.args[0][1:],["move","D","165","0","0","move","W","245","0","0"])
        self.assertEqual(struct.unpack_from("<i",channel,76)[0],1)

    def test_native_camera_exit_retains_recentering_before_freeze(self):
        channel=bytearray(80)
        struct.pack_into("<ii",channel,68,5,0)
        states=[dict(game_time=t,time_scale=1.) for t in (9.,9.25,9.45,9.54)]
        with patch("capture_pause.recording_protocol",return_value=16), \
             patch("capture_pause.current_process",return_value=(1,None)), \
             patch("capture_pause.request",side_effect=states) as status,patch.object(point.time,"sleep"):
            point.finish_landing_picture(channel,3)
            self.assertEqual(status.call_count,4)
            struct.pack_into("<ii",channel,68,5,5)
            point.finish_landing_picture(channel,7)
            self.assertEqual(status.call_count,4)

    def test_already_level_rejected_before_recording(self):
        channel=bytearray(80)
        def answer(_):
            struct.pack_into("<q",channel,48,struct.unpack_from("<q",channel,0)[0])
            struct.pack_into("<f",channel,56,0.2)
        with patch.object(point.time,"sleep",side_effect=answer):
            with self.assertRaisesRegex(ValueError,"已经朝向"):
                point.check_view_change(channel,0.,0.)
            point.check_view_change(channel,0.,-20.)

    def test_ordinary_gravity_route_around_column_and_up_stairs(self):
        subprocess.run([self.fixture, "ruins"], check=True, timeout=10)

    def test_low_ceiling_and_blocked_pack_lanes(self):
        subprocess.run([self.fixture, "flight"], check=True, timeout=10)

    def test_edge_depth_and_receipts(self):
        subprocess.run([self.fixture, "edge"], check=True, timeout=10)
        for reason, text in [(14, "边沿后方"), (15, "交回操作"), (16, "仍在移动")]:
            data = bytearray(80)
            struct.pack_into("<fffiii", data, 56, .2, .15, 12., 2, reason, 4)
            self.assertIn(text, point.approach_reading(data, 7)["结果"])

    def test_frozen_foot_and_gaze_are_bound_to_same_action(self):
        tag = "Local\\OW-Test-" + uuid.uuid4().hex
        runner = act.parse_inprocess_action(act.resolve_command(
            ["point.py", "reach", ".51", ".64", ".50", ".48"]))
        runner.tagname = tag
        received = []
        with tempfile.TemporaryDirectory() as folder, mmap.mmap(-1,80,tagname=tag) as game:
            runner.log_path = Path(folder)/"action.jsonl"

            def serve():
                acknowledged = 0
                end = time.monotonic()+5
                while time.monotonic()<end and len(received)<2:
                    seq,kind,x,y,fx,fy = struct.unpack_from("<qi4f",game)
                    if seq!=acknowledged and seq%2==0:
                        received.append((seq,kind,x,y,fx,fy))
                        if kind==8:
                            struct.pack_into("<fffiii",game,56,.4,.08,12.,1,0,6)
                            struct.pack_into("<i",game,28,3)
                        struct.pack_into("<q",game,48,seq)
                        acknowledged=seq
                    time.sleep(.001)

            thread=threading.Thread(target=serve)
            thread.start()
            try:
                with patch.object(point,"require_approach_support"):
                    runner.prepare()
                self.assertEqual([r[1] for r in received],[11])
                code,_,_=runner.run()
                self.assertEqual(code,0)
                self.assertEqual(runner.approach_reading["用过的移动方式"],["步行","背包"])
                payload={"靠近目标":runner.approach_reading}
                self.assertEqual(actor_frame.feedback(payload)["靠近目标"],runner.approach_reading)
            finally:
                runner.close()
                thread.join()
            pick,depart=received
            self.assertEqual([round(a,2) for a in pick[2:]],[.51,.64,.5,.48])
            self.assertEqual(depart[:2],(pick[0]+2,8))
            self.assertEqual(depart[4],-1.)

    def test_refusal_and_hover_remain_distinct_from_landing(self):
        data=bytearray(80)
        for phase,reason,expected in [(7,8,"悬停"),(7,5,"缺少"),(3,0,"未确认"),
                                      (3,12,"未确认"),(7,13,"没有全部落稳")]:
            struct.pack_into("<fffiii",data,56,.3,.1,42.,5,reason,32)
            self.assertIn(expected,point.approach_reading(data,phase)["结果"])
        with patch("capture_pause.recording_protocol",return_value=12):
            with self.assertRaises(ValueError): point.require_approach_support()
        for args in (["again",".5",".6"],["reach",".2",".3",".6","1.2"]):
            with self.assertRaises(ValueError):
                act.parse_inprocess_action(act.resolve_command(["point.py",*args]))

    def test_explicit_adapter_first_texture_keeps_microseconds_and_geometry(self):
        with tempfile.TemporaryDirectory() as folder:
            log=Path(folder)/"capture.stderr"
            log.write_bytes(b"[showinfo@ow_first @ 23] n:   0 pts:1796490636715123 pts_time:1.79649e+09 fmt:bgra s:1920x1090 i:P\n")
            self.assertAlmostEqual(picture_guard.media_clock(log),1796490636715.123,places=3)
            self.assertIn("crop",picture_guard.reference_filter(log,(1920,1080)))
