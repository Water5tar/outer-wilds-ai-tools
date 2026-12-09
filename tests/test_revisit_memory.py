import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

from PIL import Image
import act
import field_guide
import revisit_memory


class RevisitMemoryTests(unittest.TestCase):
    def test_update_preserves_older_visual_evidence_and_lookup(self):
        with tempfile.TemporaryDirectory() as tmp:
            folder = Path(tmp)
            image = folder / "sample.jpg"
            Image.new("RGB", (100, 100)).save(image)
            with patch.multiple(field_guide, GUIDE_DIR=folder, IMAGES_DIR=folder/"images",
                                ENTRIES_PATH=folder/"entries.json"), patch.object(field_guide, "render_collage", return_value=[]):
                for cue in ["转角有盏灯", "沿左侧绕过", "沿左侧绕过", "从上方看过"]:
                    field_guide.add_entry(image, "石阶", "地标", "见过", cue, folder/"guide.jpg")
                entries = field_guide.load_entries()
                card, = field_guide.recall_cards(["灯", "石阶"], entries)
                self.assertEqual(card["cue"], "从上方看过")
                self.assertEqual(card["earlier_cues"], ["转角有盏灯", "沿左侧绕过"])
                self.assertTrue(Path(card["image"]).is_file())
                self.assertEqual(field_guide.recall_cards(["无对应记录"], entries), [])

    def test_recording_returns_memory_after_first_hold_and_landing(self):
        with tempfile.TemporaryDirectory() as tmp:
            folder = Path(tmp)
            (folder/"本局推理笔记.md").write_text("- **重访索引** 小码头\n", encoding="utf-8")
            entries = [dict(name="小码头", cue="之前从有灯的一侧上岸", status="走过", image="dock.jpg")]
            states = ["transit", "transit", "air", "ground", "air", "ground", "transit", "unknown", "unknown", "ground"]
            with patch.object(act, "ROOT", folder), patch.object(field_guide, "ROOT", folder), \
                    patch.object(field_guide, "load_entries", return_value=entries), \
                    patch.object(revisit_memory, "travel_state", side_effect=states), \
                    patch.object(act, "_record_action", side_effect=lambda **kw: (0, {"capture_paused": True, "pid": 10})):
                output = [act.execute_interval(log_path=folder/"take.jsonl")[1].get("revisit_memory") for _ in states]
            self.assertEqual([value["event"] if value else None for value in output],
                             ["接段", None, None, "离船或出水后落脚", None, None, None,
                              "地面状态暂不可用", None, "离船或出水后落脚"])
            self.assertEqual(output[3]["route_cards"][0]["cue"], entries[0]["cue"])

    def test_arrival_on_another_planet_without_boarding(self):
        with tempfile.TemporaryDirectory() as tmp:
            folder = Path(tmp)
            (folder/"本局推理笔记.md").write_text("- **重访索引** 旧营地", encoding="utf-8")
            log = folder/"take.jsonl"
            card = dict(name="旧营地", cue="烟和树", status="去过", image="camp.jpg")
            with patch.object(field_guide,"ROOT",folder), patch.object(field_guide,"load_entries",return_value=[card]), patch.object(
                    revisit_memory,"travel_state",side_effect=["ground","air","ground","ground","air","ground"]):
                results = [revisit_memory.after_hold(log, 10, frame) for frame in ("A",None,"A","A","B","B")]
            self.assertEqual([r["event"] if r else None for r in results],["接段",None,None,None,None,"换星后落脚"])
            self.assertEqual(results[-1]["route_cards"][0]["name"],"旧营地")

    def test_action_receipt_places_navigation_first_and_retains_compact_view(self):
        surface = dict(lat=53.235, lon=66.053, yaw=257.67, direction="W", planet="archive", facing="view")
        result = {"capture_paused": True, "pid": 123}
        with patch.object(act, "_record_action", return_value=(0, result)), patch("visited_space.compass", return_value=surface), patch(
                "interactables.unseen_hint", return_value=None), patch.object(act.known_bodies, "look_at_footing", return_value={"state":"unknown"}), patch(
                "revisit_memory.after_hold", return_value=None) as recall:
            _, payload = act.execute_interval(lock_held=True, log_path=Path("offline.jsonl"))
        self.assertEqual(next(iter(payload)), "方位")
        self.assertIn("向南左转 78°",payload["方位"])
        self.assertIn("面向西",payload["observation"]["compass"]["读数"])
        self.assertNotIn("planet",payload["observation"]["compass"])
        recall.assert_called_once_with(Path("offline.jsonl"), 123, "archive")

    def test_legacy_hud_does_not_infer_a_landing(self):
        with patch.object(known := revisit_memory.known_bodies, "open_running_bridge"), \
                patch.object(known, "request", return_value={"status": "ok", "origin": "player"}):
            self.assertEqual(revisit_memory.travel_state(), "unknown")
