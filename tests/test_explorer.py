import base64
import json
import math
import mmap
import os
from pathlib import Path
import shutil
import struct
import subprocess
import tempfile
import threading
import time
import unittest
from unittest.mock import patch
from uuid import uuid4

from PIL import Image

import interactables
import planet_map
import visited_space


def example():
    pixels = bytearray(8100)
    for start, end, middle, amplitude in [(-138,-68,25,15),(-60,9,-22,11),(28,84,25,13)]:
        for step in range((end-start)*4+1):
            lon = start + step/4
            lat = middle + amplitude*math.sin(step/45) + 1.8*math.sin(step/9)
            bit = int(90-lat)*360 + int(lon+180)
            pixels[bit//8] |= 1 << (bit%8)
    return {"planet": "A"*64, "player":[lat,lon], "yaw":62, "ship":[-17,-37],
            "footprint":base64.b64encode(pixels).decode()}


class ExplorerTests(unittest.TestCase):
    def test_recent_path_and_local_ground_frame(self):
        root = Path(__file__).resolve().parent
        compiler = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"
        vectors = (Path(os.environ["OW_GAME_DIR"]) / "OuterWilds_Data/Managed" / "UnityEngine.CoreModule.dll")
        with tempfile.TemporaryDirectory() as tmp:
            exe = Path(tmp) / "route.exe"
            shutil.copy2(vectors, exe.parent)
            subprocess.run([str(compiler), "/nologo", "/out:" + str(exe), "/reference:" + str(vectors),
                            str(root / "VisitedRoute.cs"), str(root / "test-fixtures/VisitedRouteFixture.cs")],
                           check=True, timeout=30)
            self.assertEqual(subprocess.check_output([str(exe)], timeout=10).strip(), b"PASS")

    def test_recent_position_reaches_the_local_map(self):
        with tempfile.TemporaryDirectory() as tmp:
            point = (-2, 1, -2)
            name = "Local\\VisitedRoute" + uuid4().hex
            with mmap.mmap(-1, visited_space.CAPACITY, tagname=name) as box, \
                    patch.object(visited_space, "CHANNEL", name), patch.object(visited_space, "ROOT", Path(tmp)):
                struct.pack_into("<i", box, 24, 123)
                def game():
                    until = time.monotonic() + 2
                    while time.monotonic() < until:
                        seq, = struct.unpack_from("<q", box)
                        if seq and not seq % 2:
                            struct.pack_into("<iiiff", box, 28, 1, 4, 80, 12, .5)
                            struct.pack_into("<i", box, 60, 0x41525231)
                            struct.pack_into("<6f", box, 64, 0, 0, 0, *point)
                            struct.pack_into("<q", box, 16, seq)
                            return
                        time.sleep(.002)
                worker = threading.Thread(target=game)
                worker.start()
                try:
                    data = visited_space.read_space(1, 12, 123)
                finally:
                    worker.join()
            self.assertEqual(data["arrival"], point)
            self.assertEqual(data["cells"], [(0, 0, 0)])
            path = Path(tmp) / "map.png"
            visited_space.draw_sections(data, path)
            with Image.open(path) as img:
                self.assertIn((255, 145, 202), {color for _, color in img.getcolors(65536)})

    def test_arrival_is_relative_and_independent_of_a_surface_compass(self):
        with patch.object(visited_space, "read_space", return_value={"arrival": [-2, 1, -2]}):
            surface = visited_space.compass(123)
            self.assertIn("左后方", surface["arrival_note"])
            self.assertIn("高约 1.0 米", surface["arrival_note"])
            self.assertIn("没有可用", visited_space.compass_lines(surface)[0])
        self.assertIn("右前方", visited_space.arrival_note([2, 1, 2]))
        self.assertIn("正下方", visited_space.arrival_note([0, -3, 0]))
        self.assertEqual(visited_space.arrival_note(None), "")

    def test_local_view_separates_area_and_profile_counts(self):
        for version, expected in [(0, None), (1, 316088)]:
            with self.subTest(version=version), tempfile.TemporaryDirectory() as tmp:
                name = "Local\\VisitedCountTest" + uuid4().hex
                with mmap.mmap(-1, visited_space.CAPACITY, tagname=name) as box, \
                        patch.object(visited_space, "CHANNEL", name), \
                        patch.object(visited_space, "ROOT", Path(tmp)):
                    struct.pack_into("<i", box, 24, 123)

                    def game():
                        deadline = time.monotonic() + 2
                        while time.monotonic() < deadline:
                            request, = struct.unpack_from("<q", box)
                            if request and not request % 2:
                                struct.pack_into("<iiiff", box, 28, 0, 8, 190359, 12, .5)
                                struct.pack_into("<ii", box, 52, version, 316088)
                                struct.pack_into("<q", box, 16, request)
                                return
                            time.sleep(.002)

                    worker = threading.Thread(target=game)
                    worker.start()
                    try:
                        result = visited_space.read_space(1, 12, 123)
                    finally:
                        worker.join()
                    self.assertEqual(result["current_area_cells"], 190359)
                    self.assertEqual(result["stored_cells"], 190359)
                    self.assertEqual(result["total_cells"], expected)

    def test_nearby_cache_refresh_schedule(self):
        root = Path(__file__).resolve().parent
        compiler = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"
        with tempfile.TemporaryDirectory() as tmp:
            exe = Path(tmp) / "nearby.exe"
            subprocess.run([str(compiler), "/nologo", "/out:" + str(exe), str(root / "NearbyRefreshSchedule.cs"),
                            str(root / "test-fixtures/NearbyRefreshFixture.cs")], check=True)
            subprocess.run([str(exe)], check=True, timeout=5)

    def test_text_visibility_geometry(self):
        root = Path(__file__).resolve().parent
        compiler = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"
        vectors = (Path(os.environ["OW_GAME_DIR"]) / "OuterWilds_Data/Managed" / "UnityEngine.CoreModule.dll")
        with tempfile.TemporaryDirectory() as tmp:
            exe = Path(tmp) / "visibility.exe"
            shutil.copy2(vectors, exe.parent)
            subprocess.run([str(compiler), "/nologo", "/out:" + str(exe), "/reference:" + str(vectors),
                            str(root / "NomaiTextVisibility.cs"), str(root / "test-fixtures/NomaiTextVisibilityFixture.cs")],
                           check=True, timeout=30)
            result = subprocess.run([str(exe)], check=True, stdout=subprocess.PIPE, timeout=10)
            self.assertEqual(result.stdout.strip(), b"PASS")

    def test_nearby_request_round_trip(self):
        for legacy, token, next_token in [(False, 12, 13), (False, 0x7fffffff, 1), (True, 0, 1)]:
            with self.subTest(legacy=legacy, token=token), tempfile.TemporaryDirectory() as tmp:
                name = "Local\\NearbyTest" + uuid4().hex
                with mmap.mmap(-1, interactables.CAPACITY, tagname=name) as box, \
                        patch.object(interactables, "CHANNEL", name), \
                        patch.object(interactables, "REQUEST_LOCK", Path(tmp) / "request.lock"):
                    struct.pack_into("<qiiii", box, 0, 2, 0, 0 if legacy else token, 123, token)
                    with self.assertRaises(RuntimeError):
                        interactables.read(999, 0.1)
                    self.assertEqual(struct.unpack_from("<i", box, 20)[0], token)

                    def game():
                        until = time.monotonic() + 1.5
                        while struct.unpack_from("<i", box, 20)[0] != next_token:
                            if time.monotonic() >= until:
                                return
                            time.sleep(.002)
                        if not legacy:
                            struct.pack_into("<qii", box, 0, 4, -1, token)
                            time.sleep(.06)
                            struct.pack_into("<qii", box, 0, 5, -1, next_token)
                            time.sleep(.06)
                        struct.pack_into("<q", box, 0, 7)
                        payload = b'{"visible_only":true,"ready":true,"targets":[]}'
                        box[24:24+len(payload)] = payload
                        struct.pack_into("<ii", box, 8, len(payload), 0 if legacy else next_token)
                        struct.pack_into("<q", box, 0, 8)

                    writer = threading.Thread(target=game)
                    writer.start()
                    try:
                        self.assertEqual(interactables.read(123), dict(visible_only=True, ready=True, targets=[]))
                    finally:
                        writer.join()

    def test_globe_round_trip_and_compass(self):
        name = "Local\\ExplorerTest" + uuid4().hex
        with tempfile.TemporaryDirectory() as folder, mmap.mmap(-1, visited_space.CAPACITY, tagname=name) as box, \
                patch.object(visited_space,"ROOT",Path(folder)), patch.object(visited_space,"CHANNEL",name):
            struct.pack_into("<i",box,24,123)
            self.assertEqual(visited_space.compass(123),{})
            struct.pack_into("<i",box,48,20261202)
            def game():
                until = time.monotonic()+2
                while time.monotonic()<until:
                    seq,action=struct.unpack_from("<qi",box,0)
                    if seq and not seq%2 and action==7:
                        payload=json.dumps(dict(player=[35.1,84],yaw=62,wander=True)).encode()
                        box[64:64+len(payload)]=payload
                        struct.pack_into("<i",box,28,len(payload))
                        struct.pack_into("<q",box,16,seq)
                        return
                    time.sleep(.002)
            thread=threading.Thread(target=game)
            thread.start()
            try:
                self.assertEqual(visited_space.compass(123,True),
                                 dict(lat=35.1,lon=84,yaw=62,direction="NE",wander=True))
                self.assertEqual(visited_space.compass(999),{})
            finally:
                thread.join()

    def test_eight_compass_points_and_turns_across_equator(self):
        for lat in (-89.9, -0.1, 0, 0.1, 89.9):
            for yaw, code, south, north in (
                (0,"N","掉头 180°","已对准"), (45,"NE","右转 135°","左转 45°"),
                (90,"E","右转 90°","左转 90°"), (135,"SE","右转 45°","左转 135°"),
                (180,"S","已对准","掉头 180°"), (225,"SW","左转 45°","右转 135°"),
                (270,"W","左转 90°","右转 90°"), (315,"NW","左转 135°","右转 45°")):
                main, turns = visited_space.compass_lines(dict(lat=lat,lon=-179.9,yaw=yaw))
                self.assertIn("南纬" if lat < 0 else "北纬" if lat else "赤道", main)
                self.assertIn("西经179.90°", main)
                self.assertIn(f"（{code} {yaw}°）", main)
                self.assertIn("向南"+south, turns)
                self.assertIn("向北"+north, turns)

    def test_compass_poles_vertical_and_ship(self):
        for lat in (90, -90):
            position, turns = visited_space.compass_lines(dict(lat=lat,lon=0,yaw=None))
            self.assertIn("极", position)
            self.assertNotIn("转", turns)
        self.assertIn("未定", visited_space.compass_lines(dict(lat=3,lon=0,yaw=None))[1])
        self.assertIn("船首朝北（N 0°）",visited_space.compass_lines(dict(lat=3,lon=0,yaw=359.9,facing="ship"))[0])

    def test_own_pins_are_scoped_and_persist(self):
        with tempfile.TemporaryDirectory() as folder:
            folder=Path(folder)
            data=example()
            self.assertEqual(planet_map.pins_for(folder,data,"add","上船处"),{"上船处":data["player"]})
            self.assertEqual(planet_map.pins_for(folder,data,"list"),{"上船处":data["player"]})
            self.assertEqual(planet_map.pins_for(folder,dict(data,planet="B"*64),"list"),{})
            with self.assertRaises(ValueError):
                planet_map.pins_for(folder,data,"add","上船处")
            self.assertEqual(planet_map.pins_for(folder,data,"remove","上船处"),{})

    def test_render_preserves_empty_regions_and_markers(self):
        with tempfile.TemporaryDirectory() as folder:
            path=Path(folder)/"map.png"
            planet_map.render(example(),{"我的记号":[25,-138]},path,True)
            with Image.open(path) as img:
                self.assertEqual(img.size,(1060,658))
                colors=set(img.getdata())
                for rgb in [(98,202,145),(255,211,122),(141,216,255),(232,171,237)]:
                    self.assertIn(rgb,colors)
                self.assertEqual(img.getpixel((123,160)),(23,40,49))
            with self.assertRaises(ValueError):
                planet_map.render(dict(example(),footprint=""),{},path)

    def test_unseen_hint_requires_live_visibility_and_unread_node(self):
        def target(kind,meters,seen):
            return dict(kind=kind,meters=meters,seen=seen,right_m=-5,up_m=0,forward_m=1)
        snapshot=dict(visible_only=True,ready=True,targets=[target("nomai_text",2,True),
                      target("nomai_text",6.4,False),target("talk",20,False),target("read",20.01,False),target("repair",3,False)])
        with patch.object(interactables,"read",return_value=snapshot) as read:
            self.assertEqual(interactables.unseen_hint(3),dict(count=2,nearest="nomai_text",meters=6.4,direction="左"))
            read.assert_called_once_with(3, 0.8)
            snapshot["ready"]=False
            self.assertIsNone(interactables.unseen_hint(3))
            snapshot.update(ready=True,visible_only=False)
            self.assertIsNone(interactables.unseen_hint(3))
