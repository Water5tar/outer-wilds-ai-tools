"""Read and draw the visible terrain around the player's feet."""
import argparse
from collections import Counter, deque
import ctypes
from ctypes import wintypes
from dataclasses import dataclass
import json
import math
import mmap
import os
from pathlib import Path
import struct
import sys
import tempfile
import time
from typing import NamedTuple

ROOT = Path(__file__).resolve().parent
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))
if (ROOT / "python-deps").is_dir():
    sys.path.insert(0, str(ROOT / "python-deps"))
from capture_pause import file_lock

CHANNEL = r"Local\CodexOuterWildsTerrainMap"
VERSION = 0x4F575431
COLS, ROWS, STEP = 56, 60, 0.5
X0, Z0 = -14., -10.
ORIGIN = (28, 20)
DEFAULT_IMAGE = ROOT / "terrain-map.png"
UNSEEN, WALK_SAME, WALK_UP, WALK_DOWN, CLIFF_DROP, WALL, WATER, OPEN_ZERO_G = range(8)
WALK = (WALK_SAME, WALK_UP, WALK_DOWN)
NAMES = ("unseen", "walk_same", "walk_up", "walk_down", "cliff_drop", "wall", "water", "open_zero_g")
COLORS = ("#141820", "#38c97a", "#4ea8ff", "#d9b44a", "#c9404a", "#8f9bb0", "#1f5ea8", "#2a4d5c")
EDGE = "#ff643e"
DIRECTIONS = ("前", "右前", "右", "右后", "后", "左后", "左", "左前")
OLDER = "当前游戏进程尚未加载近距地貌图模组，下次正常启动游戏后自动生效。"
HEADER = struct.Struct("<qiiiii5f")
RECORD = struct.Struct("<BBh")


class Cell(NamedTuple):
    kind: int
    flags: int
    height_cm: int


@dataclass
class Grid:
    cells: list
    half_fov: float
    grounded: bool
    mode: str

    def at(self, col, row):
        return self.cells[row * COLS + col]


def unavailable(state, message):
    return {"ok": False, "state": state, "message": message}


def open_channel():
    # Open an existing producer first so an old game never gets a client-created channel.
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.OpenFileMappingW.argtypes = (wintypes.DWORD, wintypes.BOOL, wintypes.LPCWSTR)
    kernel.OpenFileMappingW.restype = wintypes.HANDLE
    kernel.CloseHandle.argtypes = (wintypes.HANDLE,)
    handle = kernel.OpenFileMappingW(6, False, CHANNEL)
    if not handle:
        raise ctypes.WinError(ctypes.get_last_error())
    try:
        return mmap.mmap(-1, 65536, tagname=CHANNEL)
    finally:
        kernel.CloseHandle(handle)


def read_grid():
    with file_lock(ROOT / "checkpoints" / "terrain-map.lock", 3):
        try:
            channel = open_channel()
        except FileNotFoundError:
            return unavailable("older_mod", OLDER)
        with channel as box:
            pid, version = struct.unpack_from("<ii", box, 24)
            if pid == 0 or version != VERSION:
                return unavailable("older_mod", OLDER)
            request = max(time.time_ns() & ~1, (struct.unpack_from("<q", box)[0] | 1) + 1)
            # Aligned 64-bit stores on the Windows x64 bridge. Release the buffer before closing.
            seq = ctypes.c_int64.from_buffer(box)
            seq.value = request - 1
            struct.pack_into("<ii", box, 8, 1, 0)
            seq.value = request
            del seq
            deadline = time.monotonic() + 3
            while time.monotonic() < deadline:
                ack, owner, version, status, cols, rows, step, x0, z0, fov, grounded = HEADER.unpack_from(box, 16)
                if (owner, version) != (pid, VERSION):
                    return unavailable("unavailable", "游戏现场已变化，请重新查看。")
                if ack != request:
                    time.sleep(.01)
                    continue
                if status not in (0, 1):
                    state, message = {2: ("inside_ship", "当前在船内。"),
                                      4: ("not_frozen", "当前视角暂时无法查询，请在冻结帧查看。")}.get(
                                          status, ("unavailable", "当前视角无法读取地貌。"))
                    return unavailable(state, message)
                if (cols, rows, step, x0, z0) != (COLS, ROWS, STEP, X0, Z0) or not 42 <= fov <= 55:
                    break
                raw = box[64:64 + cols * rows * RECORD.size]
                if struct.unpack_from("<qii", box, 16) != (request, pid, VERSION):
                    break
                cells = [Cell(*record) for record in RECORD.iter_unpack(raw)]
                if all(cell.kind < len(NAMES) for cell in cells):
                    return Grid(cells, fov, bool(grounded), "surface" if status == 0 else "zero_g")
                break
    return unavailable("unavailable", "本次未收到完整的近距地貌图，请再查看一次。")


def center(col, row):
    return X0 + (col + .5) * STEP, Z0 + (row + .5) * STEP


def inside(col, row):
    return 0 <= col < COLS and 0 <= row < ROWS


def neighbors(col, row):
    for dc in (-1, 0, 1):
        for dr in (-1, 0, 1):
            if (dc or dr) and inside(col + dc, row + dr):
                yield col + dc, row + dr


def compute_reachability(grid):
    """Return the (col,row) cells connected to the player's local footprint."""
    reached = set()
    if grid.mode != "surface":
        return reached
    start = ORIGIN
    if grid.at(*start).kind not in WALK:
        choices = (p for p in neighbors(*start) if grid.at(*p).kind in WALK)
        start = min(choices, key=lambda p: (math.hypot(*center(*p)), abs(grid.at(*p).height_cm)), default=None)
    if start is None:
        return reached
    queue = deque([start])
    reached.add(start)
    while queue:
        col, row = queue.popleft()
        h = grid.at(col, row).height_cm
        for c, r in neighbors(col, row):
            if (c, r) in reached:
                continue
            cell = grid.at(c, r)
            if cell.kind not in WALK or abs(h - cell.height_cm) > 65:
                continue
            if c != col and r != row and (grid.at(c, row).kind == WALL or grid.at(col, r).kind == WALL):
                continue
            reached.add((c, r))
            queue.append((c, r))
    return reached


def cliff_edges(grid, reached):
    """Yield the midpoint and orientation of each exposed half-meter edge."""
    for row in range(ROWS):
        for col in range(COLS):
            here = grid.at(col, row)
            if here.kind not in WALK:
                continue
            x, z = center(col, row)
            for dc, dr in ((-1, 0), (1, 0), (0, -1), (0, 1)):
                c, r = col + dc, row + dr
                if not inside(c, r):
                    continue
                other = grid.at(c, r)
                cliff = other.kind == CLIFF_DROP
                ledge = other.kind in WALK and (c, r) not in reached and here.height_cm - other.height_cm > 90
                if cliff or ledge:
                    yield x + dc * STEP / 2, z + dr * STEP / 2, dc, dr


def bearing(x, z):
    return DIRECTIONS[math.floor(math.degrees(math.atan2(x, z)) / 45 + .5) % 8]


def summarize_grid(grid, reachable=None):
    reached = compute_reachability(grid) if reachable is None else reachable
    sectors = {d: dict(reachable_m=0., up=False, down=False, cliff_edge_m=None, wall_m=None) for d in DIRECTIONS}
    counts = {d: Counter() for d in DIRECTIONS}

    def nearer(sector, key, distance):
        previous = sector[key]
        sector[key] = distance if previous is None else min(distance, previous)

    for i, cell in enumerate(grid.cells):
        if not cell.flags & 3:
            continue
        col, row = i % COLS, i // COLS
        x, z = center(col, row)
        direction = bearing(x, z)
        sector = sectors[direction]
        r = round(math.hypot(x, z), 2)
        counts[direction][NAMES[cell.kind]] += 1
        if (col, row) in reached:
            sector["reachable_m"] = max(sector["reachable_m"], r)
            sector["up"] |= cell.kind == WALK_UP
            sector["down"] |= cell.kind == WALK_DOWN
        if cell.kind == WALL:
            nearer(sector, "wall_m", r)
    for x, z, _, _ in cliff_edges(grid, reached):
        nearer(sectors[bearing(x, z)], "cliff_edge_m", round(math.hypot(x, z), 2))

    def percentages(count):
        total = sum(count.values())
        return {name: round(100 * n / total, 1) for name, n in count.items()} if total else {}

    def nearest(key):
        candidates = [(s[key], d) for d, s in sectors.items() if s[key] is not None]
        if candidates:
            distance, direction = min(candidates)
            return {"direction": direction, "distance_m": distance}
        return None

    for d, sector in sectors.items():
        sector["kind_pct"] = percentages(counts[d])
    return dict(mode=grid.mode, grounded=grid.grounded, half_fov_deg=round(grid.half_fov, 2),
                directions=sectors, nearest_cliff_edge=nearest("cliff_edge_m"), nearest_wall=nearest("wall_m"),
                kind_pct=percentages(sum(counts.values(), Counter())))


def color(cell, connected):
    if cell.kind in WALK and not connected:
        return "#7a4448" if cell.height_cm < 0 else "#245240"
    if cell.kind == WALK_UP and cell.height_cm >= 250:
        return "#86c5ff"
    return COLORS[cell.kind]


def draw_compass(image, surface):
    from PIL import ImageDraw, ImageFont
    from visited_space import compass_lines

    draw = ImageDraw.Draw(image)
    main, turns = compass_lines(surface)
    draw.rectangle((0, 0, image.width, 65), fill="#13263a")
    for y, line, size, color in ((1, main, 26, "#ffffff"), (35, turns, 19, "#ffd37a")):
        draw.text((18, y), line, font=ImageFont.truetype("msyh.ttc", size), fill=color)


def render_grid(grid, reached, output, compass=None):
    from PIL import Image, ImageDraw, ImageFont

    image = Image.new("RGB", (980, 786), "#0d1118")
    draw = ImageDraw.Draw(image)
    try:
        title = ImageFont.truetype("consolab.ttf", 18)
        label = ImageFont.truetype("consola.ttf", 15)
    except OSError:
        title = label = ImageFont.load_default()
    ink, muted = "#f1f6ff", "#afbed0"
    left, top, scale = 49, 66, 20
    width, height = COLS * 10, ROWS * 10
    draw_compass(image, compass)

    def xy(x, z):
        return left + (x - X0) * scale, top + height - (z - Z0) * scale

    # Draw overlays into the panel itself so the truncated sector cannot spill into the labels.
    panel = Image.new("RGB", (width, height), COLORS[UNSEEN])
    pen = ImageDraw.Draw(panel)

    def local(x, z):
        px, py = xy(x, z)
        return px - left, py - top

    for i, cell in enumerate(grid.cells):
        if cell.kind == UNSEEN:
            continue
        col, row = i % COLS, i // COLS
        connected = (col, row) in reached
        x, y = col * 10, (ROWS - 1 - row) * 10
        pen.rectangle((x, y, x+9, y+9), fill=color(cell, connected))
        if cell.kind in WALK and not connected:
            stripe = "#d08e8a" if cell.height_cm < 0 else "#729e89"
            pen.line((x, y+7, x+7, y), fill=stripe)
            pen.line((x+3, y+9, x+9, y+3), fill=stripe)
    gridlines = ImageDraw.Draw(panel, "RGBA")
    for i in range(0, width, 40):
        gridlines.line((i, 0, i, height), fill=(180, 197, 216, 65))
    for i in range(0, height, 40):
        gridlines.line((0, i, width, i), fill=(180, 197, 216, 65))
    for x, z, dc, dr in cliff_edges(grid, reached):
        pen.line((local(x-dr*.25, z-dc*.25), local(x+dr*.25, z+dc*.25)), fill=EDGE, width=3)

    def radial(radius, angle):
        a = math.radians(angle)
        return local(radius * math.sin(a), radius * math.cos(a))

    for a in range(0, 360, 5):
        pen.line((radial(10, a), radial(10, a+2.8)), fill="#c6d1de", width=2)
    fov_ink = "#bbfaff"
    for sign in (-1, 1):
        a = sign * grid.half_fov
        for n in range(40):
            pen.line((radial(n*.5, a), radial(n*.5+.28, a)), fill=fov_ink, width=2)
    a = -grid.half_fov
    while a < grid.half_fov:
        pen.line((radial(20, a), radial(20, min(a+1.3, grid.half_fov))), fill=fov_ink, width=2)
        a += 2.4
    for meters in (5, 10, 15, 20):
        px, py = local(0, meters)
        pen.text((px+6, max(2, py-16)), f"{meters}m", font=label, fill=ink, stroke_width=1, stroke_fill="#141820")
    px, py = local(0, 0)
    pen.line((px, py, px, py-22), fill="white", width=3)
    pen.polygon(((px, py-27), (px-5, py-18), (px+5, py-18)), fill="white")
    pen.ellipse((px-6, py-6, px+6, py+6), fill="#ff943c", outline="white", width=2)
    image.paste(panel, (left, top))
    draw.text((4, top+py-8), "LEFT", font=label, fill=muted)
    draw.text((left+width-47, top+py-8), "RIGHT", font=label, fill=muted)
    draw.text((left+224, top+height+4), "BACK (-10m)", font=label, fill=muted)

    sx, sw = 674, 280

    def side(z, h):
        return sx + z/20*sw, top + (10 - max(-8, min(10, h)))/18 * (height-1)

    draw.rectangle((sx, top, sx+sw, top+height-1), fill=COLORS[UNSEEN])
    for h in (-8, -6, -4, -2, 0, 2, 4, 6, 8, 10):
        x, y = side(0, h)
        draw.line((x, y, x+sw, y), fill=muted if h == 0 else "#343e4c")
        draw.text((x-34, y-8), f"{h}m", font=label, fill=muted)
    for z in (0, 5, 10, 15, 20):
        x, _ = side(z, 0)
        draw.line((x, top, x, top+height-1), fill="#343e4c")
        draw.text((x-8, top+height+5), f"{z}m", font=label, fill=muted)
    # Draw all four measured tracks. No interpolation across unknown cells or hidden depths.
    for row in range(ORIGIN[1], ROWS):
        for col in range(ORIGIN[0]-2, ORIGIN[0]+2):
            cell = grid.at(col, row)
            if cell.kind == UNSEEN:
                continue
            _, z = center(col, row)
            x, y = side(z, cell.height_cm/100)
            dye = color(cell, (col, row) in reached)
            if cell.kind == CLIFF_DROP and cell.height_cm == -32000:
                y = side(z, -8)[1]-3
                draw.line((x-2, y-7, x, y, x+2, y-7), fill=EDGE, width=2)
            elif cell.kind == WALL:
                draw.line((x, y-5, x, y+5), fill=dye, width=3)
                draw.line((x-3, y, x+3, y), fill=dye, width=3)
            else:
                draw.line((x-3, y, x+3, y), fill=dye, width=5)
                if cell.kind in WALK and (col, row) not in reached:
                    draw.line((x-2, y+2, x+2, y-2), fill=muted)
    x, y = side(0, 0)
    draw.ellipse((x-5, y-5, x+5, y+5), fill="#ff943c", outline="white", width=2)

    legend = (("Green: same level", COLORS[1]), ("Blue: stairs/up", COLORS[2]), ("Amber: down <=2.2m", COLORS[3]),
              ("Red: cliff/drop", COLORS[4]), ("Gray: wall", COLORS[5]), ("Hatched: disconnected", "#7a4448"),
              ("Dark: unseen/occluded", COLORS[0]), ("Deep blue: water", COLORS[6]), ("Teal: open zero-g", COLORS[7]))
    for i, (name, dye) in enumerate(legend):
        x, y = 49 + (i % 3)*315, 700 + (i//3)*24
        draw.rectangle((x, y+2, x+17, y+15), fill=dye, outline=muted)
        if name.startswith("Hatched"):
            draw.line((x+2, y+13, x+12, y+3), fill=ink)
        draw.text((x+25, y), name, fill=ink, font=label)
    draw.text((left, top+2), "AHEAD  +20m", font=label, fill=ink, stroke_width=1, stroke_fill="#141820")
    draw.text((sx+4, top+2), "SIDE PROFILE  0..20m", font=label, fill=ink, stroke_width=1, stroke_fill="#141820")
    save_image(image, output)


def save_image(image, output):
    output = Path(output)
    output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.NamedTemporaryFile(dir=output.parent, suffix=".png", delete=False) as tmp:
        path = Path(tmp.name)
    try:
        image.save(path, format="PNG")
        os.replace(path, output)
    finally:
        path.unlink(missing_ok=True)


def capture_if_available(target_path=None):
    try:
        grid = read_grid()
        from visited_space import compass
        if isinstance(grid, dict):
            if grid.get("state") != "inside_ship":
                return grid
            surface = compass()
            if not surface:
                return grid
            result = dict(ok=True, state="inside_ship", compass=surface, summary={"mode": "inside_ship"})
            if target_path is not None:
                from PIL import Image, ImageDraw, ImageFont
                image = Image.new("RGB", (980, 126), "#0d1118")
                draw_compass(image, surface)
                ImageDraw.Draw(image).text((18, 78), "船内视图  ·  转向按当地地平线，先摆平船身。", fill="white",
                                          font=ImageFont.truetype("msyh.ttc", 18))
                save_image(image, target_path)
                result["image"] = str(Path(target_path).resolve())
            return result
        reached = compute_reachability(grid)
        result = dict(ok=True, state=grid.mode, summary=summarize_grid(grid, reached))
        surface = compass()
        if surface:
            result["compass"] = surface
        if target_path is not None:
            render_grid(grid, reached, target_path, surface)
            result["image"] = str(Path(target_path).resolve())
        return result
    except (OSError, RuntimeError, ValueError, ImportError, struct.error):
        return unavailable("unavailable", "本次地貌图未能读取或保存，请查看当前画面。")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    subs = parser.add_subparsers(dest="action", required=True)
    subs.add_parser("status", help="Read the terrain summary.")
    subs.add_parser("view", help="Draw the visible terrain.").add_argument("--output", type=Path, default=DEFAULT_IMAGE)
    args = parser.parse_args()
    result = capture_if_available(getattr(args, "output", None))
    print(json.dumps(result, ensure_ascii=False))
    return 0 if result["ok"] or result["state"] == "older_mod" else 1


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    sys.exit(main())
