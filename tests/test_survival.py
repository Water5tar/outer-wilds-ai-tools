import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest
from unittest.mock import patch

import act
import actor_frame
import survival


class SurvivalTests(unittest.TestCase):
    def test_falling_actions_complete_the_requested_input_and_recorded_audio(self):
        from contextlib import ExitStack, nullcontext
        from unittest.mock import MagicMock
        import airborne_step as air
        import mmap
        import struct
        import threading
        import time
        import uuid

        # Use the EP06-b2 failing commands and old DLL protocol. The isolated
        # game clock starts late; a native short_step while falling stops instantly.
        cases = ((1.4, None, False, 8), (.45, 'SHIFT', False, 8), (.45, 'SHIFT', True, 8),
                 (3., 'scan', True, 8), (3., 'scan', True, 11),
                 (2.9, 'W', True, 8), (2.8, 'W', True, 12), (1.3, 'W', False, 8),
                 (2.9, 'W', True, 12), (2.1, 'W+SHIFT', False, 12))
        for requested, key, grounded, protocol in cases:
            with self.subTest(seconds=requested, ground=grounded, protocol=protocol), tempfile.TemporaryDirectory() as tmp, ExitStack() as ctx:
                root = Path(tmp)
                prefix = 'Local'+chr(92)+'ManualStepTest'+uuid.uuid4().hex
                for name in ('airborne_step.py', 'capture_pause.py'):
                    data = (Path(__file__).parent/name).read_text(encoding='utf-8')
                    (root/name).write_text(data.replace('Local'+chr(92)+'CodexOuterWilds',prefix),encoding='utf-8')
                ctx.enter_context(patch.object(air,'__file__',str(root/'airborne_step.py')))
                def page(suffix, size):
                    return ctx.enter_context(mmap.mmap(-1,size,tagname=prefix+suffix))
                bridge, suit, marks = page('CapturePause',64), page('Survival',4096), page('StepPictures',24+512*12)
                pid, stamp = 28344, 436.88533333333334 if key is None else 436.896
                struct.pack_into('<i',bridge,12,protocol)
                struct.pack_into('<qqfidfiii',bridge,16,0,1000,0.,1,stamp,304.,1,pid,0)
                stop = threading.Event()
                ops = []
                spans = []
                key_done = threading.Event()
                live = dict(dead=False, reason=air.MOTION_STOPS[1], scout=dict(grounded=grounded))
                def service():
                    last, started, held, dsp = 0, 0., True, stamp
                    while not stop.wait(.002):
                        seq, op = struct.unpack_from('<qi',bridge)
                        if seq==last or seq%2:
                            continue
                        last=seq
                        ops.append(op)
                        now=time.monotonic()
                        if not held:
                            # Simulate a 48 kHz mixer delivering 512 samples per block.
                            dsp = stamp + int(max(0.,now-started-.045)*.9*48000/512)*512/48000
                        if op in (2,13):
                            started, held = now, False
                        elif op==6:
                            spans.append((dsp-stamp, key_done.is_set()))
                            held = True
                        elif op==5:
                            held = True
                            struct.pack_into('<qqi', marks, 0, seq, 0, 0)
                            blob=json.dumps(live).encode('utf-8')
                            struct.pack_into('<qi',suit,32,seq,len(blob))
                            suit[48:48+len(blob)] = blob
                        elapsed = now-started if started else 0.
                        # The simulated process keeps the same identity throughout
                        # a case. Publish timing without clearing its live PID slot.
                        struct.pack_into('<qfidfi',bridge,24,1000+round(elapsed*1000),float(not held),
                                         int(held),dsp,304.+dsp-stamp,int(held))
                        struct.pack_into('<q',bridge,16,seq)
                thread=threading.Thread(target=service,daemon=True)
                thread.start()
                ctx.enter_context(patch.object(act,'ROOT',root))
                ctx.enter_context(patch.object(act.capture_pause,'current_process',return_value=(pid,0)))
                ctx.enter_context(patch.object(act.capture_pause,'recording_protocol',return_value=protocol))
                status=dict(dsp_time=stamp, capture_paused=True, audio_paused=True, survival=live)
                ctl=ctx.enter_context(patch.object(act.capture_pause,'request',return_value=status))
                driver=MagicMock(returncode=0)
                def press():
                    time.sleep(requested)
                    key_done.set()
                    return '', ''
                driver.communicate.side_effect=press
                ctx.enter_context(patch.object(act,'ready_mouse_input',return_value=nullcontext(driver)))
                cam=ctx.enter_context(patch('picture_guard.StepCapture')).return_value
                cam.key,cam.adaptive,cam.review_ranges,cam.finish.return_value='frame',False,[],'continuous'
                log=root/'take-pause.jsonl'
                cmd=[str(root/'input.exe'),'move',key,str(round(requested*1000)),'0','60'] if key else None
                if key == 'scan':
                    cmd = [str(root/'signalscope.py'), 'scan', '--duration', '3']
                    def scan(*args, **kwargs):
                        self.assertEqual(struct.unpack_from('<i', bridge, 52)[0], 0)
                        time.sleep(requested)
                        key_done.set()
                        return dict(ok=True, scanned_deg=130., current_strength=.56, signal_level="中等")
                    ctx.enter_context(patch.object(act.signalscope, 'run_scan', side_effect=scan))
                try:
                    rc, result=act._record_action(take='take',log_path=log,ffmpeg='',shot_path=None,visited_path=None,
                        audio_ear=False,hold_sec=0 if key else requested,verify_picture=True,resolved_cmd=cmd,
                        open_terrain=(key=='W' and grounded), allow_drop=(key=='W' and not grounded))
                finally:
                    stop.set()
                    thread.join(2)
                self.assertEqual(rc,0,result)
                a,b = act.recording_notes.read_steps(log)
                self.assertEqual([op for op in ops if op], [13 if protocol >= 11 else 2,6,5])
                self.assertEqual(len(spans),1)
                minimum = 2.4 if key == 'scan' else requested
                self.assertGreaterEqual(spans[0][0]+1/48000,minimum)
                self.assertEqual(spans[0][1],bool(key))
                if key == 'scan':
                    self.assertEqual(act.actor_feedback.feedback(result)['信号镜']['实扫角度'],130.)
                elif key:
                    driver.stdin.write.assert_called_once_with('GO\n')
                ctl.assert_called_once_with('survival_status',pid,prepare_recording=True)
                self.assertGreaterEqual(b['dsp_time']-a['dsp_time']+1/48000,minimum)
                self.assertLess(b['dsp_time']-a['dsp_time'],requested+.15)
                self.assertTrue(b['audio_paused'] and b['capture_paused'])
                self.assertFalse(b['step_limited'])
                self.assertIsNone(b['survival']['reason'])
                cam.finish.assert_called_once_with(a,b)

    def test_manual_worker_preserves_external_hold_and_caller_cancellation(self):
        import airborne_step as air
        import threading
        done=threading.Event()
        done.set()
        for signal in (b'D', b'C'):
            with self.subTest(signal=signal), patch.object(air.capture_pause,'request',
                    side_effect=[dict(dsp_time=100.,capture_paused=False,audio_paused=False),
                                 dict(dsp_time=100.01,capture_paused=True)]) as request, \
                 patch.object(air.capture_pause,'freeze_recording',return_value=dict(action='freeze')) as freeze:
                receipts=[]
                air.run_pulse(7,.45,100.,receipts.append,done,lambda:signal)
                self.assertEqual(request.call_args_list[0].kwargs,{'expected_hold':100.})
                self.assertNotIn('short_step',[c.args[0] for c in request.call_args_list])
                self.assertTrue(receipts[-1]['step_limited'])
                self.assertIn('manual_error',receipts[-1])
                freeze.assert_called_once_with(7)

    def test_planetary_stop_uses_measured_native_input(self):
        import eva
        air = dict(state='surface', velocity=dict(x=2.5,y=-7.,z=5.),
                   freeAcceleration=dict(x=.58,y=-9.7,z=-.96), normal=dict(x=-.19,y=.14,z=-.97),
                   clearance=12.33, approach=6.28, thrust=6.)
        with patch.object(survival,'require_hold',return_value=7), \
             patch.object(act.capture_pause,'recording_protocol',return_value=8), \
             patch.object(eva,'inspect',return_value=air), \
             patch.object(act,'_one_interval',return_value=(0,{})) as record:
            _, out = survival.suit('stop',record,{},.25,2.)
            self.assertEqual(record.call_args.kwargs['resolved_cmd'][1:6], ['eva','7','move','SHIFT','250'])
            self.assertIn('提示',out['eva'])

    def test_physics_samples_hazards_without_changing_game_time(self):
        root = Path(__file__).resolve().parent
        script = r"""
$ErrorActionPreference = 'Stop'
& './build-mod.ps1' -CompileOnly -OutputDll $env:OW_TEST_DLL
[void][Reflection.Assembly]::LoadFrom((Join-Path $env:OWML_DIR 'Mono.Cecil.dll'))
$dll = [Mono.Cecil.AssemblyDefinition]::ReadAssembly($env:OW_TEST_DLL)
try {
    $type = $dll.MainModule.GetType('LocalOuterWildsControl.CapturePause')
    $suit = $dll.MainModule.GetType('LocalOuterWildsControl.SurvivalControl')
    $protocol = $type.Fields | Where-Object Name -eq 'RecordingFreezeProtocol'
    if ($protocol.Constant -lt 10) { throw 'Missing manual recording protocol' }
    $late = $type.Methods | Where-Object Name -eq 'LateUpdate'
    if ($late.Body.Instructions.Operand.Name -contains 'get_StepEvidence') {
        throw 'Physical observations still interrupt a manual recording'
    }
    $math = $dll.MainModule.GetType('LocalOuterWildsControl.SurvivalMath')
    if ($math.Methods.Name -contains 'TimeToImpact' -or $math.Methods.Name -contains 'SoftHatchLanding') {
        throw 'Old predictive stop remains in the compiled recording mod'
    }
    $initializer = $suit.Methods | Where-Object Name -eq '.cctor'
    $setting = @($initializer.Body.Instructions | Where-Object {
        $_.OpCode.Name -eq 'stsfld' -and $_.Operand.Name -eq 'IceAssistEnabled'
    })
    if ($setting.Count -ne 1 -or $setting[0].Previous.OpCode.Name -ne 'ldc.i4.0') {
        throw 'Freshly loaded DLL must start with ice assistance disabled'
    }
    function Get-Calls($method, $seen) {
        if (!$seen.Add($method.FullName)) { return }
        foreach ($ins in $method.Body.Instructions) {
            if ($ins.OpCode.Name -notin @('call','callvirt')) { continue }
            $target = $ins.Operand
            $target.DeclaringType.Name + '.' + $target.Name
            if ($target.DeclaringType.FullName -eq $type.FullName) {
                Get-Calls ($target.Resolve()) $seen
            }
        }
    }
    foreach ($phase in @('FixedUpdate','LateUpdate')) {
        $method = $type.Methods | Where-Object Name -eq $phase
        $calls = @(Get-Calls $method ([Collections.Generic.HashSet[string]]::new()))
        if ($calls -notcontains 'SurvivalControl.Sample') { throw "Missing hazard check in $phase" }
        if (($calls -contains 'Time.set_timeScale') -ne ($phase -eq 'LateUpdate')) {
            throw "Unsafe freeze timing in $phase"
        }
    }
} finally { $dll.Dispose() }
"""
        with tempfile.TemporaryDirectory() as tmp:
            subprocess.run(["powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass",
                            "-Command", script], cwd=root, check=True, timeout=70,
                           env={**os.environ, "OW_TEST_DLL": str(Path(tmp) / "capture.dll")})

    def test_native_vital_signs_and_requested_thrust(self):
        dll = (Path(os.environ["OW_GAME_DIR"]) / "OuterWilds_Data/Managed" / "UnityEngine.CoreModule.dll")
        root = Path(__file__).resolve().parent
        with tempfile.TemporaryDirectory() as tmp:
            exe = Path(tmp)/"verify.exe"
            shutil.copy2(dll, tmp)
            subprocess.run([str(Path(os.environ["WINDIR"])/"Microsoft.NET/Framework64/v4.0.30319/csc.exe"),
                            "/nologo", "/out:"+str(exe), "/reference:"+str(dll), str(root/"SurvivalMath.cs"),
                            str(root/"test-fixtures"/"SurvivalFixture.cs")],check=True)
            subprocess.run([str(exe)],check=True,timeout=5)

    def test_native_button_axis_and_composite_bindings(self):
        root = Path(__file__).resolve().parent
        with tempfile.TemporaryDirectory() as tmp:
            exe = Path(tmp)/"verify.exe"
            subprocess.run([str(Path(os.environ["WINDIR"])/"Microsoft.NET/Framework64/v4.0.30319/csc.exe"),
                            "/nologo","/out:"+str(exe),str(root/"ScoutBindings.cs"),
                            str(root/"test-fixtures"/"ScoutFixture.cs")],check=True)
            subprocess.run([str(exe)],check=True,timeout=5)

    def test_compact_receipt_preserves_failures(self):
        for rc, out, err in [(2,"","click 需要坐标"),(0,'{"ok": false, "error": "失败"}',""),
                             (0,"","按键失败"),(7,"","")]:
            code, report = act.command_result(rc, dict(cmd_stdout=out, cmd_stderr=err))
            self.assertNotEqual(code,0)
            self.assertEqual(report["error"], report["observation"]["error"])

    def test_early_stop_preserves_recorded_frame_and_next_see(self):
        from contextlib import ExitStack, nullcontext
        from types import SimpleNamespace
        import struct

        cap = act.capture_pause
        pid, seq = 28344, 9000
        start, end = 421.06666666666666, 421.088
        bridge, origin = bytearray(64), bytearray(32)
        struct.pack_into('<i', bridge, 12, 9)
        struct.pack_into('<qqfidfiii', bridge, 16, seq, 1021, 0., 1, end, 287.56, 2, pid, 0)
        struct.pack_into('<qqdff', origin, 0, seq, 1000, start, 287.53085, 1.)
        pages = {cap.CHANNEL: bridge, r'Local\CodexOuterWildsStepStart': origin}
        with patch.object(cap, 'file_lock', return_value=nullcontext()), \
             patch.object(cap.time, 'time_ns', return_value=seq), \
             patch.object(cap.mmap, 'mmap', side_effect=lambda *a, tagname, **kw: nullcontext(pages[tagname])):
            stopped = cap.request('short_step', pid)
            self.assertEqual(stopped['recorded_start']['dsp_time'], start)
            struct.pack_into('<q', origin, 0, seq - 2)
            self.assertNotIn('recorded_start', cap.request('short_step', pid))

        freeze = {k: v for k, v in stopped.items() if k != 'recorded_start'}
        freeze.update(action='freeze', survival={'reason': '按当前速度会在本步内撞上表面'})
        with tempfile.TemporaryDirectory() as folder, ExitStack() as ctx:
            root = Path(folder)
            ctx.enter_context(patch.object(act, 'ROOT', root))
            ctx.enter_context(patch.object(cap, 'current_process', return_value=(pid, 0)))
            ctx.enter_context(patch.object(cap, 'recording_protocol', return_value=9))
            ctl = ctx.enter_context(patch.object(cap, 'request', side_effect=[{'survival': {}}, stopped]))
            ctx.enter_context(patch.object(cap, 'freeze_recording', return_value=freeze))
            ctx.enter_context(patch.object(survival, 'native_step_mode', return_value=0))
            camera = ctx.enter_context(patch('picture_guard.StepCapture')).return_value
            keys = ctx.enter_context(patch.object(act.subprocess, 'run'))
            camera.key, camera.adaptive, camera.review_ranges = 'one-step', False, []
            camera.finish.return_value = 'primary'
            log = root/'test-pause.jsonl'
            rc, report = act._one_interval(take='test', log_path=log, ffmpeg='', shot_path=None,
                visited_path=None, audio_ear=False, verify_picture=True, hold_sec=0,
                resolved_cmd=['input.exe', 'move', 'SP', '400', '0', '-90'])
            self.assertNotEqual(rc, 0)
            self.assertTrue(report['stopped_at_start'])
            self.assertEqual(report['picture_verified'], 'primary')
            keys.assert_not_called()
            a, b = act.recording_notes.read_steps(log)
            self.assertEqual((a['action'], b['action']), ('resume', 'freeze'))
            self.assertEqual((a['picture_id'], b['picture_id']), ('one-step', 'one-step'))
            self.assertEqual((a['dsp_time'], b['dsp_time']), (start, end))
            self.assertEqual(round((end-start)*48000), 1024)
            camera.finish.assert_called_once_with(a, b)

            image = root/'view.jpg'
            image.write_bytes(b'one frozen frame')
            info = dict(pid=pid, stopped=False, pending=False, last=b, take_sec=.021, audio_path='test.wav')
            ctx.enter_context(patch.object(act, 'action_lock', return_value=nullcontext()))
            ctx.enter_context(patch.object(act.recording_notes, 'take_info', return_value=info))
            ctx.enter_context(patch.object(act.recording_notes.master_audio, 'request',
                                          return_value=dict(recording=True, path='test.wav')))
            ctx.enter_context(patch.object(act, 'capture_shot', return_value=(str(image), None)))
            ctx.enter_context(patch('visited_space.compass', return_value={}))
            finish = ctx.enter_context(patch.object(actor_frame, 'finish'))
            args = SimpleNamespace(take='test', view='现场', ffmpeg='', focus=None, goal=None, actor_frame=True)
            ctl.side_effect = [freeze, dict(freeze, dsp_time=end+1/48000)]
            act.see_frozen(args, log)
            self.assertEqual(finish.call_args.args[3], image.read_bytes())
            with self.assertRaisesRegex(ValueError, '冻结画面'):
                act.see_frozen(args, log)

    def test_retired_glide_never_thaws_or_sends_keys(self):
        from contextlib import redirect_stderr
        import io
        for action in ("forward", "left", "brake", "up"):
            with patch("sys.argv", ["act.py", "glide", action, "--take", "glide-test"]), \
                 patch.object(act, "configure_stdio"), patch.object(act.capture_pause, "request") as bridge, \
                 patch.object(act, "execute_interval") as run, redirect_stderr(io.StringIO()) as error:
                self.assertEqual(act.main(), 2)
                self.assertIn(survival.GLIDE_CLOSED, error.getvalue())
                bridge.assert_not_called()
                run.assert_not_called()

    def test_ice_movement_and_photo_brake_from_real_speed(self):
        import ice_drive
        for keys in ("W", "S", "-"):
            intent, seconds, child = ice_drive.plan(["input.exe", "move", keys, "450", "0", "0"])
            self.assertIsNone(child)
            self.assertEqual(seconds, .45)
            self.assertEqual(ice_drive.feedback(intent, [0., 0., 4.31], True), {"S"})
        photo = ["input.exe", "hold-button", "right", "180"]
        intent, _, child = ice_drive.plan(photo)
        self.assertEqual(child, photo)
        self.assertEqual(ice_drive.feedback(intent, [0., 0., .1], True), set())
        self.assertEqual(ice_drive.feedback(intent, [0., -1., 4.], False), {"SHIFT", "S"})
        self.assertIsNone(ice_drive.plan(["input.exe", "move", "SP", "450", "0", "0"]))
        self.assertIsNone(ice_drive.plan(["input.exe"]))

    def test_ice_brake_is_armed_before_release_and_keys_clear_on_error(self):
        import ice_drive
        drive = ice_drive.Drive(7, ({"W"}, .45, None), False)
        with patch.object(ice_drive.win32api, "keybd_event") as key, \
             patch.object(ice_drive.win32gui, "GetForegroundWindow", return_value=42), \
             patch.object(ice_drive.win32process, "GetWindowThreadProcessId", return_value=(1, 7)), \
             patch.object(ice_drive.capture_pause, "request", side_effect=RuntimeError("超时")):
            drive.arm(dict(velocity=[0., 0., 4.], scout=dict(grounded=True), iceControl=True))
            self.assertEqual(drive.down, {"S"})
            with self.assertRaisesRegex(RuntimeError, "超时"):
                drive.run()
            self.assertEqual(drive.down, set())
            self.assertEqual([call.args[2] for call in key.call_args_list], [8, 10])

    def test_walk_replays_two_recorded_sideways_swings_without_countersteering(self):
        import ice_drive
        for grounded in (True, False):
            for velocity in ([1.07313919, -.358804375, 1.17766845],
                             [-1.22751415, .165384173, .9171868]):
                for intent in ({"W"}, set(), {"A", "W"}, {"D"}):
                    keys = ice_drive.feedback(intent, velocity, grounded)
                    self.assertEqual(keys & {"A", "D"}, intent & {"A", "D"})
        old = dict(iceAssistVersion=1, iceControl=True, scout={"grounded": True})
        self.assertTrue(ice_drive.legacy_ground_walk(old, False, {"W"}))
        self.assertFalse(ice_drive.legacy_ground_walk(old, True, {"W"}))
        self.assertFalse(ice_drive.legacy_ground_walk(old, False, {"SHIFT", "W"}))
        self.assertFalse(ice_drive.legacy_ground_walk(dict(old, iceAssistVersion=2), False, {"W"}))
        self.assertFalse(ice_drive.legacy_ground_walk(dict(old, scout={"grounded":False}), False, {"W"}))
        look = ice_drive.Drive(7, (set(), .45, None), False, legacy_ground=True)
        self.assertEqual(look.movement_keys([1.45, 0., -1.18], True), set())
        self.assertEqual(look.movement_keys([-1.23, 0., 4.31], True), {"S"})

    def test_legacy_ground_stops_on_lost_footing_or_runaway_speed(self):
        import ice_drive
        for grounded, speed in ((True, 3.6), (False, 1.1)):
            drive = ice_drive.Drive(7, ({"W"}, .45, None), False, legacy_ground=True)
            live = dict(iceControl=True, scout=dict(grounded=grounded), velocity=[0.,0.,speed])
            with patch.object(ice_drive.win32gui, "GetForegroundWindow", return_value=42), \
                 patch.object(ice_drive.win32process, "GetWindowThreadProcessId", return_value=(1, 7)), \
                 patch.object(ice_drive.capture_pause, "request", return_value=dict(capture_paused=False, survival=live)), \
                 patch.object(ice_drive.capture_pause, "freeze_recording") as freeze, \
                 patch.object(ice_drive.win32api, "keybd_event") as key:
                drive.run()
                freeze.assert_called_once_with(7)
                key.assert_not_called()
                self.assertIsNotNone(drive.stop_reason)

    def test_ordinary_walk_selects_native_axes_and_does_not_inherit_manual_glide(self):
        from contextlib import ExitStack, nullcontext
        import ice_drive
        import known_bodies
        import struct
        old = dict(iceAssistVersion=1, iceControl=True, scout=dict(grounded=True),
                   velocity=[.0101137757, -.9861461, 3.523445])
        new = dict(old, iceAssistVersion=0, iceControl=False)
        for live, location, key, expected_mode in (
            (old, "ground", "W", 5), (old, "ground", "S", 5), (old, "ground", "SP", 5),
            (dict(old, iceControl=False), "ground", "W", 5), (old, "ship", "W", 0),
            (old, "water", "W", 5), (dict(old, scout={"grounded": False}), "air", "W", 5),
            (dict(old, iceAssistVersion=2), "ground", "W", 5), (new, "ground", "W", 0),
        ):
            with self.subTest(version=live["iceAssistVersion"]), tempfile.TemporaryDirectory() as td, ExitStack() as ctx:
                start = dict(ms=1000, dsp_time=1., game_time=1., pid=7, capture_paused=False, audio_paused=False)
                end = dict(start, action="freeze", ms=1120, dsp_time=1.12, game_time=1.12,
                           capture_paused=True, audio_paused=True, survival=dict(mode=expected_mode,velocity=live["velocity"]))
                box = bytearray(4096)
                struct.pack_into("<i", box, 248, 7)
                ctx.enter_context(patch.object(known_bodies, "open_running_bridge", return_value=nullcontext(box)))
                ctx.enter_context(patch.object(act.capture_pause, "file_lock", return_value=nullcontext()))
                ctx.enter_context(patch.object(known_bodies, "request", return_value=dict(
                    status="ok", inside_ship=location=="ship", in_water=location=="water")))
                ctx.enter_context(patch.object(act.capture_pause, "current_process", return_value=(7, 0)))
                ctx.enter_context(patch.object(act.capture_pause, "recording_protocol", return_value=8))
                control = ctx.enter_context(patch.object(act.capture_pause, "request", side_effect=[{"survival":live}, start]))
                ctx.enter_context(patch.object(act.capture_pause, "freeze_recording", return_value=end))
                arm = ctx.enter_context(patch.object(ice_drive.Drive, "arm"))
                driver = ctx.enter_context(patch.object(ice_drive.Drive, "run", return_value=(0, "", "")))
                native = ctx.enter_context(patch.object(act.subprocess, "run", return_value=subprocess.CompletedProcess([], 0, "", "")))
                command = ["input.exe", "move", key, "1450", "-46", "0"]
                rc, result = act._one_interval(take="test", log_path=Path(td)/"log", ffmpeg="",
                        shot_path=None, visited_path=None, audio_ear=False, hold_sec=0.,
                        resolved_cmd=command)
                self.assertEqual(rc, 0)
                self.assertEqual(control.call_args.kwargs["step"][0], expected_mode)
                arm.assert_not_called()
                driver.assert_not_called()
                self.assertEqual(native.call_args.args[0], command)
                self.assertNotIn("冰面控速", result["身上速度"])
                final = json.loads((Path(td)/"log").read_text(encoding="utf-8").splitlines()[-1])
                self.assertNotIn("ground_input", final)

    def test_legacy_scout_still_stops_when_support_is_lost(self):
        import threading
        with patch.object(survival.capture_pause, "request", return_value={
                "capture_paused":False, "survival":{"scout":{"grounded":False}}}), \
             patch.object(survival.capture_pause, "freeze_recording") as stop:
            self.assertEqual(survival.watch_scout_support(7, threading.Event()), "脚下已失去支撑")
            stop.assert_called_once_with(7)

    def test_scout_stale_monitor_or_marker_stops(self):
        base = dict(grounded=True, stable=True, equipped=True, launched=False, photoMode=False,
                    primary="<Mouse>/rightButton", photos=32, probe=10, anchored=False)
        for stale, marker in [(True, True), (False, False), (False, True)]:
            with tempfile.TemporaryDirectory() as tmp:
                # The native launcher briefly recoils after a stationary launch.
                states = [base, dict(base, launched=True, stable=False),
                          dict(base, launched=True, photos=32 if stale else 33, photoProbe=10,
                               photoDistance=3, distance=4 if marker else None, danger=True if marker else None)]
                def record(**kw):
                    self.assertEqual(kw['resolved_cmd'][1:3],['hold-button','right'])
                    return 0, dict(survival={"reason":survival.BEAT},shot=str(kw["shot_path"]),game_time=12)
                with patch.object(survival,'require_hold',return_value=7), patch.object(survival.capture_pause,'request',
                      side_effect=[dict(capture_paused=True,survival={"scout":s}) for s in states]):
                    code, result = survival.scout(record,{"log_path": Path(tmp)/"log"},8)
                self.assertEqual(code, int(stale or not marker))
                self.assertEqual(len(result["scout"]["沿途"]),int(not stale and marker))

    def test_suit_reference_and_failure_stop(self):
        controls = []
        def record(**kw):
            controls.append(kw["step_control"])
            reason = survival.BEAT if len(controls)==1 else "生命下降"
            return 0, dict(capture_paused=True,survival=dict(frame=22, reason=reason))
        with patch.object(survival,'require_hold',return_value=7):
            code, result = survival.suit("approach",record,{},3.,2.)
        self.assertEqual(len(controls),2)
        self.assertEqual(controls[-1][-1],22)
        self.assertEqual((code,result["error"]),(1,"生命下降"))

