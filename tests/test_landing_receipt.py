"""Run directly on Windows with Python, without the game or OWML."""
import contextlib
import io
import mmap
from pathlib import Path
import struct
import sys
import tempfile
import unittest
import uuid
from unittest.mock import patch

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent if (HERE.parent / "tools/point.py").is_file() else HERE
sys.path.insert(0, str(ROOT / "tools") if ROOT != HERE else str(HERE))
import act
import point
from replay_rock_landing import attempts


def page(start, end, parking, reason, *, paired=True, pads=False):
    channel = bytearray(80)
    flags = 32 | (256 if paired else 0) | (512 if pads else 0)
    struct.pack_into("<fffiii", channel, 56, end, 0.02, start, 5, reason, flags)
    struct.pack_into("<f", channel, 44, parking)
    return channel


class LandingReceiptTests(unittest.TestCase):
    def test_archived_block_and_retests_use_two_clocks_and_distinct_targets(self):
        records = {(r["日志"], r["命令"]): r for r in attempts(ROOT / "cases/ep06-rock-landing")}
        for cmd, elapsed, audio, parking in [(9,20.1443,20.075,75.16), (10,20.1486,20.096,75.14)]:
            r = records["steps.jsonl", cmd]
            self.assertEqual((r["工具执行成功"], r["导航事件"]), (True, "blocked"))
            self.assertEqual((r["游戏内秒"], r["原声秒"], r["停车点终距_米"]), (elapsed, audio, parking))
            self.assertIsNone(r["本次靠近_米"])
            self.assertIsNone(r["起落架已落稳"])
        stalled = records["after/blocked-steps.jsonl", 3]
        self.assertEqual((stalled["起落架已落稳"], stalled["本次靠近_米"]), (False, 309.16))
        landed, = [r for (log, _), r in records.items() if log == "after/steps.jsonl"]
        self.assertEqual((landed["起落架已落稳"], landed["所选点终距_米"]), (True, 11.54))
        self.assertIsNone(landed["碰撞记录"])

    def test_new_pick_and_repeat_use_only_this_requests_original_mark(self):
        for start, end, parking, gain in [(300, 50, 5, 250), (14, 16, 0, -2), (16, 16, 0, 0)]:
            reading = point.approach_reading(page(start, end, parking, 19), 7)
            self.assertEqual((reading["本次靠近_米"], reading["离所选点_米"], reading["离停车点_米"]),
                             (gain, end, parking))
            self.assertEqual(reading["相对速度_米每秒"], 0.02)
            self.assertEqual((reading["着陆结果"], reading["阻塞原因"]), ("未接地", "未知"))
            self.assertIn("持续推不动", reading["结果"])

    def test_legacy_parking_error_is_never_used_as_progress(self):
        reading = point.approach_reading(page(181.49, 75.16, 0, 5, paired=False), 7)
        self.assertEqual(reading["离停车点_米"], 75.16)
        self.assertIsNone(reading["离所选点_米"])
        self.assertIsNone(reading["本次靠近_米"])
        self.assertEqual(reading["着陆结果"], "未知")
        self.assertNotIn("可继续", reading["结果"])

    def test_refused_selection_has_no_stale_measurements_or_contact(self):
        channel = page(100, 20, 1, 2, pads=True)
        struct.pack_into("<i", channel, 68, 0)  # Older mod refused before setting mode.
        reading = point.approach_reading(channel, 5, "land")
        self.assertEqual((reading["导航状态"], reading["着陆结果"]), ("拒绝", "未知"))
        for key in ("起始距离_米", "离所选点_米", "离停车点_米", "本次靠近_米", "相对速度_米每秒", "起落架已落稳"):
            self.assertIsNone(reading[key], key)

    def test_landing_requires_arrival_and_gear_confirmation(self):
        for reason in (0, 12):
            for paired, pads, expected in [(False,False,"未知"), (True,False,"未接地"), (True,True,"已着陆")]:
                reading = point.approach_reading(page(10, 1, 0, reason, paired=paired, pads=pads), 3)
                self.assertEqual(reading["着陆结果"], expected)
        for reason in (4, 9):
            reading = point.approach_reading(page(10, 10, 0, reason, pads=True), 7)
            self.assertTrue(reading["起落架已落稳"])
            self.assertEqual(reading["着陆结果"], "接地点未确认")

    def test_reach_cli_through_point_mailbox_to_actor_receipt(self):
        for args, action in [(["0.315", "0.81", "--land"], "land"), (["again"], "again")]:
            with self.subTest(action=action), patch.object(sys, "argv", ["act.py", "reach", "--take", "test", *args]), \
                    patch.object(act, "execute_interval", return_value=(0, {})) as interval, \
                    contextlib.redirect_stdout(io.StringIO()):
                self.assertEqual(act.main(), 0)
                runner = act.parse_inprocess_action(interval.call_args.kwargs["resolved_cmd"])
                self.assertEqual(runner.action, action)
                runner.tagname = "Local\\LandingReceipt-" + uuid.uuid4().hex
                with tempfile.TemporaryDirectory() as folder, mmap.mmap(-1,80,tagname=runner.tagname) as game:
                    runner.log_path = Path(folder) / "events.jsonl"
                    requests = []
                    def respond(_):
                        seq, kind = struct.unpack_from("<qi", game)
                        requests.append(kind)
                        if kind != 11:
                            data = page(42, 42, 0, 19)
                            game[44:48] = data[44:48]
                            game[56:80] = data[56:80]
                            struct.pack_into("<i", game, 28, 7)
                        struct.pack_into("<q", game, 48, seq)
                    start = dict(pid=42, ms=1000, game_time=4.0, dsp_time=3.0,
                                 audio_paused=False, capture_paused=False)
                    end = dict(start, action="freeze", ms=2530, game_time=5.55, dsp_time=4.53,
                               audio_paused=True, capture_paused=True)
                    with patch.object(act.capture_pause, "current_process", return_value=(42, 0)), \
                            patch.object(act.capture_pause, "recording_protocol", return_value=16), \
                            patch.object(act.capture_pause, "request", return_value=start), \
                            patch.object(act.airborne_step, "Pulse") as pulse, \
                            patch.object(point.time, "sleep", respond):
                        pulse.return_value.read.return_value = start
                        pulse.return_value.finish.return_value = end
                        rc, payload = act._one_interval(
                            take="test", log_path=Path(folder)/"pause.jsonl", ffmpeg="", shot_path=None,
                            visited_path=None, audio_ear=False, hold_sec=0, jump_runner=runner,
                            resolved_cmd=interval.call_args.kwargs["resolved_cmd"])
                    self.assertEqual(requests, [11, 10] if action=="land" else [9])
                    self.assertIn('"event": "blocked"', payload["cmd_stdout"])
                self.assertEqual(rc, 0)
                result = act.direct_receipt(payload)
                self.assertTrue(result["工具执行成功"])
                self.assertEqual(result["靠近目标"]["着陆结果"], "未接地")
                self.assertEqual(result["靠近目标"]["游戏用时_秒"], 1.55)
                self.assertEqual(result["dsp_dur"], 1.53)


if __name__ == "__main__":
    unittest.main()
