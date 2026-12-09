import io
import json
import math
import mmap
import struct
import subprocess
import sys
import tempfile
from pathlib import Path
import unittest
import uuid
from contextlib import nullcontext, redirect_stderr, redirect_stdout
from unittest.mock import MagicMock, call, patch

import act
import flight
import interactables
import known_bodies
import signalscope


class AltitudeHoldTests(unittest.TestCase):
    def test_pilot_switches_use_the_recording_wrapper(self):
        for action in flight.HEIGHT_ACTIONS:
            with self.subTest(action=action), patch.object(sys, 'argv', ['act.py', 'pilot', '--take', 'test', action]), \
                    redirect_stdout(io.StringIO()), patch.object(act, 'execute_interval', return_value=(0, {})) as go:
                self.assertEqual(act.main(), 0)
                options = go.call_args.kwargs
                runner = act.parse_inprocess_action(options['resolved_cmd'])
                self.assertIsInstance(runner, flight.AltitudeAction)
                self.assertEqual(runner.enabled, action == 'hover')
                self.assertTrue(options['verify_picture'])
                self.assertFalse(options['landing_view'])

    def test_old_game_is_rejected_before_capture_or_resume(self):
        with tempfile.TemporaryDirectory() as temp, patch.object(flight, 'HEIGHT_MAP', 'test-' + uuid.uuid4().hex), \
                patch.object(act.capture_pause, 'current_process', return_value=(999, 0)), \
                patch.object(act.capture_pause, 'request') as request, patch('picture_guard.StepCapture.start') as start:
            with self.assertRaisesRegex(RuntimeError, '未加载'):
                act._one_interval(take='test', log_path=Path(temp)/'log', ffmpeg='', shot_path=None,
                                  visited_path=None, audio_ear=False, hold_sec=0, verify_picture=True,
                                  resolved_cmd=act.resolve_command(act.pilot_command('hover')))
            request.assert_not_called()
            start.assert_not_called()

    def test_switch_acknowledgement_and_pid(self):
        name = 'test-' + uuid.uuid4().hex
        with mmap.mmap(-1, 48, tagname=name) as box, patch.object(flight, 'HEIGHT_MAP', name):
            struct.pack_into('<ii', box, 0, flight.HEIGHT_VERSION, 123)
            with self.assertRaisesRegex(RuntimeError, '未加载'):
                flight.open_height_channel(456)
            for action, state, expected in [('hover', 1, 0), ('hover', 3, 0), ('hover', 4, 1),
                                            ('hover', 5, 1), ('hover-off', 0, 0)]:
                runner = flight.AltitudeAction(action)
                runner.prepare(123)
                def acknowledge(_):
                    seq, enabled = struct.unpack_from('<qi', box, 8)
                    self.assertEqual(seq % 2, 0)
                    self.assertEqual(enabled, int(action == 'hover'))
                    struct.pack_into('<iq', box, 20, state, seq)
                try:
                    with patch.object(flight.time, 'sleep', side_effect=acknowledge):
                        self.assertEqual(runner.run()[0], expected)
                finally:
                    runner.close()

    def test_expired_on_request_is_replaced_by_off(self):
        runner = flight.AltitudeAction('hover')
        runner.box = bytearray(48)
        with patch.object(flight.time, 'monotonic', side_effect=[10, 11]):
            self.assertEqual(runner.run()[0], 1)
        seq, enabled = struct.unpack_from('<qi', runner.box, 8)
        self.assertEqual(enabled, 0)
        self.assertGreater(seq, 0)
        self.assertEqual(seq % 2, 0)


class ShoreTests(unittest.TestCase):
    def test_old_bridge_uses_pictures_without_sending_a_command(self):
        import capture_pause
        page = bytearray(4096)
        with patch.object(capture_pause, 'file_lock', return_value=nullcontext()), \
                patch.object(known_bodies, 'open_running_bridge', return_value=nullcontext(page)), \
                patch.object(known_bodies, 'request', return_value={'shore':{'state':'rise'}}) as ask:
            self.assertEqual(known_bodies.look_at_shore()['state'], 'visual')
            ask.assert_not_called()
            struct.pack_into('<i',page,240,known_bodies.SHORE_VERSION)
            self.assertEqual(known_bodies.look_at_shore()['state'], 'rise')
            self.assertEqual(ask.call_args.args[1], 'shore')

    def test_measurements_and_uncertainty(self):
        for raw, expected in [
                ({'state': 'bank', 'distance': 3.7, 'yaw': -30, 'rise_first': True}, '先短浮'),
                ({'state': 'rise'}, '浮起'), ({'state': 'look_along'}, '沿看得见的岸线'),
                ({'state': 'head_blocked', 'yaw': 35}, '右前'), ({'state': 'out_of_water'}, '还未确认站稳'),
                ({'state': 'ashore'}, '有支撑')]:
            with self.subTest(raw=raw):
                self.assertIn(expected, known_bodies.shore_reading({'shore': raw})['note'])
        self.assertEqual(known_bodies.shore_reading({'status':'bad_request'})['state'], 'visual')
        self.assertEqual(known_bodies.shore_reading({})['state'], 'unavailable')
        self.assertNotIn('progress', known_bodies.shore_reading({'shore':{'state':'rise'}}))
        self.assertIn('相对岩壁', known_bodies.shore_reading({'shore':{'state':'head_blocked','stalled':True}})['progress'])

    def test_swim_step_queries_only_around_a_frozen_action(self):
        cmd = ['input.exe', 'move', 'W', '600', '0', '0']
        self.assertTrue(act.shore_forward_step(cmd))
        self.assertTrue(act.shore_forward_step(['input.exe', 'move', 'SHIFT+W', '1050', '15', '165']))
        for changed in (['move','S','600','0','0'], ['move','W','100','0','0'], ['aim','W','600','40','0'],
                        ['move','W+SP','600','0','0'], ['move','SHIFT+A','1100','-135','-110']):
            self.assertFalse(act.shore_forward_step(['input.exe', *changed]))
        for cmd_args, before, recorded, expected in [
                (cmd,'tracking',True,['start','after']), (cmd,'visual',True,['start']),
                (cmd,'tracking',False,['start']), (['input.exe','move','A','600','0','0'],'tracking',True,['clear','reset'])]:
            with self.subTest(before=before, recorded=recorded), \
                    patch.object(act.capture_pause, 'file_lock', return_value=nullcontext()), \
                    patch.object(act.capture_pause, 'current_process', return_value=(42, 0)), \
                    patch.object(act.capture_pause, 'legacy_game_picture', return_value=None), \
                    patch.object(act, '_record_action', return_value=(0, {'capture_paused':recorded})), \
                    patch.object(known_bodies, 'look_at_shore', side_effect=[{'state':before},{'state':'rise'}]) as look:
                _, result=act.execute_interval(shore=True, resolved_cmd=cmd_args)
                self.assertEqual([c.args[0] for c in look.call_args_list], expected)
                self.assertEqual('shore' in result, recorded)

    def test_shore_cli_keeps_per_step_recording(self):
        self.assertIn("没有测到坡度", known_bodies.shore_reading({'status':'bad_request'})['note'])
        with patch.object(sys,'argv',['act.py','run','--take','test','--shore','--','input.exe','move','W','600','0','0']), \
                redirect_stdout(io.StringIO()), patch.object(act,'execute_interval',return_value=(0,{})) as go:
            self.assertEqual(act.main(),0)
            self.assertTrue(go.call_args.kwargs['shore'])
            self.assertTrue(go.call_args.kwargs['verify_picture'])
            self.assertFalse(go.call_args.kwargs['open_terrain'])

    def test_visual_shore_with_close_approach_reports_no_measured_slope(self):
        cmd = ['input.exe', 'move', 'SHIFT+W', '1050', '15', '165']
        for signals, state, specific in (([act.CLOSING_SURFACE], 'visual', True),
                                         ([act.CLOSING_SURFACE, '刚失去脚下支撑'], 'unavailable', True),
                                         ([], 'visual', False), ([act.CLOSING_SURFACE], 'bank', False)):
            observation = {'signals': signals, 'new': False}
            record = {'capture_paused': True, 'motion_note': '观察运动方向', 'observation': observation}
            with self.subTest(state=state,signals=signals), \
                    patch.object(act.capture_pause,'file_lock',return_value=nullcontext()), \
                    patch.object(act.capture_pause,'current_process',return_value=(42, 0)), \
                    patch.object(act.capture_pause,'legacy_game_picture',return_value=None), \
                    patch.object(act,'_record_action',return_value=(0,record)), \
                    patch.object(known_bodies,'look_at_shore',side_effect=[{'state':state,'note':'原提示'}]*2):
                _, result = act.execute_interval(shore=True, resolved_cmd=cmd)
                self.assertEqual('坡度未知' in result['shore']['note'], specific)
                self.assertEqual('motion_note' in result, not (specific and signals==[act.CLOSING_SURFACE]))
                self.assertEqual(result['observation'], observation)


class ReadingDwellTests(unittest.TestCase):
    def test_limits_and_pacing(self):
        for chars, comment, extra, expected in [
            (1, False, 0, 2.0), (30, False, 0, 6.6), (30, True, 0, 8.8),
            (30, False, 1.5, 8.1), (30, True, 1.5, 10.3), (50, False, 0, 10.6),
            (74, False, 0, 15.4), (75, False, 0, 15.4), (1000, True, 10, 20.0),
        ]:
            with self.subTest(chars=chars, comment=comment, extra=extra):
                self.assertEqual(act.compute_reading_dwell_sec(chars, comment, extra), expected)

    def test_invalid_reading_inputs(self):
        for chars, extra in [(0, 0), (-1, 0), (30, -0.1), (30, 10.01), (30, float("nan"))]:
            with self.subTest(chars=chars, extra=extra), self.assertRaises(ValueError):
                act.compute_reading_dwell_sec(chars, extra=extra)


class DwellCliTests(unittest.TestCase):
    def test_pilot_runs_one_bounded_cockpit_command(self):
        for action in act.PILOT_INPUT_ACTIONS:
            with self.subTest(action=action), patch.object(sys, "argv", ["act.py", "pilot", "--take", "test", action]), \
                    redirect_stdout(io.StringIO()), patch.object(act, "execute_interval", return_value=(0, {})) as go:
                self.assertEqual(act.main(), 0)
                options = go.call_args.kwargs
                cmd = options["resolved_cmd"]
                self.assertEqual(Path(cmd[0]).name, "input.exe")
                self.assertEqual(cmd[1], "cockpit")
                self.assertLessEqual(act.estimate_input_exe_sec(cmd), 1.1)
                self.assertTrue(act.is_locomotion_command(cmd))
                self.assertTrue(options["verify_picture"])
                self.assertEqual(options["landing_view"], not action.startswith("glance-"))
                self.assertEqual(options["hold_sec"], 0)
        for side in ("left","right","forward","back"):
            c = act.pilot_command("nudge-"+side)
            self.assertIn((c[3], c[8]), (("A","D"), ("D","A"), ("S","W"), ("W","S")))
            self.assertEqual(c[4], c[9])
        self.assertEqual(act.pilot_command("pull-up")[2:], ["move","SHIFT","550","0","0"])
        self.assertEqual(act.pilot_command("sink")[2:], ["move","CTRL","150","0","0"])
        self.assertEqual(act.pilot_command("glance-right")[2:], ["glance","right"])

    def check_success(self, flags, seconds, result, motion_out=None):
        argv = ["act.py", "dwell", "--take", "test", *flags]
        with patch.object(sys, "argv", argv), redirect_stdout(io.StringIO()) as out, \
                patch.object(act, "execute_interval", return_value=(0, {"ok": True})) as execute:
            self.assertEqual(act.main(), 0)
        self.assertEqual(execute.call_args.kwargs["hold_sec"], seconds)
        self.assertEqual(execute.call_args.kwargs["motion_out"], motion_out)
        self.assertEqual(json.loads(out.getvalue()), {"ok": True, **result})

    def test_seconds(self):
        self.check_success(["--sec", "0.2"], 0.2, {})
        self.check_success(["--sec", "20", "--extra", "0"], 20.0, {})

    def test_motion_cli(self):
        strip = act.ROOT / "motion-strip.jpg"
        for seconds, flags, expected in [
            (2.0, [], strip), (2.0, ["--no-motion"], None), (1.0, [], None),
            (1.0, ["--motion"], strip), (1.5, [], strip), (10.0, [], strip),
        ]:
            with self.subTest(seconds=seconds, flags=flags):
                self.check_success(["--sec", str(seconds), *flags], seconds, {}, expected)

    def test_chars(self):
        self.check_success(["--chars", "30"], 6.6, {"read_chars": 30, "computed_dwell_sec": 6.6})

    def test_landing_view_uses_images_from_this_input_only(self):
        from PIL import Image
        with tempfile.TemporaryDirectory() as tmp:
            shot = Path(tmp)/"current.png"
            Image.new("RGB", (160, 90), "blue").save(shot)
            with patch.object(act.capture_pause, "file_lock", return_value=nullcontext()), \
                    patch.object(act.capture_pause, "current_process", return_value=(42, 0)), \
                    patch.object(act.capture_pause, "legacy_game_picture", side_effect=[
                        Image.new("RGB", (160, 90), "red"), None]) as capture, \
                    patch.object(act, "_record_action", side_effect=lambda **kw: (0, {"shot":str(shot)})):
                _, result = act.execute_interval(landing_view=True)
                with Image.open(result["landing_view"]) as pair:
                    self.assertGreater(pair.getpixel((100, 80))[0], 240)
                    self.assertGreater(pair.getpixel((800, 80))[2], 240)
                _, unavailable = act.execute_interval(landing_view=True)
                self.assertNotIn("landing_view", unavailable)
                self.assertIn("landing_note", unavailable)
                act.execute_interval()
                self.assertEqual(capture.call_count, 2)

    def test_chars_comment_extra(self):
        self.check_success(["--chars", "30", "--comment", "--extra", "1.5"], 10.3,
                           {"read_chars": 30, "computed_dwell_sec": 10.3})

    def test_invalid_cli(self):
        for flags in [[], ["--sec", "1", "--chars", "3"], ["--sec", "2", "--comment"],
                      ["--sec", "2", "--extra", "1"], ["--sec", "0.19"], ["--sec", "21"],
                      ["--chars", "0"], ["--chars", "3", "--extra", "-1"],
                      ["--chars", "3", "--extra", "11"], ["--sec", "2.0", "--motion", "--no-motion"]]:
            with self.subTest(flags=flags), patch.object(sys, "argv", ["act.py", "dwell", "--take", "test", *flags]), \
                    redirect_stderr(io.StringIO()), patch.object(act, "execute_interval") as execute:
                with self.assertRaises(SystemExit) as error:
                    act.main()
                self.assertEqual(error.exception.code, 2)
                execute.assert_not_called()


class InteractablesCliTests(unittest.TestCase):
    def setUp(self):
        self.targets = [{"kind": "read", "seen": False}, {"kind": "talk", "seen": True},
                        {"kind": "interact"}, {"kind": "interact", "seen": 0},
                        {"kind": "repair", "seen": False}]
        self.snapshot = {"ready": True, "radius": 20, "targets": self.targets}

    def output(self, *flags):
        with patch.object(sys, "argv", ["interactables.py", *flags]), \
                patch.object(interactables, "read", return_value=self.snapshot), \
                redirect_stdout(io.StringIO()) as out:
            self.assertEqual(interactables.main(), 0)
        return out.getvalue()

    def test_default_exact_output(self):
        self.assertEqual(self.output(), json.dumps(self.snapshot, indent=2) + "\n")

    def test_unseen(self):
        expected = dict(self.snapshot, total_targets=5, targets=[self.targets[0], self.targets[4]])
        self.assertEqual(json.loads(self.output("--unseen")), expected)


class HudTests(unittest.TestCase):
    def test_direction_hints(self):
        cases = [
            (0, 0, 1, "正前方 · 正在靠近"),
            (34, 15, -2, "右前方 34° · 略高 15° · 正在远离"),
            (-148, 0, -3, "左后方 148°（需大幅向左转） · 正在远离"),
            (-90, -12, 0, "左侧 90° · 略低 12° · 距离基本不变"),
            (179, -40, .1, "正后方 179°（需大幅向右转） · 下方 40° · 正在靠近"),
            (0, -90, 0, "正下方 · 距离基本不变"),
        ]
        for yaw, pitch, closing, expected in cases:
            with self.subTest(yaw=yaw, pitch=pitch, closing=closing):
                self.assertEqual(known_bodies.format_direction_hint(yaw, pitch, closing), expected)

    def test_enrich_only_hud_fields(self):
        state = dict(status="ok", origin="player_camera", grounded=False, in_water=True,
                     in_zero_g=False, inside_ship=False)
        ship = dict(kind="ship", label="飞船", locked=False, distance_m=300, closing_mps=-2,
                    yaw_deg=34, pitch_deg=15, in_view=True)
        lock = dict(ship, kind="locked", label="locked_target", locked=True, yaw_deg=-148, in_view=False)
        raw = dict(state, name="", known=["unused"], hud_targets=[dict(ship, extra="unused"), lock])
        result = known_bodies.enrich_hud_reply(raw)
        self.assertEqual(result, dict(state, hud_targets=[
            dict(ship, direction_hint="右前方 34° · 略高 15° · 正在远离"),
            dict(lock, direction_hint="左后方 148°（需大幅向左转） · 略高 15° · 正在远离")]))
        self.assertNotIn("direction_hint", raw["hud_targets"][0])
        self.assertEqual(known_bodies.enrich_hud_reply(dict(state, hud_targets=[], locked=False)),
                         dict(state, hud_targets=[]))
        error = {"status": "observer_not_ready"}
        self.assertEqual(known_bodies.enrich_hud_reply(error), error)

    @patch("visited_space.compass", return_value={})
    def test_cli_dispatch(self, compass):
        self.assertEqual(known_bodies.ACTIONS["hud"], 5)
        state = dict(status="ok", origin="player_camera", grounded=True, in_water=False,
                     in_zero_g=False, inside_ship=True, hud_targets=[])
        error = {"status": "observer_not_ready"}
        for action, raw, expected, code in [
            ("hud", dict(state, name="", known=[]), state, 0),
            ("hud", error, error, 1),
            ("known", dict(status="ok", known=[], hud_targets=[], in_water=False), dict(status="ok", known=[]), 0),
        ]:
            bridge = object()
            with self.subTest(action=action, status=raw["status"]), patch.object(sys, "argv", ["known_bodies.py", action]), \
                    patch.object(known_bodies, "open_running_bridge", return_value=nullcontext(bridge)) as opened, \
                    patch.object(known_bodies, "request", return_value=raw) as request, redirect_stdout(io.StringIO()) as out:
                self.assertEqual(known_bodies.main(), code)
                opened.assert_called_once_with()
                request.assert_called_once_with(bridge, action, "")
                self.assertEqual(json.loads(out.getvalue()), expected)


class SignalscopeTests(unittest.TestCase):
    def test_status_allowlist(self):
        hidden = dict(yaw_deg=12, pitch_deg=34, elevation=56, degrees_from_scope=78,
                      aimed_index=1, signal_count=2, distance_m=40)
        raw = dict(hidden, ok=True, frequency="test", signals=[
            dict(hidden, strength=0.919, label="secret", known=True)])
        expected = dict(ok=True, frequency="test", zoomed=False, current_strength=0.92,
                        signal_level="较强", aligned_signal=None)
        self.assertEqual(signalscope.sanitize_status(raw), expected)
        raw["signals"].append(dict(hidden, strength=0.92, known=False, label="secret"))
        for known in (False, True):
            raw["signals"][1]["known"] = known
            expected.update(signal_level="已对准（绿圈）", aligned_signal=dict(
                known=known, label="secret" if known else "未知", distance_m=40))
            self.assertEqual(signalscope.sanitize_status(raw), expected)
        raw.update(ok=False, error="unequipped", status_code=-2)
        self.assertEqual(signalscope.sanitize_status(raw), dict(ok=False, error="unequipped", status_code=-2))

    def test_signal_levels(self):
        for value, label in [(0, "无明显信号"), (.15, "微弱"), (.4, "中等"), (.72, "较强"), (.92, "已对准（绿圈）")]:
            self.assertEqual(signalscope.signal_level(value), label)

    def test_rejected_commands(self):
        for action in (["sweep", "--index", "-1"], ["scan", "--duration", "2.99"],
                       ["scan", "--duration=6.01"], ["scan", "--duration=nan"]):
            for module, prefix in [(act, ["act.py", "run", "--take", "test", "--", "signalscope.py"]),
                                   (signalscope, ["signalscope.py"])]:
                with self.subTest(action=action, prefix=prefix), patch.object(sys, "argv", prefix + action), \
                        patch.object(act.capture_pause, "request") as request, \
                        patch.object(signalscope, "query_signalscope") as query, \
                        redirect_stderr(io.StringIO()) as err, self.assertRaises(SystemExit) as caught:
                    module.main()
                self.assertEqual(caught.exception.code, 2)
                self.assertIn("--index" if action[0] == "sweep" else "--duration", err.getvalue())
                query.assert_not_called()
                request.assert_not_called()
        with patch.object(signalscope, "file_lock") as lock, self.assertRaises(ValueError):
            signalscope.query_signalscope(2)
        lock.assert_not_called()

    def test_scan_and_sweep_hold_rejected(self):
        for action in (["scan"], ["sweep", "--index", "1"]):
            argv = ["act.py", "run", "--take", "test", "--hold", "1.0", "--", "signalscope.py", *action]
            with patch.object(sys, "argv", argv), redirect_stderr(io.StringIO()), \
                    patch.object(act, "execute_interval") as execute:
                self.assertEqual(act.main(), 2)
                execute.assert_not_called()

    def test_act_sweep_cli(self):
        def offline_interval(*, resolved_cmd, **kwargs):
            rc, out, _ = act.parse_inprocess_action(resolved_cmd).run()
            return rc, json.loads(out)

        argv = ["act.py", "run", "--take", "test", "--", "signalscope.py", "sweep", "--index", "1"]
        with patch.object(sys, "argv", argv), redirect_stdout(io.StringIO()), \
                patch.object(act, "execute_interval", side_effect=offline_interval), \
                patch.object(signalscope, "run_sweep", return_value={"ok": True}) as sweep:
            self.assertEqual(act.main(), 0)
            sweep.assert_called_once_with(1)

    def test_sweep_motion_and_pitch_recovery(self):
        for pitch, initial_hint in [(20, 20), (-20, -20), (-15, 20)]:
            yaw, pitch_left = 120.0, float(pitch)
            moves = []
            units = signalscope.UNITS_PER_DEG

            def query(action):
                self.assertEqual(action, signalscope.ACTION_STATUS)
                deg = math.hypot(yaw, pitch_left)
                target = dict(yaw_deg=yaw, pitch_deg=initial_hint, degrees_from_scope=deg,
                              strength=.96 if deg <= 1 else .2, distance_m=321,
                              known=False, label="hidden source")
                return 0, dict(ok=True, frequency="test", signals=[{}, target], aimed_index=1, signal_count=2)

            def aim(cmd, **kwargs):
                nonlocal yaw, pitch_left
                self.assertEqual(cmd[:3], [str(act.ROOT / "input.exe"), "aim", "-"])
                ms, x, y = map(int, cmd[3:])
                moves.append((ms, x, y))
                yaw -= x / units
                pitch_left += y / units
                return MagicMock(returncode=0, stderr="")

            with self.subTest(pitch=pitch, hint=initial_hint), \
                    patch.object(signalscope, "query_signalscope", side_effect=query), \
                    patch.object(signalscope.subprocess, "run", side_effect=aim), \
                    patch.object(signalscope.time, "sleep") as sleep:
                result = signalscope.run_sweep(1)
                ms, x, y = moves[0]
                self.assertEqual(y, 0)
                self.assertAlmostEqual(x / units, 112, delta=.1)
                self.assertGreaterEqual(ms, 1000)
                self.assertEqual(ms, round(112 / 65 * 1000))
                self.assertLess(moves[1][2] * initial_hint, 0)
                wrong_guess = pitch * initial_hint < 0
                self.assertEqual(len(moves), 3 if wrong_guess else 2)
                if wrong_guess:
                    self.assertGreater(moves[2][2], 0)
                for step, (ms, x, y) in enumerate(moves[1:]):
                    speed = 42 if step == 0 else 32
                    self.assertAlmostEqual(ms, math.hypot(x, y) / units / speed * 1000, delta=5)
                self.assertEqual(sleep.call_args_list, [call(.12)] + [call(.08)] * (len(moves) - 1))
                self.assertTrue(result["aligned"])
                self.assertEqual((result["steps"], result["label"], result["distance_m"]), (len(moves), "未知", 321))
                self.assertEqual(set(result), {"ok", "frequency", "found", "aligned", "label", "known",
                                               "distance_m", "current_strength", "signal_level",
                                               "steps", "reminder"})
                self.assertNotIn("hidden source", json.dumps(result))

    def test_cockpit_guidance(self):
        error = "Player is NOT in character/scope mode."
        for run in (signalscope.run_status, signalscope.run_sweep, signalscope.run_scan):
            for response in ((-1, dict(ok=False, error=error)), RuntimeError(error)):
                with self.subTest(run=run.__name__, response=response), \
                        patch.object(signalscope, "query_signalscope", side_effect=[response]), \
                        patch.object(signalscope.subprocess, "Popen") as launch:
                    result = run()
                    self.assertFalse(result["ok"])
                    for phrase in ("飞船驾驶座", "匹配星球速度", "转动飞船机头"):
                        self.assertIn(phrase, result["error"])
                    launch.assert_not_called()

    def test_scan_sectors(self):
        samples = [(0,.16),(45,.21),(90,.32),(135,.43),(180,.54),(225,.65),
                   (270,.762),(315,.64),(360,.3)]
        result = signalscope.summarize_blind_scan(samples, "test")
        self.assertEqual(result["sector_peaks"], dict(zip([s[0] for s in signalscope.SECTORS],
                                                          [.3,.21,.32,.43,.54,.65,.76,.64])))
        self.assertTrue(result["full_circle"])
        self.assertEqual(result["coarse_direction"], "左侧(-90°)")
        self.assertEqual((result["peak_strength"], result["peak_level"]), (.76, "较强"))
        self.assertFalse(result["auto_aimed"])
        weak = signalscope.summarize_blind_scan([(0,.149),(32,.17)], "")
        self.assertIsNone(weak["coarse_direction"])
        self.assertFalse(weak["full_circle"])
        self.assertEqual(weak["scanned_deg"], 32)
        self.assertNotIn("一圈", weak["coarse_yaw_hint"])

    def test_scan_preflight(self):
        for raw in [dict(ok=False, error="missing", signals=["secret"]), dict(ok=True, zoomed=True)]:
            with patch.object(signalscope, "query_signalscope", return_value=(0, raw)), \
                    patch.object(signalscope.subprocess, "Popen") as popen:
                self.assertFalse(signalscope.run_scan()["ok"])
                popen.assert_not_called()

    def simulate_scan(self, frames, *, full=False, interrupted="", rc=0, have_compass=True, breaks=()):
        # Advance the measured camera and waveform independently of the PC clock.
        pos = 0
        def heading():
            return (330. + frames[pos][0]) % 360. if have_compass else None
        def query(action):
            return 0, dict(ok=True, frequency="test", signals=[
                dict(strength=frames[pos][1], known=False, label="hidden", distance_m=21)])
        ends = iter([*breaks, len(frames)-1])
        class Aim:
            returncode = rc
            def __enter__(self): return self
            def __exit__(self, *_): pass
            def poll(self): return rc if pos == self.end or self.stopped else None
            def __init__(self, *args, **kwargs):
                self.end, self.stopped = next(ends), False
            def terminate(self): self.stopped = True
            def communicate(self, timeout=None):
                nonlocal pos
                if self.poll() is None:
                    pos += 1
                    if self.poll() is None:
                        raise signalscope.subprocess.TimeoutExpired("aim", timeout)
                return interrupted, "aim failed" if rc else ""
        with patch.object(signalscope, "read_heading", side_effect=heading), \
                patch.object(signalscope, "query_signalscope", side_effect=query), \
                patch.object(signalscope, "cancel_camera_aim", return_value=True), \
                patch.object(signalscope.subprocess, "Popen", side_effect=Aim) as launch:
            result = signalscope.run_scan(3., full=full)
            self.assertEqual(launch.call_args_list[0].args[0][1:], ["aim","-","3000","1855","0"])
            self.assertEqual(launch.call_count, len(breaks)+1)
            return result

    def test_scan_frozen_interrupted_or_failed(self):
        for arc in (0, 60):
            result = self.simulate_scan([(0,.27),(arc,.27)], full=True, interrupted="Action stopped at the frozen frame.")
            self.assertEqual(result["scanned_deg"], arc)
            self.assertFalse(result["full_circle"])
            if not arc:
                self.assertIsNone(result["coarse_direction"])
        self.assertEqual(self.simulate_scan([(0,.27),(0,.27)], rc=1)["error"], "aim failed")

    def test_scan_without_compass_still_compares_signals(self):
        result = self.simulate_scan([(0,.12),(40,.38),(83,.66)], full=True, have_compass=False)
        self.assertEqual(result["peak_strength"],.66)
        self.assertEqual(signalscope.actor_reading(result)["实扫角度"],"无法核实")
        self.assertFalse(result["full_circle"])
        self.assertNotIn("coarse_direction",result)

    def test_partial_input_turn_is_completed_using_measured_angles(self):
        frames = [(angle,.27) for angle in range(0,361,30)]
        result = self.simulate_scan(frames, full=True, breaks=(6,))
        self.assertTrue(result["full_circle"])
        self.assertEqual(result["scanned_deg"],360.)
        self.assertIsNone(result["coarse_direction"])

    def test_weak_sweep_cannot_claim_alignment_or_reveal_distance(self):
        raw = dict(ok=True, frequency="test", signals=[dict(strength=.3, degrees_from_scope=0.,
                    known=True, label="hidden", distance_m=70)])
        with patch.object(signalscope,"query_signalscope",return_value=(0,raw)):
            result = signalscope.run_sweep()
        self.assertFalse(result["aligned"])
        self.assertIsNone(result["distance_m"])
        self.assertNotIn("hidden",str(result))
        self.assertIn("尚未合拢",result["reminder"])

    def test_strong_ahead(self):
        raw = dict(ok=True, frequency="test", signals=[dict(strength=.1), dict(strength=.60)])
        with patch.object(signalscope, "query_signalscope", return_value=(0, raw)) as query, \
                patch.object(signalscope.subprocess, "Popen") as launch, \
                patch.object(signalscope, "cancel_camera_aim") as cancel:
            result = signalscope.run_scan()
        query.assert_called_once_with(signalscope.ACTION_STATUS)
        launch.assert_not_called()
        cancel.assert_not_called()
        self.assertTrue(result["already_strong_ahead"])
        self.assertEqual((result["scanned_deg"], result["current_strength"]), (0, .60))

    @unittest.skipUnless(sys.platform == "win32", "Windows named mapping")
    def test_camera_cancel_protocol(self):
        private_name = "Local\\test-camera-" + uuid.uuid4().hex
        with patch.object(signalscope, "CAMERA_CHANNEL", private_name):
            self.assertFalse(signalscope.cancel_camera_aim())
            with signalscope.mmap.mmap(-1, 64, tagname=private_name) as view:
                pack = signalscope.struct.pack_into
                for seq in (40, 41):
                    pack("<qfff", view, 0, seq, 1855., 0., 4000.)
                    with patch.object(signalscope.struct, "pack_into", wraps=pack) as write:
                        self.assertTrue(signalscope.cancel_camera_aim())
                    self.assertEqual([c.args[3:] for c in write.call_args_list],
                                     [(41, 0., 0., 0.), (42,)])
                    self.assertEqual(signalscope.struct.unpack_from("<qfff", view), (42, 0., 0., 0.))

    def test_peak_stops(self):
        for reason, values in [("aligned_peak",[.12,.3,.94,.3]),
                               ("passed_peak",[.2,.54,.44,.2])]:
            result = self.simulate_scan(list(zip([0.,9.,31.,65.], values)))
            self.assertTrue(result["stopped_on_peak"])
            self.assertEqual(result["stop_reason"], reason)
            self.assertEqual(result["scanned_deg"], 31.)
            self.assertEqual(result["current_strength"], values[2])
            self.assertEqual(result["peak_strength"], max(values))
            if reason == "aligned_peak":
                self.assertEqual(result["aligned_signal"]["distance_m"], 21)
                self.assertNotIn("hidden", str(result))
            else:
                self.assertIsNone(result["aligned_signal"])

    def test_full_scan_ignores_peaks(self):
        frames = [(angle,.98 if angle < 90 else .3) for angle in range(0,361,30)]
        result = self.simulate_scan(frames, full=True)
        self.assertEqual((result["scanned_deg"],len(result["sector_peaks"])),(360.,8))
        self.assertTrue(result["full_circle"])
        self.assertEqual(result["current_strength"], .3)
        self.assertIsNone(result["aligned_signal"])

    def test_bare_moving_commands_delegate_once_status_is_read_only(self):
        for args in (["scan", "--full"], ["sweep", "--index", "1"], ["status"]):
            with patch.object(sys, "argv", ["signalscope.py", *args]), \
                    patch.object(signalscope, "recording_take", return_value="take-b2") as resolve, \
                    patch.object(signalscope.subprocess, "run", return_value=MagicMock(returncode=0)) as delegate, \
                    patch.object(signalscope, "run_status", return_value={"ok":True}), redirect_stdout(io.StringIO()):
                self.assertEqual(signalscope.main(),0)
                if args == ["status"]:
                    resolve.assert_not_called()
                    delegate.assert_not_called()
                else:
                    self.assertEqual(delegate.call_args.args[0], [sys.executable, str(act.ROOT / "act.py"), "run",
                                     "--take", "take-b2", "--", "signalscope.py", *args])

    def test_inprocess_parity(self):
        for args, func, expected in [(["status"], "run_status", call()), (["scan"], "run_scan", call(4.0, full=False)),
                                     (["sweep"], "run_sweep", call(0)),
                                     (["sweep", "--index", "1"], "run_sweep", call(1)),
                                     (["scan", "--duration=6"], "run_scan", call(6.0, full=False)),
                                     (["scan", "--duration", "4.5", "--full"], "run_scan", call(4.5, full=True))]:
            for ok in (True, False):
                payload = dict(ok=ok, frequency="test")
                with patch.object(signalscope, "recording_take", return_value=None), patch.object(signalscope, func, return_value=payload) as invoke:
                    runner = act.parse_inprocess_action(["signalscope.py", *args])
                    rc, stdout, stderr = runner.run()
                    self.assertEqual(invoke.call_args_list, [expected])
                    with patch.object(sys, "argv", ["signalscope.py", *args]), \
                            redirect_stdout(io.StringIO()) as out, redirect_stderr(io.StringIO()) as err:
                        self.assertEqual(signalscope.main(), rc)
                    self.assertEqual(invoke.call_args_list, [expected, expected])
                    self.assertEqual((out.getvalue().strip(), err.getvalue().strip()), (stdout, stderr))


class MotionTests(unittest.TestCase):
    def test_cli_validation(self):
        for flags in [["--chars", "3"], ["--sec", ".79"], ["--sec", "10.01"]]:
            with patch.object(sys, "argv", ["act.py", "dwell", "--take", "test", "--motion", *flags]), \
                    redirect_stderr(io.StringIO()), patch.object(act, "execute_interval") as execute, \
                    self.assertRaises(SystemExit) as caught:
                act.main()
            self.assertEqual(caught.exception.code, 2)
            execute.assert_not_called()

    def test_translated_textures(self):
        import numpy as np
        from PIL import Image

        texture = np.random.default_rng(40).integers(0, 256, (180, 320), dtype=np.uint8)
        with tempfile.TemporaryDirectory() as tmp:
            folder = Path(tmp)
            for shift, direction, count in [(2, "right", 4), (-2, "left", 2), (0, "static", 3)]:
                paths = []
                for i in range(count):
                    paths.append(folder / f"{i}.png")
                    Image.fromarray(np.roll(texture, shift * i, axis=1)).save(paths[-1])
                out = folder / f"{direction}.jpg"
                result = act.build_motion_strip(paths, out, [i * 0.4 for i in range(count)])
                self.assertGreater(out.stat().st_size, 0)
                with Image.open(out) as img:
                    self.assertEqual((img.format, img.size), ("JPEG", (1280, 1440)))
                    img.verify()
                self.assertEqual(result["frames_captured"], count)
                self.assertEqual(result["overall"]["direction"], direction)
                for zone in result["zones"].values():
                    self.assertEqual(zone["direction"], direction)
                if shift:
                    self.assertGreater(result["moving_area_pct"], 90)

    def test_capture_lifecycle(self):
        for mode in ("success", "timeout", "no_window", "one_frame", "spawn_failure"):
            events = []
            clock = [10.]
            def pause(action, pid=None):
                self.assertEqual(pid, 42)
                events.append(action)
                return dict(action=action, dsp_time=clock[0], ms=int(clock[0]*1000), pid=42,
                            audio_paused=action == "recording_freeze", capture_paused=action == "recording_freeze", game_time=1)

            def window(pid):
                events.append("window")
                return 0 if mode == "no_window" else 123

            def sleep(seconds):
                clock[0] += seconds

            def spawn(cmd, **kwargs):
                self.assertEqual(events, ["window", "resume"])
                self.assertIn("fps=5.556,scale=640:-2", cmd)
                if mode == "spawn_failure":
                    raise OSError("spawn failure")
                for i in range(1 if mode == "one_frame" else 2):
                    Path(cmd[-1].replace("%02d", f"{i+1:02d}")).touch()
                proc = MagicMock(returncode=0)
                def communicate(timeout=None):
                    if timeout is not None:
                        self.assertAlmostEqual(timeout, 1.3)
                        if mode == "timeout":
                            sleep(timeout)
                            raise act.subprocess.TimeoutExpired("ffmpeg", timeout)
                    return None, ""
                proc.communicate.side_effect = communicate
                proc.poll.return_value = None if mode == "timeout" else 0
                proc.kill.side_effect = lambda: events.append("kill")
                return proc

            def build(paths, out, times):
                self.assertEqual(events[-1], "recording_freeze")
                self.assertTrue(all(path.exists() for path in paths))
                self.assertEqual(len(times), 2)
                return {"frames_captured": 2, "overall": {"direction": "right" if mode == "success" else "static"},
                        "moving_area_pct": 5 if mode == "timeout" else 0}

            bridge = bytearray(64)
            bridge[12] = 1  # recording_freeze protocol
            with self.subTest(mode=mode), tempfile.TemporaryDirectory() as tmp, \
                    patch("revisit_memory.travel_state", return_value="unknown"), \
                    patch.object(act.capture_pause, "current_process", return_value=(42,)), \
                    patch.object(act.capture_pause.mmap, "mmap", return_value=nullcontext(bridge)), \
                    patch.object(act.capture_pause, "request", side_effect=pause), \
                    patch.object(act, "capture_shot", return_value=("shot.jpg", None)), \
                    patch.object(act, "load_shot_thumb", return_value=b"thumb"), \
                    patch.object(act, "compute_scene_delta", return_value={"changed": True}), \
                    patch.object(act, "find_main_hwnd", side_effect=window), \
                    patch.object(act.time, "sleep", side_effect=sleep), \
                    patch.object(act.time, "monotonic", side_effect=lambda: clock[0]), \
                    patch.object(act.subprocess, "Popen", side_effect=spawn), \
                    patch.object(act, "build_motion_strip", side_effect=build):
                folder = Path(tmp)
                rc, result = act.execute_interval(take="fake", log_path=folder/"log", ffmpeg="fake",
                    shot_path=folder/"shot.jpg" if mode == "success" else None,
                    visited_path=None, audio_ear=False, hold_sec=.8, resolved_cmd=None,
                    motion_out=folder/"out.jpg")
                self.assertEqual(rc, 0)
                self.assertEqual(events, ["window", "resume"] + (["kill"] if mode == "timeout" else []) + ["recording_freeze"])
                self.assertAlmostEqual(result["cmd_dur"], 1.3 if mode == "timeout" else .8)
                self.assertEqual([json.loads(row)["action"] for row in (folder/"log").read_text().splitlines()],
                                 ["resume", "freeze"])
                self.assertEqual("motion_error" in result, mode != "success")
                if mode in ("success", "timeout"):
                    self.assertEqual(result["motion_strip"], str(folder/"out.jpg"))
                    self.assertEqual(result["motion_summary"]["frames_captured"], 2)
                    self.assertIn("out.jpg", result["motion_note"])
                    if mode == "success":
                        self.assertIn("再补一次 dwell", result["motion_note"])
                else:
                    self.assertNotIn("motion_note", result)


class RecordingHandoffTests(unittest.TestCase):
    def test_frozen_receipt_only_includes_available_recorded_mouse_samples(self):
        pause = act.capture_pause
        for protocol, raw, command, expected in [(4, 180.5, 1.5, True), (4, 0, 0, True),
                                                  (4, -1, -1, False), (3, 180.5, 1.5, False)]:
            capture, camera = bytearray(64), bytearray(64)
            act.struct.pack_into("<i", capture, 12, protocol)
            act.struct.pack_into("<qqfidfiii", capture, 16, 100, 123, 0, 1, 4.5, 5, 2, 42, 0)
            act.struct.pack_into("<ff", camera, 56, raw, command)
            def channel(*args, tagname, **kwargs):
                return nullcontext(capture if tagname == pause.CHANNEL else camera)
            with self.subTest(protocol=protocol, raw=raw), patch.object(pause, "file_lock", return_value=nullcontext()), \
                 patch.object(pause.time, "time_ns", return_value=100), patch.object(pause.mmap, "mmap", side_effect=channel):
                receipt = pause.request("recording_freeze", 42)
            self.assertTrue(receipt["capture_paused"] and receipt["step_limited"])
            self.assertEqual("camera_input" in receipt, expected)
            if expected:
                self.assertEqual(receipt["camera_input"], {"filtered_native_peak": raw, "accepted_command_peak": command})

    def test_focus_only_on_held_game_then_require_fresh_status(self):
        pause = act.capture_pause
        for held, action, ack, allowed in [(1, 0, 8, True), (2, 0, 6, True), (0, 0, 8, True), (1, 2, 6, False)]:
            box = bytearray(64)
            act.struct.pack_into('<qi', box, 0, 8, action)
            act.struct.pack_into('<q', box, 16, ack)
            act.struct.pack_into('<ii', box, 52, held, 42)
            def reply(_):
                sequence, op = act.struct.unpack_from('<qi', box)
                self.assertEqual((sequence, op), (100, pause.COMMAND['status']))
                act.struct.pack_into('<q', box, 16, sequence)

            with self.subTest(held=held, action=action, ack=ack), patch.object(pause, 'file_lock', return_value=nullcontext()), \
                    patch.object(pause.mmap, 'mmap', return_value=nullcontext(box)), \
                    patch.object(pause.time, 'time_ns', return_value=100), patch.object(pause.time, 'sleep', side_effect=reply), \
                    patch.object(pause, 'activate_game_window') as focus:
                if allowed:
                    self.assertEqual(pause.prepare_recording_status(42)['sequence'], 100)
                else:
                    with self.assertRaisesRegex(RuntimeError, 'not been acknowledged'):
                        pause.prepare_recording_status()
                    self.assertEqual(act.struct.unpack_from('<qi', box), (8, action))
                self.assertEqual(focus.call_count, int(bool(held and allowed)))

    def test_background_freeze_wakes_only_after_publishing_and_requires_matching_reply(self):
        pause = act.capture_pause
        for opcode, reply_pid, audio, expected in [(0, 42, 1, 100), (1, 42, 1, 8), (0, 43, 1, None), (0, 42, 0, None)]:
            box = bytearray(64)
            act.struct.pack_into('<qi', box, 0, 8, opcode)
            act.struct.pack_into('<i', box, 56, 42)
            def activate(pid):
                self.assertEqual(pid, 42)
                sequence, command = act.struct.unpack_from('<qi', box)
                self.assertEqual((sequence, command), (8 if opcode == 1 else 100, 1))
                act.struct.pack_into('<qqfidfiii', box, 16, sequence, 10, 0., audio, 4.5, 5., 1, reply_pid, 0)
            with self.subTest(opcode=opcode, pid=reply_pid, audio=audio), patch.object(pause, 'file_lock', return_value=nullcontext()), \
                    patch.object(pause.mmap, 'mmap', return_value=nullcontext(box)), patch.object(pause.time, 'time_ns', return_value=100), \
                    patch.object(pause, 'activate_game_window', side_effect=activate) as focus:
                if expected is None:
                    with self.assertRaisesRegex(RuntimeError, 'changed|paused audio'):
                        pause.request('freeze', 42, prepare_recording=True)
                else:
                    result = pause.request('freeze', 42, prepare_recording=True)
                    self.assertEqual((result['sequence'], result['capture_paused'], result['audio_paused']), (expected, True, True))
                focus.assert_called_once_with(42)

    def test_capture_timeout_or_empty_output_cannot_reuse_previous_frame(self):
        for timeout in (False, True):
            with self.subTest(timeout=timeout), tempfile.TemporaryDirectory() as folder, \
                    patch.object(act, 'find_main_hwnd', return_value=7), \
                    patch.object(act.subprocess, 'run', return_value=MagicMock(returncode=0, stderr='')) as run:
                if timeout:
                    run.side_effect = act.subprocess.TimeoutExpired('ffmpeg', 8)
                path = Path(folder)/'current.jpg'
                path.write_bytes(b'previous frame')
                shot, error = act.capture_shot('ffmpeg', 42, path)
                self.assertIsNone(shot)
                self.assertTrue(error)
                self.assertEqual(path.read_bytes(), b'previous frame')
                self.assertEqual(run.call_args.kwargs['timeout'], 8)


class TerrainPaceGuardTests(unittest.TestCase):
    def test_checkpoint_recording_resume_keeps_first_interval_bounded(self):
        import quota_checkpoint as quota
        for protocol in (1, 2):
            held = dict(action="freeze", capture_paused=True, checkpoint_locked=False)
            moving = dict(action="continue", capture_paused=False, checkpoint_locked=False)
            with self.subTest(protocol=protocol), tempfile.TemporaryDirectory() as tmp, \
                    patch.object(quota, "recording_protocol", return_value=protocol), \
                    patch.object(quota, "request", return_value=held if protocol==2 else moving) as release, \
                    patch.object(quota, "freeze_recording", return_value=held) as freeze:
                path = Path(tmp)/"log"
                self.assertTrue(quota.resume_recording(42, path)["capture_paused"])
                release.assert_called_once_with("unlock_held" if protocol==2 else "continue", 42)
                self.assertEqual(freeze.call_count, int(protocol==1))
                self.assertEqual([json.loads(x)["action"] for x in path.read_text().splitlines()],
                                 [] if protocol==2 else ["resume", "freeze"])

    def test_slow_navigation_freezes_while_driver_is_still_running(self):
        from threading import Event
        from time import monotonic
        frozen = Event()
        started = monotonic()
        def event(action):
            now = monotonic() - started
            return dict(action=action, pid=42, game_time=now, dsp_time=now, ms=round(now*1000),
                        audio_paused=action=="freeze", capture_paused=action=="freeze")
        def freeze(pid):
            entry = event("freeze")
            frozen.set()
            return entry
        def move():
            self.assertTrue(frozen.wait(3), "The action must freeze before navigation returns")
            return 0, "route active", ""
        runner = MagicMock()
        runner.run.side_effect = move
        with tempfile.TemporaryDirectory() as tmp, patch.object(act, "parse_inprocess_action", return_value=runner), \
                patch.object(act.capture_pause, "current_process", return_value=(42,0)), \
                patch.object(act.capture_pause, "recording_protocol", return_value=1), \
                patch.object(act.capture_pause, "request", side_effect=lambda action,pid: event(action)), \
                patch.object(act.known_bodies, "look_at_footing", return_value={"state": "older"}), \
                patch("revisit_memory.after_hold", return_value=None), \
                patch.object(act.capture_pause, "freeze_recording", side_effect=freeze) as stop:
            log = Path(tmp)/"log"
            rc, result = act.execute_interval(take="test", log_path=log, ffmpeg="", shot_path=None, visited_path=None,
                                              audio_ear=False, hold_sec=0, resolved_cmd=["point.py"])
            self.assertEqual(rc, 0)
            self.assertTrue(result["step_limited"])
            self.assertLessEqual(result["wall_dur"], 1.5)
            self.assertEqual([json.loads(x)["action"] for x in log.read_text().splitlines()], ["resume","freeze"])
            stop.assert_called_once()
            runner.close.assert_called_once()

    def test_long_reading_is_split_and_keeps_full_duration(self):
        with patch.object(act, "_one_interval", side_effect=lambda **kw: (0, dict(
                dsp_dur=kw["hold_sec"], wall_dur=kw["hold_sec"], cmd_dur=kw["hold_sec"], shot=None))) as step:
            rc, result = act._record_action(hold_sec=8.12, resolved_cmd=None, shot_path=None, audio_ear=False,
                                            visited_path=None)
        self.assertEqual(rc, 0)
        self.assertEqual(result["dsp_dur"], 8.12)
        self.assertGreater(step.call_count, 1)
        self.assertTrue(all(c.kwargs["hold_sec"] <= 1.1 for c in step.call_args_list))

    def test_reading_counts_recorded_time_across_freezes(self):
        def late_freeze(**kw):
            seconds = kw["hold_sec"]
            return 0, dict(dsp_dur=seconds+.05, wall_dur=seconds+.05, cmd_dur=seconds, shot=None)
        with patch.object(act, "_one_interval", side_effect=late_freeze) as step:
            for comment in (True, False):
                target = act.compute_reading_dwell_sec(34, comment)
                _, result = act._record_action(hold_sec=target, resolved_cmd=None, reading=True,
                                               shot_path=None, audio_ear=False, visited_path=None)
                self.assertAlmostEqual(result["dsp_dur"], target+.05, places=3)
                self.assertTrue(all(0 < c.kwargs["hold_sec"] <= 1.1 for c in step.call_args_list))

    def test_old_session_never_uses_unverified_open_stride(self):
        with tempfile.TemporaryDirectory() as tmp, patch.object(act.capture_pause, "recording_protocol", return_value=1), \
                patch.object(act.capture_pause, "current_process", return_value=(42,0)), \
                patch.object(act.capture_pause, "request") as request, self.assertRaisesRegex(RuntimeError, "大平地"):
            act.execute_interval(take="test", log_path=Path(tmp)/"log", ffmpeg="", shot_path=None, visited_path=None,
                                 audio_ear=False, hold_sec=0, resolved_cmd=["input.exe"], open_terrain=True)
        request.assert_not_called()

    def check_run(self, command, *, open_terrain=False, error=None, hold=0):
        flags = ["--open-terrain"] if open_terrain else []
        if hold:
            flags.extend(["--hold", str(hold)])
        argv = ["act.py", "run", "--take", "test", *flags, "--", *command.split()]
        with self.subTest(argv=argv), patch.object(sys, "argv", argv), \
                redirect_stdout(io.StringIO()), redirect_stderr(io.StringIO()) as err, \
                patch.object(act, "execute_interval", return_value=(0, {"ok": True})) as execute:
            rc = act.main()
            if error is None:
                self.assertEqual(rc, 0)
                execute.assert_called_once()
                self.assertEqual(err.getvalue(), "")
            else:
                self.assertEqual(rc, 2)
                execute.assert_not_called()
                payload = json.loads(err.getvalue())
                self.assertIs(payload["ok"], False)
                self.assertIn(error, payload["error"])

    def test_estimate_input_exe_sec(self):
        for command, seconds in [
            ("input.exe move W 1200 60 0", 1.2),
            ("input.exe move W 1200 0 0 wait 150 aim - 500 80 0", 1.85),
            ("input.exe button left", 0.095),
            ("input.exe click right", 0.095),
            ("input.exe click right move W 600 15 0 click middle", 0.790),
            ("input.exe click .5 .5", 0.135),
            ("python.exe input.exe wait 250", 0.25),
            ("signalscope.py sweep", None),
            ("input.exe move W 1200 60", None),
            ("input.exe wait invalid", None),
            ("input.exe wait 100 unknown", None),
        ]:
            with self.subTest(command=command):
                self.assertEqual(act.estimate_input_exe_sec(command.split()), seconds)

    def test_hold_button_budget_and_interaction(self):
        self.check_run("input.exe click right")
        self.check_run("input.exe click right move W 1450 80 0")
        hold = "input.exe hold-button right 1000"
        self.assertEqual(act.estimate_input_exe_sec(hold.split()), 1.0)
        self.assertFalse(act.is_locomotion_command(hold.split()))
        self.check_run(hold, hold=.2)
        self.check_run("input.exe hold-button right 1600")
        self.assertEqual(act.estimate_input_exe_sec("input.exe hold-button middle 50 button left".split()), .145)
        self.assertEqual(act.estimate_input_exe_sec("input.exe hold-button left 5000".split()), 5.)
        self.check_run(hold + " move W 300 -150 0")
        for args in ("other 300", "left 49", "left 5001", "right", "right invalid"):
            command = "input.exe hold-button " + args
            self.assertIsNone(act.estimate_input_exe_sec(command.split()))
            self.check_run(command, error="50～5000")

    def test_native_hold_button_rejects_invalid_args_before_game_lookup(self):
        for args, message in [
            ([], "Expected an input command"), (["hold-button", "left"], "Expected hold-button"),
            (["hold-button", "other", "1000"], "Expected left, right or middle"),
            (["hold-button", "left", "49"], "Expected 50 to 5000 ms"),
            (["hold-button", "middle", "5001"], "Expected 50 to 5000 ms"),
        ]:
            with self.subTest(args=args):
                proc = subprocess.run([str(act.ROOT / "input.exe"), *args], capture_output=True,
                                      encoding="utf-8", timeout=5, creationflags=subprocess.CREATE_NO_WINDOW)
                self.assertNotEqual(proc.returncode, 0)
                self.assertIn(message, proc.stderr)

    def test_free_walk_and_jet_sequences(self):
        for command in ("input.exe move W 2900 -50 -380", "input.exe move W 2800 0 0",
                        "input.exe move W 1300 -95 80", "input.exe move W 9000 0 0",
                        "input.exe move W+SP 220 0 0 move W+SHIFT 2200 90 10",
                        "flow.py ahead 15 log"):
            for flag in (False, True):
                self.check_run(command, open_terrain=flag)

    def test_non_input_tools_unblocked(self):
        self.check_run("point.py ground .5 .6")
        self.check_run("signalscope.py sweep")


class MovementAfterTerrainNoticeTests(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.log = Path(folder.name) / "take.jsonl"
        lock = patch.object(act, "action_lock", lambda: act.capture_pause.file_lock(self.log.parent / "action.lock", 1))
        lock.start()
        self.addCleanup(lock.stop)
        self.clock = 20.0

    def cli(self, command):
        subcommand, *args = command.split()
        argv = ["act.py", subcommand, "--take", "test", "--log", str(self.log), *args]
        with patch.object(sys, "argv", argv), redirect_stdout(io.StringIO()) as out, redirect_stderr(io.StringIO()) as err:
            rc = act.main()
        return rc, json.loads(err.getvalue() or out.getvalue())

    def test_previous_take_edge_notice_never_vetoes_the_actor(self):
        act.append_pause_log(self.log, {"action":"freeze", "dsp_time":self.clock})
        self.log.with_name(self.log.name+".edge-guard.json").write_text(
            json.dumps({"armed":True, "dsp_end":self.clock, "horizontal_aim":0}))
        for cmd in ("run -- input.exe move W 2900 -50 -380",
                    "run -- input.exe move W+SP 220 0 0 move W+SHIFT 1500 0 0",
                    "run --allow-drop --open-terrain -- input.exe move W 1300 -95 80",
                    "run -- point.py jump .55 .60", "run -- flow.py ahead 15 log"):
            with self.subTest(cmd=cmd), patch.object(act, "execute_interval", return_value=(0,{"ok":True})) as run:
                self.assertEqual(self.cli(cmd)[0], 0)
                run.assert_called_once()

    def native_stop(self, reason):
        start = dict(action="resume", dsp_time=4., game_time=4., ms=4000, pid=42,
                     capture_paused=False, audio_paused=False)
        end = dict(start, action="freeze", dsp_time=4.6, game_time=4.6, ms=4600,
                   capture_paused=True, audio_paused=True, walking_stop=reason)
        with patch.object(act.capture_pause, "current_process", return_value=(42, 0)), \
                patch.object(act.capture_pause, "recording_protocol", return_value=6), \
                patch.object(act.capture_pause, "request", return_value=start) as resume, \
                patch.object(act.capture_pause, "freeze_recording", return_value=end), \
                patch.object(act.terrain_map, "capture_if_available", return_value={"ok": False, "state": "older_mod"}), \
                patch("picture_guard.StepCapture") as capture, patch.object(act.time, "sleep"), \
                patch.object(act, "capture_shot", return_value=("held.jpg", None)), \
                patch.object(act.known_bodies, "look_at_footing", return_value={"state": "older"}), \
                patch("revisit_memory.after_hold", return_value=None):
            capture.return_value.key = "offline"
            capture.return_value.finish.return_value = "offline"
            capture.return_value.review_ranges = []
            capture.return_value.adaptive = False
            rc, payload = self.cli("dwell --no-shot --no-motion --sec 3")
        resume.assert_called_once()
        self.assertEqual(rc, 0, payload)
        return payload

    def test_legacy_feedback_still_reports_what_the_old_game_detected(self):
        for code in (1, 2, 3):
            self.assertEqual(self.native_stop(code)["walking_stop_code"], code)


if __name__ == "__main__":
    unittest.main()
