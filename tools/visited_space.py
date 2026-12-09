"""Read the current exploration footprint. Render it outside the game window."""

import argparse
import json
import math
import mmap
from pathlib import Path
import struct
import sys
import time

ROOT = Path(__file__).resolve().parent
sys.path.insert(0, str(ROOT))
from capture_pause import file_lock, prepare_recording_status

CHANNEL = r"Local\CodexOuterWildsVisitedSpace"
CAPACITY = 1048576
DATA_OFFSET = 64
DIRECTIONS = {"ahead": (2, 1), "behind": (2, -1), "right": (0, 1),
              "left": (0, -1), "up": (1, 1), "down": (1, -1)}
PANELS = ("TOP  |  same level + slope", "SIDE  |  through center", "FRONT  |  4 m ahead")
SLICE_HALF_WIDTH = 0.6
TOP_SAME_LEVEL = 0.8
TOP_SLOPE_LEVEL = 2.5


def read_space(action, radius, expected_pid=None):
    timeout = 0.3 if action in (5,7) else 3
    with file_lock(ROOT / "checkpoints" / "visited-space.lock", timeout), mmap.mmap(
        -1, CAPACITY, tagname=CHANNEL
    ) as box:
        pid, = struct.unpack_from("<i", box, 24)
        if expected_pid is not None and pid != expected_pid:
            raise RuntimeError("The game session has changed.")
        if action in (5, 6, 7) and struct.unpack_from("<i", box, 48)[0] != 20261202:
            raise RuntimeError("Surface coordinates are unavailable in this session.")
        if not pid:
            raise RuntimeError("Visited space is unavailable. Start the game with the updated mod first.")
        request = time.time_ns() & ~1
        struct.pack_into("<qif", box, 0, request - 1, action, radius)
        struct.pack_into("<q", box, 0, request)
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            ack, game_pid, count, area, stored, view_radius, cell_size = struct.unpack_from("<q4i2f", box, 16)
            if ack != request:
                time.sleep(0.025)
                continue
            if pid != game_pid:
                raise RuntimeError("The game session changed while reading visited space.")
            if action in (5, 6, 7):
                if not 0 < count <= CAPACITY - DATA_OFFSET:
                    raise RuntimeError("Invalid globe reading.")
                return json.loads(box[DATA_OFFSET:DATA_OFFSET + count])
            if count == -1:
                raise RuntimeError("No local terrain reference is active at the player's position.")
            if count == -3:
                raise RuntimeError("No active game profile is loaded to save visited space.")
            length = count * 12
            if not 0 <= length <= CAPACITY - DATA_OFFSET:
                raise RuntimeError("Invalid visited-cell count.")
            result = {
                "area": area, "radius_m": view_radius, "cell_m": cell_size, "stored_cells": stored,
                "cells": list(struct.iter_unpack("<3f", box[DATA_OFFSET:DATA_OFFSET + length])),
            }
            if action == 1:
                version, total = struct.unpack_from("<ii", box, 52)
                result.update(current_area_cells=stored, total_cells=total if version == 1 else None)
                if struct.unpack_from("<i", box, 60)[0] == 0x41525231 and DATA_OFFSET + length + 12 <= CAPACITY:
                    result["arrival"] = struct.unpack_from("<3f", box, DATA_OFFSET + length)
            return result
    raise RuntimeError("The game did not answer the visited-space request.")


def explored_directions(cells):
    bins = {name: set() for name in DIRECTIONS}
    for point in cells:
        for name, (axis, sign) in DIRECTIONS.items():
            length = point[axis] * sign
            if 1.5 <= length < 5.5 and sum(point[i] ** 2 for i in range(3) if i != axis) <= 0.75 ** 2:
                bins[name].add(math.floor(length * 2))
    return {name: len(steps) for name, steps in bins.items()}


def section_points(cells):
    top_slope, top_same, side, ahead = set(), set(), set(), set()
    for right, up, forward in cells:
        if abs(up) <= TOP_SLOPE_LEVEL:
            top_slope.add((right, forward))
        if abs(up) <= TOP_SAME_LEVEL:
            top_same.add((right, forward))
        if abs(right) <= SLICE_HALF_WIDTH:
            side.add((forward, up))
        if abs(forward - 4.0) <= SLICE_HALF_WIDTH:
            ahead.add((right, up))
    return (top_slope, top_same), side, ahead


def arrival_note(point):
    if not point:
        return ""
    right, up, forward = point
    distance = math.sqrt(right * right + up * up + forward * forward)
    if not math.isfinite(distance) or not 1.8 <= distance <= 6.1:
        return ""
    steps = ("正前方", "右前方", "右侧", "右后方", "正后方", "左后方", "左侧", "左前方")
    angle = math.degrees(math.atan2(right, forward))
    direction = steps[math.floor((angle + 22.5) / 45) % 8]
    if math.hypot(right, forward) < 0.6:
        direction = "正上方" if up > 0 else "正下方"
    elif abs(up) >= 0.6:
        direction += f"，比脚下{'高' if up > 0 else '低'}约 {abs(up):.1f} 米"
    return f"刚经过的位置在{direction}（相距 {distance:.1f} 米）。"


def draw_sections(data, output):
    from PIL import Image, ImageDraw, ImageFont

    size, padding, top = 280, 18, 35
    radius = data["radius_m"]
    unit = size / (2 * radius)
    width = size * 3 + padding * 4
    image = Image.new("RGB", (width, top + size + 48), "#151921")
    draw = ImageDraw.Draw(image)
    font = ImageFont.load_default()
    labels = (("right", "ahead"), ("ahead", "up"), ("right", "up"))
    top_layers, side, ahead = section_points(data["cells"])
    panel_data = (top_layers, side, ahead)
    for i, points in enumerate(panel_data):
        x = padding + (size + padding) * i
        center = x + size // 2, top + size // 2
        draw.text((x, 13), PANELS[i], fill="#edf4fc", font=font)
        draw.rectangle((x, top, x + size, top + size), fill="#202631", outline="#6a7687")
        for meter in range(2, int(radius), 2):
            for shift in (-float(meter), float(meter)):
                draw.line((center[0] + shift * unit, top, center[0] + shift * unit, top + size), fill="#353e4d")
                draw.line((x, center[1] + shift * unit, x + size, center[1] + shift * unit), fill="#353e4d")
        cell = data["cell_m"] * unit / 2
        if i == 0:
            slope_pts, same_pts = points
            for horizontal, vertical in slope_pts:
                px, py = center[0] + horizontal * unit, center[1] - vertical * unit
                draw.rectangle((px - cell, py - cell, px + cell, py + cell), fill="#2c5947")
            for horizontal, vertical in same_pts:
                px, py = center[0] + horizontal * unit, center[1] - vertical * unit
                draw.rectangle((px - cell, py - cell, px + cell, py + cell), fill="#4ec98a")
        else:
            for horizontal, vertical in points:
                px, py = center[0] + horizontal * unit, center[1] - vertical * unit
                draw.rectangle((px - cell, py - cell, px + cell, py + cell), fill="#4ec98a")
        draw.line((center[0], top, center[0], top + size), fill="#6a7687")
        draw.line((x, center[1], x + size, center[1]), fill="#6a7687")
        arrival = data.get("arrival")
        if arrival and i < 2:
            right, up, forward = arrival
            horizontal, vertical = (right, forward) if i == 0 else (forward, up)
            px, py = center[0] + horizontal * unit, center[1] - vertical * unit
            draw.ellipse((px-4, py-4, px+4, py+4), outline="#ff91ca", width=2)
        if i < 2:
            draw.ellipse((center[0] - 4, center[1] - 4, center[0] + 4, center[1] + 4), fill="#ffc76a")
        draw.text((center[0] + 6, top + 5), f"{labels[i][1]} +", fill="#d5dde8", font=font)
        draw.text((x + size - 50, center[1] - 15), f"{labels[i][0]} +", fill="#d5dde8", font=font)
    draw.text((padding, top + size + 18),
              "Bright green: same level   Dim green: +-2.5m slope   Amber: player   Dark: unmarked   Grid: 2m",
              fill="#d5dde8", font=font)
    detail = arrival_note(data.get("arrival"))
    message = "粉圈 · " + detail if detail else ""
    if not data["cells"]:
        message = "附近没有可用的足迹记录。辨认来路请对照入口的实景。"
    if message:
        draw.text((padding, top + size + 30), message, font=ImageFont.truetype("msyh.ttc", 13), fill="#ffc4e2")
    image.save(output)


def compass_lines(surface):
    """Readable bearing in a level local horizon, shared by the receipt and the PNG."""
    if not surface or "lat" not in surface:
        return "当前没有可用的地表坐标", "靠近有球面罗盘的地表后再看。"
    lat, lon, yaw = surface["lat"], surface["lon"], surface["yaw"]
    latitude = ("北纬" if lat > 0 else "南纬") + f"{abs(lat):.2f}°" if lat else "赤道 0°"
    longitude = ("东经" if lon > 0 else "西经") + f"{abs(lon):.2f}°" if lon else "经度 0°"
    if abs(lat) >= 90:
        return ("北极" if lat > 0 else "南极") + " 90°", "极点没有唯一经线，离开极点后再辨方向。"
    coords = latitude + "  " + longitude
    if yaw is None:
        return coords, "水平朝向未定，放平视角或船身再看。"
    names = ("北", "东北", "东", "东南", "南", "西南", "西", "西北")
    codes = ("N", "NE", "E", "SE", "S", "SW", "W", "NW")
    index = int((yaw + 22.5) // 45) % 8
    facing = "船首朝" if surface.get("facing") == "ship" else "面向"

    def turn(target, label):
        delta = (target - yaw + 180) % 360 - 180
        angle = round(abs(delta))
        if angle == 0:
            return f"向{label}已对准"
        if angle == 180:
            return f"向{label}掉头 180°"
        return f"向{label}{'右' if delta > 0 else '左'}转 {angle}°"

    return (f"{coords}    {facing}{names[index]}（{codes[index]} {round(yaw) % 360}°）",
            turn(180, "南") + "  ·  " + turn(0, "北"))


def compass(pid=None, consume_note=False, include_planet=False):
    try:
        data = read_space(7 if consume_note else 5, 0, pid)
    except (OSError, RuntimeError, ValueError, TimeoutError):
        return {}
    previous = arrival_note(data.get("arrival"))
    route = {"arrival_note": previous} if previous else {}
    if not data.get("player"):
        return route
    lat, lon = data["player"]
    yaw = data.get("yaw")
    return {"lat": lat, "lon": lon, "yaw": yaw,
            "direction": None if yaw is None else ("N","NE","E","SE","S","SW","W","NW")[int((yaw + 22.5) // 45) % 8],
            "wander": bool(data.get("wander")), **route,
            **({"planet": data["planet"]} if include_planet and data.get("planet") else {}),
            **({"facing": data["facing"]} if data.get("facing") in ("view", "ship") else {})}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    subcommands = parser.add_subparsers(dest="action", required=True)
    subcommands.add_parser("planet").add_argument("--output", type=Path, default=ROOT / "planet-map.png")
    pin = subcommands.add_parser("pin").add_subparsers(dest="operation", required=True)
    pin.add_parser("add").add_argument("name")
    pin.add_parser("remove").add_argument("name")
    pin.add_parser("list")
    for name in ("status", "view"):
        action = subcommands.add_parser(name)
        action.add_argument("--radius", type=float, default=12.0)
        action.add_argument("--prepare-recording", action="store_true", help="Read the footprint of the current recording hold.")
        if name == "view":
            action.add_argument("--output", type=Path, default=ROOT / "visited-space.png")
    subcommands.add_parser("reset", help="Clear the map and saved profile data at the beginning of a new expedition.")
    subcommands.add_parser("save", help="Save the current visited-space map to disk for the active game profile.")
    subcommands.add_parser("reload", help="Discard unsaved strokes and reload the saved map for the active profile.")
    args = parser.parse_args()
    try:
        if args.action in ("planet", "pin"):
            from planet_map import pins_for, render
            data = read_space(6 if args.action == "planet" else 5, 0)
            if not data.get("planet"):
                raise RuntimeError("当前位置没有可用的球面罗盘。")
            pins = pins_for(ROOT / "checkpoints" / "planet-pins", data, getattr(args, "operation", "list"), getattr(args, "name", ""))
            if args.action == "planet":
                import place_memory
                memories = place_memory.marks(place_memory.read(ROOT), data["planet"])
                render(data, pins, args.output, memories=memories)
                print(args.output.resolve())
            else:
                print(json.dumps(pins, ensure_ascii=False))
            return 0
        if args.action == "reset":
            read_space(2, 0.0)
            print(json.dumps({"reset": True}))
            return 0
        if args.action == "save":
            data = read_space(3, 0.0)
            print(json.dumps({"saved": True, "area": data["area"], "stored_cells": data["stored_cells"]}))
            return 0
        if args.action == "reload":
            data = read_space(4, 0.0)
            print(json.dumps({"reloaded": True, "area": data["area"], "stored_cells": data["stored_cells"]}))
            return 0
        if not math.isfinite(args.radius) or not 6.0 <= args.radius <= 12.0:
            raise ValueError("Choose a view radius between 6 and 12 meters.")
        if args.prepare_recording:
            hold = prepare_recording_status()
            if not (hold["capture_paused"] and hold["audio_paused"] and hold["time_scale"] == 0):
                raise RuntimeError("游戏和原声还没有冻结。")
            data = read_space(1, args.radius, hold["pid"])
        else:
            data = read_space(1, args.radius)
        if args.action == "view":
            draw_sections(data, args.output)
            data["image"] = str(args.output.resolve())
        cells = data.pop("cells")
        data["nearby_cells"] = len(cells)
        if not cells:
            data["note"] = "附近没有可用的足迹记录。请用入口实景辨认来路。"
        if data.get("arrival"):
            data["来路"] = arrival_note(data["arrival"])
        data["visited_half_meter_steps_1_5_to_5_5m"] = explored_directions(cells)
        print(json.dumps(data))
    except (OSError, RuntimeError, ValueError) as error:
        parser.exit(1, f"{error}\n")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
