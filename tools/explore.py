import argparse
import json
import mmap
from pathlib import Path
import struct
import time


ROOT = Path(__file__).parent
STATES = {0:'idle', 2:'walking', 5:'unavailable', 6:'stopped', 7:'blocked', 8:'junction', 9:'familiar_ground'}


def sample(box):
    for _ in range(5):
        stamp, state, left, right, distance, speed, still, plans, jumps, ms, end = struct.unpack_from('<ii5f4i', box)
        if stamp == 0 and end == 0:
            return {'state':'idle'}
        if end == stamp + 1 and struct.unpack_from('<i', box)[0] == stamp:
            row = dict(ms=time.time_ns() // 1000000, state=STATES.get(state,str(state)),
                       distance=round(distance,2), speed=round(speed,2), longest_slow_s=round(still,3),
                       plans=plans, jumps=jumps, planner_ms=ms)
            if state == 8:
                row['turn_degrees'] = [round(left,1), round(right,1)]
            return row
    return None


def issue(action, x, y):
    if not (.015 < x < .985 and .02 < y < .98):
        raise ValueError('Select a direction inside the visible viewport.')
    with mmap.mmap(-1, 80, tagname=r'Local\CodexOuterWildsPoint') as box:
        order = time.time_ns() // 2 * 2
        struct.pack_into('<qi4f',box,0,order-1,action,x,y,0.,0.)
        struct.pack_into('<q',box,0,order)
        end = time.monotonic() + 3
        while time.monotonic() < end:
            if struct.unpack_from('<q',box,48)[0] == order:
                result = struct.unpack_from('<i',box,28)[0]
                print(json.dumps({'status':STATES.get(result,str(result))}),flush=True)
                return 0 if result in (2,6) else 1
            time.sleep(.02)
    raise RuntimeError('Navigation module did not acknowledge the command.')


def watch(box, name):
    log = ROOT / (name + '.jsonl')
    end = time.monotonic() + 180
    moving = False
    with log.open('x',encoding='utf-8') as file:
        while time.monotonic() < end:
            row = sample(box)
            if row:
                moving = moving or row['state'] == 'walking'
                if moving:
                    line = json.dumps(row)
                    file.write(line + '\n')
                    file.flush()
                    if row['state'] != 'walking':
                        print(line,flush=True)
                        return
            time.sleep(.075)
    raise RuntimeError('No completed exploration segment during the observation period.')


def main():
    parser = argparse.ArgumentParser()
    options = parser.add_subparsers(dest='action',required=True)
    for name in ('go','choose'):
        command = options.add_parser(name)
        command.add_argument('x',type=float,nargs='?',default=.5)
        command.add_argument('y',type=float,nargs='?',default=.5)
    options.add_parser('stop')
    options.add_parser('status')
    options.add_parser('watch').add_argument('name')
    args = parser.parse_args()
    if args.action in ('go','choose','stop'):
        return issue({'go':4,'choose':5,'stop':0}[args.action],getattr(args,'x',.5),getattr(args,'y',.5))
    with mmap.mmap(-1,64,tagname=r'Local\CodexOuterWildsExplore',access=mmap.ACCESS_READ) as box:
        if args.action == 'watch':
            watch(box,args.name)
        else:
            print(json.dumps(sample(box)))
    return 0


if __name__ == '__main__':
    raise SystemExit(main())
