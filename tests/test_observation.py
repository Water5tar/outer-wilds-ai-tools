import io
import json
from pathlib import Path
import struct
import tempfile
import unittest
from unittest.mock import patch


import act


class ObservationTests(unittest.TestCase):
    def test_only_reported_presentation_time_is_exempt_from_the_step_limit(self):
        for deferred, expected in [(0,1), (1600,1), (2250,0)]:
            with self.subTest(deferred=deferred), tempfile.TemporaryDirectory() as tmp:
                start=dict(ms=10000,dsp_time=10.0,game_time=10.0,pid=42,capture_paused=False,audio_paused=False)
                end=dict(start,ms=13400,dsp_time=13.4,game_time=13.4,capture_paused=True,audio_paused=True,
                         action="freeze",transition={"marks":[],"deferred_ms":deferred})
                path=Path(tmp)/"final.jpg"
                with patch.object(act.capture_pause,"current_process",return_value=(42,0)), \
                     patch.object(act.capture_pause,"recording_protocol",return_value=5), \
                     patch.object(act.capture_pause,"request",return_value=start), \
                     patch.object(act.capture_pause,"freeze_recording",return_value=end), \
                     patch.object(act,"capture_shot",return_value=(str(path),None)) as shot:
                    rc,result=act._one_interval(take="test",log_path=Path(tmp)/"log",ffmpeg="unused",
                            shot_path=None,alert_shot=path,visited_path=None,audio_ear=False,
                            hold_sec=0,resolved_cmd=None)
                self.assertEqual(rc,expected)
                if deferred:
                    self.assertEqual(result["transition_ms"],deferred)
                    self.assertEqual(shot.call_args.args[-1],path)

    def test_selected_landing_only_assesses_or_jumps_when_explicit(self):
        from point import jump_event, jump_reading
        self.assertEqual(jump_event("jump",3,"arrived"),"跳跃短步结束")
        self.assertEqual(jump_event("assess",3,"arrived"),"测量完成")
        for action, kind in (("assess",7),("jump",6)):
            runner=act.parse_inprocess_action(["point.py",action,"0.45","0.63"])
            self.assertEqual((runner.kind,runner.x,runner.y),(kind,.45,.63))
            with self.assertRaises(ValueError):
                act.parse_inprocess_action(["point.py",action,"0.45","0.63","0.4","0.7"])
        page=bytearray(80)
        struct.pack_into('<fffiif',page,56,1.75,.7,.45,3,0,.5)
        result=jump_reading(page)
        self.assertTrue(result["曾离地"] and result["助推曾点火"])
        self.assertFalse(result["当前着地"])
        self.assertEqual(result["距所选落点_水平米"],1.75)
        self.assertEqual(result["起跳前距落脚中断_米"],.5)
        struct.pack_into('<fffiif',page,56,3.1,.2,.04,4,2,-2)
        result=jump_reading(page)
        self.assertTrue(result["当前着地"] and "无法助推" in result["提示"])
        self.assertEqual(result["起跳前沿目标方向连续落脚_米"],2)
        struct.pack_into('<fffiif',page,56,0,0,0,0,1,0)
        self.assertIn("没有确认", jump_reading(page,5)["提示"])
        self.assertNotIn("先留在这一侧", jump_reading(page,7)["提示"])


    def test_first_alert_ends_long_dwell_and_returns_permanent_shot(self):
        for strip in (True, False):
            with self.subTest(strip=strip), tempfile.TemporaryDirectory() as tmp:
                folder = Path(tmp)
                shot = folder / "held.jpg"
                clock = [10.0]
                flags = iter([0, 17])
                def receipt(action):
                    frozen = action == "freeze"
                    return dict(action=action, pid=64, game_time=clock[0], dsp_time=clock[0],
                                ms=round(clock[0]*1000), audio_paused=frozen, capture_paused=frozen,
                                observation_flags=next(flags) if frozen else 0)

                def resume(action, pid):
                    self.assertEqual(action, "observe_step")
                    return receipt(action)

                def screenshot(ffmpeg, pid, path):
                    path.touch()
                    return str(path), None

                with patch.object(act.capture_pause, "current_process", return_value=(64,)), \
                     patch.object(act.capture_pause, "recording_protocol", return_value=3), \
                     patch.object(act.capture_pause, "request", side_effect=resume) as start, \
                     patch.object(act.capture_pause, "freeze_recording", side_effect=lambda pid: receipt("freeze")), \
                     patch.object(act.time, "sleep", side_effect=lambda s: clock.__setitem__(0, clock[0]+s)), \
                     patch.object(act.time, "monotonic", side_effect=lambda: clock[0]), \
                     patch.object(act, "capture_shot", side_effect=screenshot), \
                     patch.object(act, "load_shot_thumb", return_value=None), \
                     patch.object(act, "run_frozen_helper", return_value={"status": "levels_only"}) as hear, \
                     patch("revisit_memory.after_hold", return_value=None):
                    rc, result = act.execute_interval(take="test", ffmpeg="", log_path=folder/"pause.jsonl",
                        hold_sec=8.0, resolved_cmd=None, shot_path=shot, audio_ear=False, visited_path=None,
                        motion_out=folder/"strip.jpg" if strip else None)
                self.assertEqual(rc, 0)
                self.assertEqual(start.call_count, 2)
                self.assertEqual(result["intervals"], 2)
                self.assertAlmostEqual(result["dsp_dur"], 2.0)
                self.assertTrue(Path(result["shot"]).is_file())
                self.assertEqual(Path(result["shot"]), shot)
                self.assertTrue(result["capture_paused"])
                self.assertIn("落点", result["motion_note"])
                self.assertEqual(result["audio_ear"]["status"], "levels_only")
                self.assertEqual(hear.call_args.args[0][-1], "--event")
                self.assertFalse((folder/"strip.jpg").exists())
                log = [json.loads(s) for s in (folder/"pause.jsonl").read_text().splitlines()]
                self.assertEqual([r["action"] for r in log], ["resume", "freeze"] * 2)

    def test_continuing_alert_does_not_request_same_sound(self):
        result = {"observation": {"new": False}, "capture_paused": True}
        with patch.object(act, "_record_action", return_value=(0, result)), patch.object(act, "run_frozen_helper") as hear:
            self.assertEqual(act.execute_interval(take="test", audio_ear=False), (0, result))
            hear.assert_not_called()

    def test_compact_view_shows_walking_feedback_with_or_without_motion(self):
        for stop, turned, flags in ((1, False, 0), (2, False, 0), (0, True, 23), (3, True, 7)):
            with self.subTest(stop=stop, turned=turned, flags=flags), tempfile.TemporaryDirectory() as tmp:
                folder = Path(tmp)
                start = dict(ms=10000, dsp_time=10., game_time=10., pid=42, capture_paused=False, audio_paused=False)
                end = dict(start, action="freeze", ms=10200, dsp_time=10.2, game_time=10.2, capture_paused=True,
                           audio_paused=True, walking_stop=stop, support_turned=turned, observation_flags=flags)
                with patch.object(act, "ROOT", folder), patch.object(act.capture_pause, "current_process", return_value=(42,0)), \
                     patch.object(act.capture_pause,"recording_protocol",return_value=5), \
                     patch.object(act.capture_pause,"request",return_value=start), \
                     patch.object(act.capture_pause,"freeze_recording",return_value=end), \
                     patch.object(act,"capture_shot",return_value=("held.jpg",None)), \
                     patch.object(act.terrain_map,"capture_if_available",return_value={"ok":False,"state":"older_mod"}), \
                     patch.object(act.known_bodies,"look_at_footing",return_value={"state":"older"}), \
                     patch.object(act,"run_frozen_helper",return_value={}) as hear, patch("revisit_memory.after_hold",return_value=None):
                    rc, result = act.execute_interval(take="test",log_path=folder/"log",ffmpeg="",shot_path=None,
                                  visited_path=None,audio_ear=False,hold_sec=0,resolved_cmd=None)
                self.assertEqual(rc, 0)
                observed = result["observation"]
                if stop:
                    self.assertEqual(observed["walking_stop"], result["walking_stop"])
                if turned:
                    self.assertEqual(observed["footing_note"], result["footing_note"])
                self.assertEqual(bool(observed["signals"]), bool(flags))
                self.assertEqual(hear.called, bool(flags & 16))

    def test_compact_view_preserves_a_refused_landing_measurement(self):
        runner = act.parse_inprocess_action(["point.py","assess","0.45","0.63"])
        page = bytearray(80)
        struct.pack_into("<5i", page, 24, 1, 5, 0, 0, 0)
        struct.pack_into("<q", page, 48, 100)
        struct.pack_into("<fffiif", page, 56, 0.,0.,0.,0,1,0.)
        runner._channel, runner._log_file = page, io.StringIO()
        with patch.object(act.time, "time_ns", return_value=100):
            rc, _, _ = runner.run()
        self.assertEqual(rc, 1)
        report = {"landing_reading":runner.landing_reading}
        with tempfile.TemporaryDirectory() as tmp, patch.object(act, "ROOT", Path(tmp)), \
             patch.object(act, "_record_action", return_value=(rc, report)), patch.object(act, "run_frozen_helper") as hear:
            rc, result = act.execute_interval(take="test", audio_ear=False)
        self.assertEqual(rc, 1)
        self.assertIn("没有确认", result["observation"]["landing_reading"]["提示"])
        hear.assert_not_called()
