"""Run the same decision code used at the stock autopilot entry."""
import os
import hashlib
import json
from pathlib import Path
import re
import struct
import subprocess
import tempfile
import unittest
from contextlib import nullcontext
from unittest.mock import patch

import act
import actor_frame
import flight

class FlightSafetyTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.TemporaryDirectory()
        cls.addClassCleanup(cls.tmp.cleanup)
        root = Path(__file__).parent.resolve()
        cls.exe = Path(cls.tmp.name) / 'RouteProbe.exe'
        csc = Path(os.environ['WINDIR']) / 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
        subprocess.run([str(csc), '/nologo', '/out:'+str(cls.exe),str(root/'FlightRules.cs'),
                        str(root/'test-fixtures/FlightRouteProbe.cs')], check=True)

    def verify(self, case):
        subprocess.run([str(self.exe),case],check=True)

    def test_high_liftoff_requires_clearance_and_vacuum(self):
        self.verify('height')
        self.assertEqual(act.pilot_command('liftoff'), ['input.exe','cockpit','liftoff'])
        self.assertGreater(act.estimate_input_exe_sec(act.pilot_command('liftoff')), 17)

    def test_turn_receipt_distinguishes_fast_drift_from_walking(self):
        from point import look_motion_note
        self.assertIn("eva brake", look_motion_note({"groundSurface":None, "lateralSpeed":15.05}))
        self.assertIsNone(look_motion_note({"groundSurface":"Stone", "lateralSpeed":6.1}))
        self.assertIsNone(look_motion_note({"groundSurface":None, "lateralSpeed":.3}))

    def test_low_altitude_and_map_block(self):
        self.verify('low')

    def test_cruise_first_clears_a_low_departure_across_the_limb(self):
        self.verify("departure")

    def test_rock_approach_distinguishes_stall_from_braking(self):
        self.verify("wedged")

    def test_cruise_reacts_to_first_clear_reading_and_confirms_only_once(self):
        root=Path(__file__).resolve().parent
        csc=Path(os.environ["WINDIR"])/"Microsoft.NET/Framework64/v4.0.30319/csc.exe"
        fixture=Path(self.tmp.name)/"StartCruise.exe"
        subprocess.run([csc,"/nologo","/unsafe","/main:CruiseStartFixture","/out:"+str(fixture),
                        root/"input.cs",root/"test-fixtures/CruiseStartFixture.cs"],check=True)
        subprocess.run([fixture],check=True,timeout=10)

    def test_planet_and_sun_occlude_segment(self):
        self.verify('blocked')

    def test_approach_warns_on_relative_closing_but_not_on_pad(self):
        self.verify('approach')

    def test_move_aside_and_align_releases_native_x(self):
        self.verify('clear')
        command = act.pilot_command('autopilot')
        self.assertEqual(command, ['input.exe','cockpit','cruise'])
        self.assertGreater(act.estimate_input_exe_sec(command), 9)
        self.assertIn(('cruise', []), list(act._input_steps(command)))


class SilentFlightTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.root = Path(__file__).resolve().parent
        tmp = tempfile.TemporaryDirectory()
        cls.addClassCleanup(tmp.cleanup)
        cls.folder = Path(tmp.name)
        candidate = os.environ.get('OW_SILENT_FLIGHT_DLL')
        cls.dll = Path(candidate).resolve() if candidate else cls.folder / 'CameraInput.dll'
        if not candidate:
            subprocess.run(['powershell.exe', '-NoProfile', '-ExecutionPolicy', 'Bypass',
                            '-File', cls.root / 'build-mod.ps1', '-CompileOnly', '-OutputDll', cls.dll], check=True)
        report = cls.folder / 'il.json'
        audit = cls.root / 'audit-movement.ps1'
        cls.audit_run = subprocess.run(['powershell.exe', '-NoProfile', '-ExecutionPolicy', 'Bypass',
                                        '-File', audit, '-AssemblyPath', cls.dll, '-ReportPath', report,
                                        '-CheckScreenOutput'], stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)
        cls.audit = json.loads(report.read_text('utf8'))

    def test_source_allows_only_the_frozen_picture(self):
        for path in sorted(self.root.glob('*.cs')):
            with self.subTest(file=path.name):
                source = path.read_text('utf-8-sig')
                self.assertNotRegex(source, r'DrawRouteWarning|warning(?:Style|Until|Message)\b|Flight assist:|\bGUILayout\w*\b|\bGUI\s*\.\s*(?:Box|Label)\b')
                if path.name == 'CapturePause.cs':
                    self.assertEqual(re.findall(r'\bGUI\s*\.\s*(\w+)', source),
                                     ['depth', 'color', 'depth', 'color', 'DrawTexture', 'color', 'depth'])
                    self.assertRegex(source, r'GUI\.DrawTexture\([^;]+?,\s*heldFrame\s*,')
                else:
                    self.assertNotRegex(source, r'\b(?:GUI|OnGUI)\b')

    def test_candidate_il_allows_only_the_frozen_picture(self):
        self.assertEqual(self.audit['sha256'].lower(), hashlib.sha256(self.dll.read_bytes()).hexdigest())
        self.assertEqual(self.audit['screenOutput']['forbidden'], [])
        self.assertEqual(self.audit['screenOutput']['heldFrameDrawCount'], 1)

    def test_candidate_il_only_registered_island_can_apply_force(self):
        island_source = self.root / 'IslandSeparation.cs'
        self.assertEqual(hashlib.sha256(island_source.read_bytes()).hexdigest(),
                         'd70b5dc88a40b2faf992b2b1347d25061adaadd84a3349136619fa56d03cb9b8')
        island = self.audit['islandSeparation']
        self.assertEqual((island['fixedBody'], island['yieldingBody']), ('StatueIsland_Body', 'BrambleIsland_Body'))
        self.assertEqual(island['actualILSha256'], island['expectedILSha256'])
        caller = 'System.Void LocalOuterWildsControl.IslandSeparation::FixedUpdate()'
        target = 'System.Void OWRigidbody::AddAcceleration(UnityEngine.Vector3)'
        self.assertEqual([(c['caller'], c['target']) for c in island['registeredCalls']], [(caller, target)])
        self.assertEqual(self.audit['assemblyPhysicsCallCount'], 1)
        self.assertNotIn(caller, self.audit['reachable'])
        self.assertEqual(self.audit['assemblyDirectWrites'], [])
        self.assertEqual(self.audit['forbiddenCalls'], [])
        self.assertEqual(self.audit_run.returncode, 0, self.audit_run.stderr)

    def test_compiled_receipts_reach_actor_after_route_clears(self):
        compiler = Path(os.environ['WINDIR']) / 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
        probe = self.folder / 'RouteReceiptFixture.exe'
        subprocess.run([compiler, '/nologo', '/out:' + str(probe),
                        self.root / 'test-fixtures/RouteReceiptFixture.cs'], check=True)
        managed = (Path(os.environ["OW_GAME_DIR"]) / "OuterWilds_Data/Managed")
        subprocess.run([probe, self.dll, managed, Path(os.environ["OWML_DIR"]), self.folder], check=True)
        messages = {1: '仍在近地层或大气中，先继续向上拉升。当前安全余量约 123 米。',
                    2: '下方有星体挡路，先手动绕开，再从驾驶舱复查航线。',
                    3: '下方有太阳挡路，先手动绕开，再从驾驶舱复查航线。'}
        for reason, message in messages.items():
            for age in (0, 3000):
                with self.subTest(reason=reason, age=age):
                    page = (self.folder / f'{reason}-{age}.bin').read_bytes()
                    size, = struct.unpack_from('<i', page, 72)  # input.exe reads the current route here.
                    current = message if age == 0 else '到锁定目标的航线净空，可以启动巡航。'
                    self.assertEqual(page[76:76 + size].decode('utf8'), current)
                    self.assertEqual(struct.unpack_from('<i', page, 48)[0], reason if age == 0 else 0)
                    stamp, = struct.unpack_from('<q', page, 304)
                    with patch.object(flight.mmap, 'mmap', return_value=nullcontext(page)) as opened:
                        self.assertEqual(flight.route_warning(42, stamp), message)
                        opened.assert_called_with(-1, 576, tagname=r'Local\CodexOuterWildsRoute')
                        self.assertIsNone(flight.route_warning(42, stamp + 1))
                        self.assertIsNone(flight.route_warning(43, stamp))
                        start = dict(ms=stamp, dsp_time=1., game_time=1., pid=42,
                                     audio_paused=False, capture_paused=False)
                        end = dict(start, action='freeze', ms=stamp+50, dsp_time=1.05, game_time=1.05,
                                   audio_paused=True, capture_paused=True)
                        with patch.object(act.capture_pause, 'current_process', return_value=(42, 0)), \
                                patch.object(act.capture_pause, 'recording_protocol', return_value=5), \
                                patch.object(act.capture_pause, 'request', return_value=start), \
                                patch.object(act.capture_pause, 'freeze_recording', return_value=end):
                            rc, result = act._one_interval(take='fixture', log_path=self.folder/f'{reason}-{age}.log',
                                ffmpeg='', shot_path=None, visited_path=None, audio_ear=False, hold_sec=0, resolved_cmd=None)
                        self.assertEqual(rc, 0, result)
                        self.assertIn(message, result['observation']['signals'])
                        self.assertIn(message, actor_frame.feedback(result)['提示'])

