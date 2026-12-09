import argparse
import json
import mmap
from pathlib import Path
import struct
import sys
import time

ROOT = Path(__file__).resolve().parent
sys.path.insert(0, str(ROOT))
from capture_pause import file_lock


CAPACITY = 65536
PAYLOAD_OFFSET = 24
CHANNEL = r"Local\CodexOuterWildsInteractionSphere"
REQUEST_LOCK = ROOT / "checkpoints" / "nearby-request.lock"


def read(pid_expected=None, timeout=2):
    deadline = time.monotonic() + timeout
    with mmap.mmap(-1, CAPACITY, tagname=CHANNEL) as bridge:
        pid = struct.unpack_from("<i", bridge, 16)[0]
        if pid == 0 or pid_expected is not None and pid != pid_expected:
            raise RuntimeError("The 20-meter interaction scanner is not loaded in the live game.")
        with file_lock(REQUEST_LOCK, timeout):
            sequence, _, initial_served, current_pid, token = struct.unpack_from("<qiiii", bridge)
            if current_pid != pid:
                raise RuntimeError("The game session changed before the interaction scan.")
            next_token = 1 if token <= 0 or token >= 0x7fffffff else token + 1
            struct.pack_into("<i", bridge, 20, next_token)
            while time.monotonic() < deadline:
                current, length, served, current_pid = struct.unpack_from("<qiii", bridge)
                if current_pid != pid:
                    raise RuntimeError("The game session changed during the interaction scan.")
                legacy = initial_served == 0 and served == 0
                if current != sequence and not (current & 1) and (served == next_token or legacy):
                    data = bridge[PAYLOAD_OFFSET:PAYLOAD_OFFSET + length] if 0 < length <= CAPACITY - PAYLOAD_OFFSET else None
                    if struct.unpack_from("<q", bridge)[0] == current and struct.unpack_from("<i", bridge, 16)[0] == pid:
                        if data is None:
                            raise RuntimeError("The interaction scanner response exceeded its channel capacity.")
                        snapshot = json.loads(data)
                        if not snapshot.get("visible_only"):
                            return {"ready": False, "radius": 20, "targets": [], "state": "older_mod"}
                        return snapshot
                time.sleep(0.025)
    raise RuntimeError("The game hasn't published a fresh interaction scan.")


def unseen_hint(pid):
    try:
        snapshot = read(pid, 0.8)
    except (OSError, RuntimeError, ValueError):
        return None
    if not snapshot.get("visible_only") or not snapshot.get("ready"):
        return None
    hits = [item for item in snapshot["targets"] if item.get("seen") is False
            and item["kind"] in ("read", "talk", "nomai_text") and 0 <= item["meters"] <= 20]
    if not hits:
        return None
    item = min(hits, key=lambda one: one["meters"])
    axes = [(item["right_m"], "右", "左"), (item["forward_m"], "前", "后"), (item["up_m"], "上", "下")]
    value, pos, neg = max(axes, key=lambda axis: abs(axis[0]))
    return {"count": len(hits), "nearest": item["kind"], "meters": round(item["meters"],1), "direction": pos if value >= 0 else neg}


def main():
    parser = argparse.ArgumentParser(description="List interaction candidates within 20 meters of the player (or live mod radius).")
    parser.add_argument("--unseen", action="store_true", help="Only include targets explicitly marked unseen.")
    args = parser.parse_args()
    try:
        snapshot = read()
        if args.unseen:
            targets = snapshot["targets"]
            snapshot = dict(snapshot, total_targets=len(targets),
                            targets=[t for t in targets if t.get("seen") is False])
        print(json.dumps(snapshot, indent=2))
    except RuntimeError as error:
        print(error, file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
