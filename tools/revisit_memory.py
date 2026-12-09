"""Surface earlier field notes after a recording hold, using only observed travel state."""
import json
import os
from pathlib import Path
import re

from capture_pause import file_lock
import field_guide
import known_bodies


def travel_state():
    try:
        with file_lock(known_bodies.ROOT / "checkpoints" / "known-bodies.lock", .15), known_bodies.open_running_bridge() as bridge:
            hud = known_bodies.request(bridge, "hud", timeout=.25)
    except (OSError, ValueError, RuntimeError):
        return "unknown"
    if hud.get("status") != "ok" or not all(isinstance(hud.get(k), bool) for k in ("inside_ship", "in_water", "grounded")):
        return "unknown"
    if hud["inside_ship"] or hud["in_water"]:
        return "transit"
    return "ground" if hud["grounded"] else "air"


def after_hold(log_path: Path, pid: int, planet=None, ground_state=None):
    # execute_interval serializes this file with the existing action lock.
    state_path = log_path.with_name(log_path.name + ".revisit.json")
    state = {}
    if state_path.exists():
        try:
            state = json.loads(state_path.read_text(encoding="utf-8"))
        except (UnicodeError, ValueError):
            pass
    first = not isinstance(state, dict) or state.get("pid") != pid
    pending = True if first else state.get("awaiting_land", False)
    travel = travel_state()
    if ground_state is not None:
        ground_state["grounded"] = travel == "ground"
    last_ground = None if first else state.get("ground_planet")
    changed_planet = bool(travel == "ground" and planet and last_ground and planet != last_ground)
    arrived = (pending or changed_planet) and travel == "ground"
    if travel == "transit":
        pending = True
    elif travel == "ground":
        pending = False
    lost_hud = travel == "unknown" and (first or not state.get("unknown_hud"))
    updated = {"pid": pid, "awaiting_land": pending, "unknown_hud": travel == "unknown"}
    if travel == "ground" and planet:
        last_ground = planet
    if last_ground:
        updated["ground_planet"] = last_ground
    reminder = None
    if first or arrived or lost_hud:
        notes = (field_guide.ROOT / "本局推理笔记.md").read_text(encoding="utf-8-sig")
        plan = re.search(r"^- \*\*重访索引\*\*[ \t]+(.+)$", notes, re.MULTILINE)
        words = plan.group(1).strip().split("、") if plan else []
        cards = field_guide.recall_cards(words, field_guide.load_entries()) if words else []
        event = "接段" if first else "换星后落脚" if changed_planet else "离船或出水后落脚" if arrived else "地面状态暂不可用"
        reminder = {"event": event,
                    "check": "先看实景。下面是上段预计沿途用到的旧卡；若眼前特征不同，用 field_guide.py recall 加可见特征查自己的图鉴。",
                    "route_cards": cards}
        if lost_hud:
            reminder["fallback"] = "本步没有地面状态，离船或上岸时请主动核对旧卡。"
    if updated != state:
        temp = state_path.with_suffix(".tmp")
        temp.write_text(json.dumps(updated), encoding="utf-8")
        os.replace(temp, state_path)
    return reminder
