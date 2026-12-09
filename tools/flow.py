import json
import math
import mmap
from pathlib import Path
import struct
import sys
import time

root=Path(__file__).parent

def main():
    args=sys.argv[1:]
    if len(args)==3 and args[0]=='ahead':
        x=y=0.5
        limit=float(args[1])
        log_name=args[2]
    elif len(args)==4:
        x,y,limit=map(float,args[:3])
        log_name=args[3]
    else:
        raise ValueError('Expected ahead meters log-name, or x y meters log-name')
    if not (0<x<1 and 0<y<1 and 5<=limit<=105):
        raise ValueError('Expected viewport x/y and a 5–105 m travel budget')
    path=root/(log_name+'.jsonl')
    with mmap.mmap(-1,80,tagname=r'Local\CodexOuterWildsPoint') as channel, path.open('w',encoding='utf-8') as log:
        seq=(time.time_ns()//2)*2
        base=time.monotonic()
        print(f'One route selection at ({x}, {y}), travel budget {limit} m',flush=True)
        struct.pack_into('<qi4f',channel,0,seq-1,3,x,y,limit,0)
        struct.pack_into('<q',channel,0,seq)
        log.write(json.dumps(dict(ms=int(time.time()*1000), event='selected',x=x,y=y,limit=limit))+'\n')
        previous=None
        while time.monotonic()-base<35:
            ack=struct.unpack_from('<q',channel,48)[0]
            if ack==seq:
                phase=struct.unpack_from('<i',channel,28)[0]
                solve_ms=struct.unpack_from('<i',channel,36)[0]
                meters,speed,still,plans,jumps,stage=struct.unpack_from('<fffiii',channel,56)
                row=dict(ms=int(time.time()*1000), t=round(time.monotonic()-base,3),
                         phase=phase,meters=round(meters,2),speed=round(speed,2),
                         longest_slow_s=round(still,3),plans=plans,jumps=jumps,stage=stage,solve_ms=solve_ms)
                line=json.dumps(row)
                log.write(line+'\n')
                key=(phase,stage,jumps)
                if key!=previous:
                    print(line,flush=True)
                    previous=key
                if phase>=3:
                    return 0 if phase==3 else 1
            elif time.monotonic()-base>3:
                raise RuntimeError('No acknowledgement from the navigation module')
            time.sleep(0.04)
    raise RuntimeError('Navigation timed out')

if __name__=='__main__':
    try:
        sys.exit(main())
    except (ValueError,RuntimeError,PermissionError) as err:
        print(err,file=sys.stderr)
        sys.exit(1)
