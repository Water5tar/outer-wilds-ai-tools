"""Keep the narrow review snapshot explicit about its external production hooks."""
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import act


class ReviewBoundaryTests(unittest.TestCase):
    def test_missing_recorder_stops_before_thaw(self):
        with tempfile.TemporaryDirectory() as tmp, \
                patch.object(act.capture_pause, "current_process", return_value=(42, 0)), \
                patch.object(act.capture_pause, "request") as request, \
                patch.dict("sys.modules", {"picture_guard": None}):
            with self.assertRaisesRegex(RuntimeError, "录屏验画"):
                act._one_interval(take="demo", log_path=Path(tmp)/"steps", ffmpeg="ffmpeg",
                                  shot_path=None, visited_path=None, audio_ear=False,
                                  hold_sec=0, resolved_cmd=None, verify_picture=True)
            request.assert_not_called()

    def test_missing_audio_service_does_not_launch_a_process(self):
        with tempfile.TemporaryDirectory() as tmp, patch.object(act.subprocess, "run") as spawn:
            result = act.run_frozen_helper(["python", str(Path(tmp)/"audio_ear.py"), "listen"])
            self.assertEqual(result["status"], "unavailable")
            spawn.assert_not_called()
