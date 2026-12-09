import unittest
from pathlib import Path

import point
import mmap
import struct


class NaturalFootTests(unittest.TestCase):
    def test_interrupted_route_returns_control(self):
        with mmap.mmap(-1, 128) as channel:
            struct.pack_into("<fffii", channel, 56, 4, 2, 12, 2, 18)
            self.assertIn("自行跳过", str(point.approach_reading(channel, 7)))

    def test_dry_drop_only_requests_input_near_contact(self):
        source = Path(__file__).with_name("Approach.cs").read_text("utf8")
        drop = source.split("// A precise foot placement")[1].split("bool mayLift")[0]
        self.assertIn("sink< -5.6f", drop)
        self.assertIn("floorOffset+3f", drop)
        self.assertIn("approachJets=cushion?Vector3.up:Vector3.zero", drop)
        self.assertNotIn("-gravity", drop)

    def test_walking_gaze_and_footing_have_separate_turns(self):
        source = Path(__file__).with_name("Approach.cs").read_text("utf8")
        self.assertIn("bool inspect=near &&", source)
        self.assertNotIn("ApproachGeometry.PassSpeed", source)
        self.assertIn("WalkingAxes(travel,speed/5.6f,gaze,false)", source)

