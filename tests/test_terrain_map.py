import contextlib
import io
import json
import mmap
import os
from pathlib import Path
import re
import struct
import subprocess
import sys
import tempfile
import threading
import time
import unittest
from unittest.mock import patch

import act
import terrain_map as t


def blank():
    return t.Grid([t.Cell(t.UNSEEN, 0, 0)] * (t.COLS * t.ROWS), 50., True, "surface")


def put(grid, c, r, kind, cm=0):
    grid.cells[r*t.COLS+c] = t.Cell(kind, 3, cm)


def staircase():
    grid = blank()
    c, r = t.ORIGIN
    for i in range(-4, 6):
        cm = i * (40 if i < 0 else 60)
        kind = t.WALK_DOWN if cm < -55 else t.WALK_UP if cm > 55 else t.WALK_SAME
        put(grid, c, r+i, kind, cm)
    return grid


class TerrainTests(unittest.TestCase):
    def setUp(self):
        # Grid fixtures own their terrain channel. Never borrow a running game's compass.
        fixture = patch("visited_space.compass", return_value={})
        self.compass = fixture.start()
        self.addCleanup(fixture.stop)

    def test_ship_compass_without_ground_grid(self):
        from PIL import Image
        self.compass.return_value = dict(lat=-12.34,lon=49.56,yaw=45,direction="NE",facing="ship")
        with tempfile.TemporaryDirectory() as tmp, patch.object(t, "read_grid", return_value=t.unavailable("inside_ship","船内")):
            path=Path(tmp)/"ship.png"
            result=t.capture_if_available(path)
            self.assertTrue(result["ok"])
            self.assertEqual(result["summary"]["mode"],"inside_ship")
            with Image.open(path) as pic:
                self.assertEqual(pic.size,(980,126))
                self.assertIn((255,211,122),pic.crop((0,34,980,65)).getdata())

    def test_production_geometry_and_turn_rate(self):
        root = t.ROOT
        managed = (Path(os.environ["OW_GAME_DIR"]) / "OuterWilds_Data/Managed")
        loader = Path(os.environ["OWML_DIR"])
        csc = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"
        # Compile the same source list and references as the mod, into a temporary test executable.
        build = (root / "build-mod.ps1").read_text(encoding="utf-8-sig")
        groups = re.findall(r"\$(refs|sources)\+?=@\((.*?)\)\s*\|", build, re.S)
        args = []
        for key, content in groups:
            for name in re.findall(r"'([^']+)'", content):
                if key == "sources":
                    args.append(str(root / name))
                else:
                    directory = loader if (loader / name).is_file() else managed
                    args.append("/reference:" + str(directory / name))
        with tempfile.TemporaryDirectory() as temp:
            exe = Path(temp) / "TerrainFixture.exe"
            subprocess.run([str(csc), "/nologo", "/unsafe", "/out:"+str(exe), *args,
                            str(root/"test-fixtures"/"TerrainMapFixture.cs")], check=True)
            snapshot = Path(temp) / "visible-cells.bin"
            passage = Path(temp) / "passage-cells.bin"
            subprocess.run([str(exe), str(managed), str(loader), str(snapshot), str(passage)], check=True, timeout=15)
            grid = t.Grid([t.Cell(*c) for c in t.RECORD.iter_unpack(snapshot.read_bytes())], 50, True, "surface")
            reached = t.compute_reachability(grid)
            c, r = t.ORIGIN
            self.assertIn((c, r), reached)
            self.assertEqual(grid.at(c, r+12)[::2], (t.CLIFF_DROP, -32000))
            self.assertEqual(grid.at(c, r+22).kind, t.WALK_DOWN)
            self.assertNotIn((c, r+22), reached)
            corridor = t.Grid([t.Cell(*v) for v in t.RECORD.iter_unpack(passage.read_bytes())], 50, True, "surface")
            reached = t.compute_reachability(corridor)
            for row in range(r, r+24):
                self.assertEqual(corridor.at(c, row).kind, t.WALK_SAME)
                self.assertIn((c, row), reached)

    def test_stairs_and_isolated_floor(self):
        grid = staircase()
        c, r = t.ORIGIN
        put(grid, c+1, r, t.CLIFF_DROP, -32000)
        put(grid, c+2, r, t.WALK_DOWN, -180)
        reached = t.compute_reachability(grid)
        self.assertEqual(reached, {(c, r+i) for i in range(-4, 6)})
        info = t.summarize_grid(grid)
        self.assertTrue(info["directions"]["前"]["up"])
        self.assertTrue(info["directions"]["后"]["down"])
        self.assertIsNotNone(info["nearest_cliff_edge"])
        self.assertNotIn("-320", json.dumps(info))

    def test_fallback_height_limit_and_wall_corners(self):
        grid = blank()
        c, r = t.ORIGIN
        put(grid, c, r-1, t.WALK_SAME)
        put(grid, c, r-2, t.WALK_UP, 65)
        put(grid, c, r-3, t.WALK_UP, 131)
        put(grid, c+1, r-1, t.WALL)
        put(grid, c+1, r, t.WALK_SAME)
        self.assertEqual(t.compute_reachability(grid), {(c,r-1), (c,r-2)})
        put(grid, c-1, r-1, t.WALK_DOWN, -130)
        self.assertIn((0., -.25, -1, 0), list(t.cliff_edges(grid, t.compute_reachability(grid))))
        grid.mode = "zero_g"
        self.assertFalse(t.compute_reachability(grid))

    def test_eight_bearings_and_distribution(self):
        grid = blank()
        for i, (dc, dr) in enumerate(((0,1), (1,1), (1,0), (1,-1), (0,-1), (-1,-1), (-1,0), (-1,1))):
            c, r = (t.ORIGIN[0]+dc*4, t.ORIGIN[1]+dr*4)
            put(grid, c, r, t.WALL)
            self.assertEqual(t.bearing(*t.center(c, r)), t.DIRECTIONS[i])
        info = t.summarize_grid(grid)
        self.assertEqual(info["kind_pct"], {"wall": 100})
        self.assertTrue(all(s["wall_m"] for s in info["directions"].values()))

    def test_actual_png_orientation_profile_edges_and_hatching(self):
        from PIL import Image, ImageColor
        grid = staircase()
        c, r = t.ORIGIN
        put(grid, c+5, r+6, t.WATER)
        put(grid, c-5, r-6, t.WALK_UP, 280)
        put(grid, c+1, r, t.CLIFF_DROP, -32000)
        put(grid, c+2, r, t.WALK_DOWN, -90)
        with tempfile.TemporaryDirectory() as folder, patch.object(t, "read_grid", return_value=grid):
            image = Path(folder) / "nested" / "map.png"
            report = t.capture_if_available(image)
            self.assertEqual(report["image"], str(image.resolve()))
            self.assertEqual(report["summary"], t.summarize_grid(grid))
            with Image.open(image) as pic:
                self.assertEqual(pic.format, "PNG")
                self.assertEqual(pic.size, (980, 786))
                def palette(col, row):
                    x, y = 49+col*10, 66+(t.ROWS-1-row)*10
                    return set(pic.crop((x,y,x+10,y+10)).getdata())
                self.assertIn(ImageColor.getrgb(t.COLORS[t.WATER]), palette(c+5, r+6))
                self.assertIn(ImageColor.getrgb("#245240"), palette(c-5, r-6))
                self.assertIn(ImageColor.getrgb("#729e89"), palette(c-5, r-6))
                self.assertIn(ImageColor.getrgb("#7a4448"), palette(c+2, r))
                self.assertIn(ImageColor.getrgb(t.EDGE), palette(c+1, r))
                self.assertIn(ImageColor.getrgb("#86c5ff"), pic.crop((674,66,954,400)).getdata())

    def test_binary_handshake_and_both_cli_modes(self):
        grid = staircase()
        pages = []
        channel = r"Local\TerrainFixture-" + str(os.getpid())
        def producer():
            box = mmap.mmap(-1, 65536, tagname=channel)
            pages.append(box)
            struct.pack_into("<ii", box, 24, 123, t.VERSION)
            def reply():
                end = time.monotonic()+4
                while time.monotonic()<end:
                    seq, action, reserved = struct.unpack_from("<qii", box)
                    if seq and seq % 2 == 0 and action == 1 and reserved == 0:
                        box[64:64+4*len(grid.cells)] = b"".join(t.RECORD.pack(*cell) for cell in grid.cells)
                        # Deliberately publish ack last, like the real producer.
                        struct.pack_into("<iii5f", box, 32, 0, 56, 60, .5, -14., -10., 50., 1.)
                        struct.pack_into("<q", box, 16, seq)
                        return
                    time.sleep(.001)
            worker = threading.Thread(target=reply)
            worker.start()
            return worker
        with tempfile.TemporaryDirectory() as folder, patch.object(t, "ROOT", Path(folder)), patch.object(t, "CHANNEL", channel):
            for command in ("status", "view"):
                target = Path(folder) / "view.png"
                args = [command] if command == "status" else [command, "--output", str(target)]
                worker = producer()
                try:
                    with patch.object(sys, "argv", ["terrain_map.py", *args]), contextlib.redirect_stdout(io.StringIO()) as out:
                        self.assertEqual(t.main(), 0)
                    data = json.loads(out.getvalue())
                    self.assertEqual(data["summary"]["mode"], "surface")
                    self.assertNotIn("cells", data)
                    self.assertEqual(target.exists(), command == "view")
                finally:
                    worker.join()
                    pages.pop().close()

    def test_absent_and_older_channels_do_not_receive_requests(self):
        with tempfile.TemporaryDirectory() as tmp, patch.object(t, "ROOT", Path(tmp)):
            with patch.object(t, "open_channel", side_effect=FileNotFoundError):
                self.assertEqual(t.capture_if_available(), t.unavailable("older_mod", t.OLDER))
            for pid, magic in ((0, t.VERSION), (231, 0)):
                box = bytearray(65536)
                struct.pack_into("<ii", box, 24, pid, magic)
                before = bytes(box)
                with patch.object(t, "open_channel", return_value=contextlib.nullcontext(box)):
                    self.assertEqual(t.capture_if_available(Path(tmp)/"unused.png")["state"], "older_mod")
                self.assertEqual(box, before)
                self.assertFalse((Path(tmp)/"unused.png").exists())

    def test_no_stale_grid_when_scan_is_unavailable(self):
        with tempfile.TemporaryDirectory() as tmp, patch.object(t, "ROOT", Path(tmp)), patch.object(t.time, "time_ns", return_value=80):
            for status, expected in ((2, "inside_ship"), (3, "unavailable"), (4, "not_frozen")):
                page = bytearray(65536)
                t.HEADER.pack_into(page, 16, 80, 123, t.VERSION, status, 56, 60, .5, -14, -10, 50, 1)
                with patch.object(t, "open_channel", return_value=contextlib.nullcontext(page)):
                    report = t.capture_if_available(Path(tmp)/"stale.png")
                self.assertEqual(report["state"], expected)
                self.assertNotIn("summary", report)
                self.assertFalse((Path(tmp)/"stale.png").exists())

    def test_act_only_reads_map_when_requested_including_legacy_notice(self):
        grid = staircase()
        with tempfile.TemporaryDirectory() as folder, patch.object(act, "ROOT", Path(folder)):
            path = Path(folder)/"custom.png"
            for stop, explicit, old in ((0, True, False), (1, False, False), (2, False, False),
                                        (3, False, False), (1, False, True), (0, True, True),
                                        (2, True, True), (0, False, False)):
                with self.subTest(stop=stop, explicit=explicit, old=old):
                    result = {"cmd_rc": 7}
                    if stop:
                        result["walking_stop"] = ("前方落脚不稳", "身体受阻", "脚下方向变化")[stop-1]
                    target = path if explicit else Path(folder)/"terrain-map.png"
                    target.unlink(missing_ok=True)
                    with patch.object(act, "_record_action", return_value=(7, result)), \
                         patch.object(t, "read_grid", return_value=t.unavailable("older_mod", t.OLDER) if old else grid) as read:
                        rc, result = act.execute_interval(terrain=path if explicit else None, lock_held=True)
                    self.assertEqual(rc, 7)
                    self.assertEqual(result["cmd_rc"], 7)
                    self.assertEqual(read.called, bool(explicit))
                    self.assertEqual(target.exists(), bool(explicit) and not old)
                    if target.exists():
                        self.assertEqual(result["terrain_map"], str(target.resolve()))
                        self.assertEqual(result["terrain_summary"]["mode"], "surface")
                    self.assertEqual("terrain_note" in result, bool(explicit and old))

    def test_act_main_forwards_optional_path(self):
        for args, expected in (([], None), (["--terrain"], t.DEFAULT_IMAGE), (["--terrain", "test.png"], Path("test.png"))):
            with tempfile.TemporaryDirectory() as tmp, patch.object(act, "execute_interval", return_value=(0, {})) as run, \
                 patch.object(act, "action_lock", return_value=contextlib.nullcontext()), \
                 patch.object(sys, "argv", ["act.py", "dwell", "--take", "offline", "--log", str(Path(tmp)/"take.jsonl"),
                                            "--sec", ".5", *args]), patch.object(act, "configure_stdio"), \
                 contextlib.redirect_stdout(io.StringIO()):
                self.assertEqual(act.main(), 0)
                self.assertEqual(run.call_args.kwargs["terrain"], expected)


if __name__ == "__main__":
    unittest.main()
