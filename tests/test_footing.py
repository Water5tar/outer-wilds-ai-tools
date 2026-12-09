import contextlib
import os
from pathlib import Path
import shutil
import struct
import subprocess
import tempfile
import unittest
from unittest.mock import patch

import act
import known_bodies as known


class FootingTests(unittest.TestCase):
    def test_movement_receipts_use_raw_boundaries_and_equipment(self):
        for g, suited, pack, mode, words in [
                (0.,True,True,'low','0.0×'), (.6,True,True,'low','可连续走'), (.85,True,True,'low','可连续走'),
                (.851,True,True,'normal','可连续走'), (1.,True,True,'normal','可连续走'),
                (1.449,True,True,'normal','可连续走'), (1.45,True,True,'high','下落加速快'),
                (2.,True,True,'high','留意减速距离'), (.6,False,False,'normal','未穿宇航服'),
                (.6,True,False,'normal','背包暂时不可用'), (2.,False,False,'high','下落加速快'),
                (None,True,True,'unknown','读数不足'), (float('nan'),True,True,'unknown','读数不足')]:
            with self.subTest(g=g,suited=suited,pack=pack):
                movement = known.movement_reading(dict(grounded=True,gravity_x=g,suited=suited,jetpack=pack))
                self.assertEqual(movement['mode'], mode)
                record = {'capture_paused':True,'pid':42}
                with patch.object(act, '_record_action', return_value=(0,record)), \
                        patch.object(known, 'look_at_footing',return_value={'state':'inactive','movement':movement}), \
                        patch('visited_space.compass',return_value={}), patch('interactables.unseen_hint',return_value=None), \
                        patch('revisit_memory.after_hold',return_value=None):
                    _, result = act.execute_interval(lock_held=True,log_path=Path('offline'))
                self.assertIn(words,result['移动模式'])
                self.assertEqual(result['移动模式'],result['observation']['移动模式'])

    def test_old_ground_and_air_readings_do_not_unlock_an_edge(self):
        page = bytearray(4096)
        struct.pack_into('<ii',page,244,known.FOOTING_VERSION,42)
        xyz = dict(x=0,y=-7.2,z=0)
        air = dict(state='surface',velocity=xyz,freeAcceleration=xyz,normal=xyz,approach=0,clearance=2)
        with patch.object(known,'open_running_bridge',side_effect=lambda:contextlib.nullcontext(page)), \
                patch('capture_pause.file_lock',side_effect=lambda *args:contextlib.nullcontext()):
            for other, expected in [(dict(grounded=True,in_water=False,inside_ship=False),True),
                                    (dict(grounded=True,in_water=True,inside_ship=False),False)]:
                with patch.object(known,'request',side_effect=[{'status':'ok','footing':{'state':'inactive'}},
                                                               {'status':'ok',**other}]):
                    movement=known.look_at_footing(42, landing=True).get('movement')
                    self.assertEqual(bool(movement),expected)
                    if movement:
                        self.assertEqual(movement['mode'],'unknown')
            with patch.object(known,'request',return_value={'status':'ok','air':air}):
                result=known.look_at_footing(42, landing=True)
                self.assertNotIn('movement',result)
                self.assertIn('0.60×',result['air_motion']['相对表面加速度'])

    def test_local_geometry(self):
        # Run the production survey against controlled ground, gravity and obstructions.
        root = Path(__file__).resolve().parent
        compiler = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"
        vectors = (Path(os.environ["OW_GAME_DIR"]) / "OuterWilds_Data/Managed" / "UnityEngine.CoreModule.dll")
        with tempfile.TemporaryDirectory() as folder:
            exe = Path(folder) / "SurveyFixture.exe"
            shutil.copy2(vectors, exe.parent)
            subprocess.run([str(compiler), "/nologo", "/out:"+str(exe), "/reference:"+str(vectors),
                            str(root/"FootingSurvey.cs"), str(root/"test-fixtures"/"FootingFixture.cs")], check=True)
            subprocess.run([str(exe)], check=True, timeout=15)

    def test_bridge_compatibility_and_compact_report(self):
        page = bytearray(4096)
        raw = {"state":"surface", "front":dict(walk_m=1.,field_m=1.25,end="sample",field=1,floor=1,room=-1),
               "left":dict(walk_m=0.,field_m=0.,end="unseen"), "right":dict(walk_m=3.,field_m=3.,end="limit")}
        with patch.object(known, "open_running_bridge", side_effect=lambda: contextlib.nullcontext(page)), \
             patch("capture_pause.file_lock", side_effect=lambda *args: contextlib.nullcontext()), \
             patch.object(known, "request", return_value={"status":"ok","footing":raw}) as ask:
            self.assertEqual(known.look_at_footing(45)["state"], "older")
            struct.pack_into("<ii", page, 244, known.FOOTING_VERSION, 46)
            self.assertEqual(known.look_at_footing(45)["state"], "unavailable")
            ask.assert_not_called()
            record = {"capture_paused": True, "pid": 46, "observation":{"signals":["原信号"],"new":False}}
            with patch.object(act, "_record_action", return_value=(0,record)), \
                 patch("revisit_memory.after_hold", return_value=None), patch.object(act, "run_frozen_helper") as ear:
                _, result = act.execute_interval(take="test",log_path=Path("offline"),audio_ear=False)
            ask.assert_called_once()
            self.assertEqual(ask.call_args.args[1], "footing")
            seen = result["observation"]["footing"]
            self.assertIn("1.25 米",seen["前"])
            self.assertIn("身体被挡",seen["前"])
            self.assertIn("看不清",seen["左"])
            self.assertIn("至少 3 米",seen["右"])
            self.assertEqual(result["observation"]["signals"], ["原信号"])
            ear.assert_not_called()

    def test_no_reading_does_not_create_an_alert_or_cancel_a_jump(self):
        for state in ("inactive","older","unavailable"):
            record = {"capture_paused": True, "pid": 42}
            jump = ["input.exe","move","W+SP","450","0","0"]
            with patch.object(act, "_record_action", return_value=(0,record)) as move, \
                 patch.object(known,"look_at_footing",return_value={"state":state}), \
                 patch("revisit_memory.after_hold", return_value=None), \
                 patch("capture_pause.file_lock",return_value=contextlib.nullcontext()):
                rc, result = act.execute_interval(take="test",log_path=Path("offline"),resolved_cmd=jump)
            self.assertEqual(move.call_args.kwargs["resolved_cmd"],jump)
            self.assertEqual(rc,0)
            self.assertNotIn("observation",result)
