import os
import shutil
from pathlib import Path
import struct
import subprocess
import tempfile
import unittest
from unittest.mock import Mock, patch

import act
import jump_recording as jump


class JumpRecordingTests(unittest.TestCase):
    def test_mod_preserves_charge_direction_and_boost(self):
        root = Path(__file__).resolve().parent
        compiler = Path(os.environ["WINDIR"])/"Microsoft.NET/Framework64/v4.0.30319/csc.exe"
        vectors = (Path(os.environ["OW_GAME_DIR"]) / "OuterWilds_Data/Managed" / "UnityEngine.CoreModule.dll")
        with tempfile.TemporaryDirectory() as tmp:
            exe = Path(tmp)/"hold.exe"
            shutil.copy2(vectors, exe.parent)
            subprocess.run([str(compiler), "/nologo", "/out:"+str(exe), "/reference:"+str(vectors),
                            str(root/"DirectedJump.cs"), str(root/"test-fixtures"/"JumpHoldFixture.cs")], check=True)
            subprocess.run([str(exe)], check=True, timeout=5)

    def test_keyboard_keys_across_frozen_frames(self):
        root = Path(__file__).resolve().parent
        compiler = Path(os.environ["WINDIR"])/"Microsoft.NET/Framework64/v4.0.30319/csc.exe"
        with tempfile.TemporaryDirectory() as tmp:
            exe = Path(tmp)/"stroke.exe"
            subprocess.run([str(compiler), "/nologo", "/unsafe", "/main:JumpStrokeFixture",
                            "/out:"+str(exe), str(root/"input.cs"),
                            str(root/"test-fixtures"/"JumpStrokeFixture.cs")], check=True)
            subprocess.run([str(exe)], check=True, timeout=5)

    def record(self, version, interval, x=.5):
        with patch.object(act.capture_pause, "recording_protocol", return_value=version), \
             patch.object(act.capture_pause, "current_process", return_value=(112, 0)), \
             patch.object(act, "_one_interval", side_effect=interval):
            return act._record_action(resolved_cmd=["point.py","jump",str(x),".4"], hold_sec=0,
                                      take="test", verify_picture=True)

    def test_same_target_resumes_until_touchdown(self):
        phases=[]
        def interval(jump_runner, verify_picture, open_terrain, **kw):
            self.assertTrue(verify_picture)
            self.assertFalse(open_terrain)
            phases.append((id(jump_runner), jump_runner.continuation))
            reading = {"继续本跳":True} if len(phases)<3 else {"当前着地":True}
            return 0, dict(dsp_dur=1.1, wall_dur=1.14, landing_reading=reading)
        rc, result=self.record(6,interval,x=.2)
        self.assertEqual((rc,result["dsp_dur"],result["intervals"]),(0,3.3,3))
        self.assertEqual([v for _,v in phases],[False,True,True])
        self.assertEqual(len({i for i,_ in phases}),1)

    def test_continuation_keeps_original_mailbox_request(self):
        import io
        point=act.InProcessPoint("jump",6,.53,.43,0,0)
        point.sequence, point.continuation = 42, True
        page=bytearray(80)
        struct.pack_into("<q",page,0,42)
        struct.pack_into("<5i",page,24,0,3,0,0,0)
        struct.pack_into("<q",page,48,42)
        struct.pack_into("<fffiif",page,56,.4,0,.5,7,0,.5)
        point._channel, point._log_file = page, io.StringIO()
        original = bytes(page)
        self.assertEqual(point.run()[0],0)
        self.assertEqual(bytes(page),original)
        self.assertTrue(point.landing_reading["当前着地"])
        self.assertNotIn("继续本跳",point.landing_reading)

    def test_current_process_stops_on_water_or_picture_failure(self):
        for failure in (False, True):
            with self.subTest(failure=failure), patch.object(jump,"KeyboardJump") as cls:
                helper = cls.return_value
                helper.child.poll.return_value=None
                helper.contact.side_effect=[None,"这次跳跃已入水。"]
                calls=[]
                def interval(jump_runner, **kw):
                    calls.append(jump_runner)
                    self.assertTrue(kw["verify_picture"])
                    result=dict(dsp_dur=.8,wall_dur=.84)
                    if len(calls)==1:
                        self.assertEqual(jump_runner.action,"assess")
                        result["landing_reading"]={"当前着地":True,"距所选落点_水平米":13.62}
                    elif failure:
                        raise RuntimeError("picture failed")
                    return 0, result
                if failure:
                    with self.assertRaisesRegex(RuntimeError,"picture failed"):
                        self.record(5,interval)
                    self.assertEqual(len(calls),2)
                else:
                    rc,result=self.record(5,interval)
                    self.assertEqual((rc,len(calls),result["landing_reading"]["提示"]),(0,3,"这次跳跃已入水。"))
                helper.release.assert_called_once_with()

    def test_legacy_free_jump_only_after_grounded_target_rejection(self):
        import point
        import capture_pause
        import subprocess
        page=bytearray(80)
        with patch.object(capture_pause,"current_process",return_value=(7,0)), patch.object(point.subprocess,"run",
                  return_value=subprocess.CompletedProcess([],0,"READY\n","")) as driver:
            for issue in (1, 2):
                struct.pack_into("<i", page, 72, issue)
                self.assertIsNone(point.try_directional_jump("assess",5,page,.55,7))
                self.assertIsNone(point.try_directional_jump("jump",7,page,.55,7))
                self.assertIn("提示", point.try_directional_jump("jump",5,page,.55,7))
                keys=driver.call_args.args[0]
                self.assertGreater(int(keys[keys.index("aim")+3]),0)
                self.assertEqual(keys[-10:], ["move","W+SP","220","0","0","move","W+SHIFT","850","0","0"])
            struct.pack_into("<i",page,72,3)
            self.assertIsNone(point.try_directional_jump("jump",5,page,.55,7))
            self.assertEqual(driver.call_count,2)

    def test_unconfirmed_landing_and_review_stop_before_continuation(self):
        refused=Mock(return_value=(1,dict(dsp_dur=.12,wall_dur=.13,landing_reading={"提示":"未确认"})))
        self.assertEqual(self.record(5,refused)[0],1)
        refused.assert_called_once()
        stop=Mock(return_value=(1,dict(dsp_dur=1.6,wall_dur=1.7,landing_reading={"继续本跳":True})))
        self.assertEqual(self.record(6,stop)[0],1)
        stop.assert_called_once()
