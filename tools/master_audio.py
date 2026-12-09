import argparse
import json
import mmap
from pathlib import Path
import struct
import sys
import time


CHANNEL = r"Local\CodexOuterWildsMasterAudio"
ROOT = Path(__file__).resolve().parent
ACTIONS = {"status": 0, "start": 1, "stop": 2}


def request(action, expected_pid=None):
    with mmap.mmap(-1, 64, tagname=CHANNEL) as bridge:
        pid = struct.unpack_from("<i", bridge, 24)[0]
        if pid <= 0 or (expected_pid is not None and pid != expected_pid):
            raise RuntimeError("The live game audio recorder was not found.")
        sequence = time.time_ns() & ~1
        if action != "status":
            struct.pack_into("<qi", bridge, 0, sequence - 1, ACTIONS[action])
            struct.pack_into("<q", bridge, 0, sequence)
        deadline = time.monotonic() + 4
        while time.monotonic() < deadline:
            ack, pid, recording, take, blocks, error = struct.unpack_from("<qiiqqi", bridge, 16)
            if action == "status" or ack == sequence:
                if error:
                    raise RuntimeError(f"Game audio capture failed (status {error}).")
                return dict(pid=pid, recording=bool(recording), blocks=blocks,
                            path=str(ROOT / f"master-audio-{take}.dsp") if take else None)
            time.sleep(0.02)
    raise RuntimeError("The game did not acknowledge the audio recording request.")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("action", choices=ACTIONS)
    parser.add_argument("--pid", type=int)
    args = parser.parse_args()
    try:
        print(json.dumps(request(args.action, args.pid)))
    except RuntimeError as error:
        print(error, file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
