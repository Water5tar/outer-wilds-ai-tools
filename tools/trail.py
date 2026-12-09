import json
import math
import mmap
from pathlib import Path
import struct
import sys
import time

ROOT = Path(__file__).parent
SIZE = 128 + 2048 * 12
CHANNEL = r'Local\CodexOuterWildsTrail'


def command(channel, kind, points=()):
    request = time.time_ns() // 2 * 2
    struct.pack_into('<qii', channel, 0, request - 1, kind, len(points))
    for i, point in enumerate(points):
        struct.pack_into('<3f', channel, 128 + i * 12, *point)
    struct.pack_into('<q', channel, 0, request)
    deadline = time.monotonic() + 3
    while time.monotonic() < deadline:
        if struct.unpack_from('<q', channel, 16)[0] == request:
            return
        time.sleep(.02)
    raise RuntimeError('Game trail bridge did not respond.')


def reading(channel):
    for _ in range(3):
        before, valid, x, y, z, xf, yf, zf, ground, phase, index, after = struct.unpack_from('<ii6fiiii', channel, 32)
        if before and before + 1 == after and before == struct.unpack_from('<i', channel, 32)[0]:
            if valid:
                return dict(ms=time.time_ns() // 1000000, p=[x, y, z], f=[xf, yf, zf],
                            grounded=bool(ground), phase=phase, index=index)
            return None
    return None


def capture(channel, name):
    stop = ROOT / (name + '.stop')
    path = ROOT / (name + '.jsonl')
    if stop.exists() or path.exists():
        raise ValueError('Choose a new recording name.')
    command(channel, 1)
    deadline = time.monotonic() + 900
    latest = None
    with path.open('w', encoding='utf-8') as output:
        while time.monotonic() < deadline and not stop.exists():
            row = reading(channel)
            if row is not None and (latest is None or math.dist(row['p'], latest) >= .22):
                output.write(json.dumps(row) + '\n')
                output.flush()
                latest = row['p']
            time.sleep(.06)


def play(channel, file):
    points = json.loads(Path(file).read_text(encoding='utf-8-sig'))
    if not 2 <= len(points) <= 2048:
        raise ValueError('Route requires between 2 and 2048 surveyed points.')
    command(channel, 2, points)
    began = time.monotonic()
    while time.monotonic() - began < 2:
        row = reading(channel)
        if row and row['phase'] == 2:
            break
        time.sleep(.03)
    else:
        raise RuntimeError('Route not started. Check the live position and game focus.')
    previous = None
    with mmap.mmap(-1, 80, tagname=r'Local\CodexOuterWildsPoint', access=mmap.ACCESS_READ) as motion:
        while time.monotonic() - began < 165:
            if row:
                phase = struct.unpack_from('<i', motion, 28)[0]
                distance, speed, still, plans, jumps = struct.unpack_from('<3fii', motion, 56)
                row.update(result=phase, distance=round(distance, 2), speed=round(speed, 2),
                           slow_s=round(still, 3), plans=plans, jumps=jumps)
                if row['index'] != previous or row['phase'] != 2:
                    print(json.dumps(row), flush=True)
                    previous = row['index']
                if row['phase'] != 2:
                    return 0 if phase == 3 and row['index'] == len(points) - 1 else 1
            time.sleep(.065)
            row = reading(channel)
    raise RuntimeError('Route telemetry timed out.')


if __name__ == '__main__':
    action, *args = sys.argv[1:]
    with mmap.mmap(-1, SIZE, tagname=CHANNEL) as box:
        if action == 'capture':
            capture(box, args[0])
        elif action == 'pose':
            print(json.dumps(reading(box)))
        elif action == 'play':
            sys.exit(play(box, args[0]))
        else:
            raise ValueError('Use capture, pose or play.')
