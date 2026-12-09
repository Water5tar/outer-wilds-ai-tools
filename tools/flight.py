import json
import mmap
from pathlib import Path
import struct
import sys
import time

MAP=r'Local\CodexOuterWildsFlight'
PHASES={0:'idle',1:'ignition',2:'climb',3:'turning',4:'braking',5:'descent',6:'landed',7:'observe',8:'manual',9:'landing-view'}

HEIGHT_MAP = r'Local\CodexOuterWildsAltitude'
HEIGHT_VERSION = 0x414C5401
HEIGHT_ACTIONS = ('hover', 'hover-off', 'landing-view')
HEIGHT_STATES = ('定高已关闭', '正在定高', '手动升降中', '推力已用尽，留意高度',
                 '附近没有适用的星球高度参照', '定高未接管，请确认已离地、手动驾驶且推进器可用')


def open_height_channel(pid):
    box = mmap.mmap(-1, 48, tagname=HEIGHT_MAP)
    if pid <= 0 or struct.unpack_from('<ii', box) != (HEIGHT_VERSION, pid):
        box.close()
        raise RuntimeError('当前游戏未加载定高功能。下次用项目启动器正常开游戏后可用。')
    return box


def send_height_request(box, enabled):
    seq = time.time_ns() & ~1
    previous = struct.unpack_from('<q', box, 8)[0]
    seq = max(seq, (previous | 1) + 1)
    struct.pack_into('<q', box, 8, seq - 1)
    struct.pack_into('<i', box, 16, int(enabled))
    struct.pack_into('<q', box, 32, int(time.time() * 1000) + (2700 if enabled == 2 else 750))
    struct.pack_into('<q', box, 8, seq)
    return seq


class AltitudeAction:
    def __init__(self, action):
        self.action = action
        self.enabled = action == 'hover'
        self.box = None

    def prepare(self, pid):
        self.box = open_height_channel(pid)

    def run(self):
        box = self.box
        view = self.action == "landing-view"
        seq = send_height_request(box, 2 if view else self.enabled)
        until = time.monotonic() + (3.0 if view else 0.75)
        while time.monotonic() < until:
            if struct.unpack_from('<q', box, 24)[0] == seq:
                if view:
                    if struct.unpack_from('<i', box, 40)[0]:
                        return 0, '已进入原生降落视角', ''
                    return 1, '', '未能进入降落视角，请检查驾驶座和降落相机。'
                state = struct.unpack_from('<i', box, 20)[0]
                message = HEIGHT_STATES[state] if 0 <= state < len(HEIGHT_STATES) else '定高状态未知'
                if (self.enabled and state in (1, 2, 3)) or (not self.enabled and state == 0):
                    return 0, message, ''
                return 1, '', message
            time.sleep(0.01)
        if self.enabled and struct.unpack_from('<q', box, 8)[0] == seq:
            send_height_request(box, False)
        return 1, '', '游戏未及时确认定高指令。'

    def close(self):
        if self.box is not None:
            self.box.close()
            self.box = None

def route_warning(pid, since_ms):
    """Last warning raised during this action, including a hazard that passed before freeze."""
    try:
        with mmap.mmap(-1, 576, tagname=r'Local\CodexOuterWildsRoute') as box:
            for _ in range(4):
                version, owner, frame = struct.unpack_from('<iii', box)
                if (version, owner) != (0x52544501, pid):
                    return None
                when, size = struct.unpack_from('<qi', box, 304)
                if when < since_ms or not 0 < size <= 260:
                    return None
                raw = box[316:316 + size]
                if frame == struct.unpack_from('<i', box, 56)[0] == struct.unpack_from('<i', box, 8)[0]:
                    return raw.decode('utf8')
    except (OSError, ValueError, struct.error):
        return None


def sample(box):
    for _ in range(5):
        start,phase,alt,vert,horiz,lateral,heading,travel,angle,gear,touchdown=struct.unpack_from('<ii7fif',box,24)
        ended=struct.unpack_from('<i',box,80)[0]
        if (start==0 and ended==0) or (ended==start+1 and start==struct.unpack_from('<i',box,24)[0]):
            return phase,alt,vert,horiz,lateral,heading,travel,angle,gear,touchdown
    return None

def main():
    mode=sys.argv[1]
    if mode == 'height-status':
        sys.path.insert(0, str(Path(__file__).resolve().parent))
        from capture_pause import current_process
        with open_height_channel(current_process()[0]) as box:
            print(HEIGHT_STATES[struct.unpack_from('<i', box, 20)[0]])
        return 0
    if mode not in ('status','demo','land','stop'):
        raise ValueError('Expected status, demo, land, or stop')
    with mmap.mmap(-1,128,tagname=MAP) as box:
        if mode=='status':
            print(json.dumps({'cockpit':bool(struct.unpack_from('<i',box,16)[0]),'state':sample(box)}))
            return 0
        name=b''
        if mode=='demo':
            alt,radius=map(float,sys.argv[2:4])
            if not (48<=alt<=140 and 12<=radius<=36):
                raise ValueError('Altitude 48–140 m and horizontal radius 12–36 m allowed')
            logpath=Path(__file__).with_name(sys.argv[4]+'.jsonl')
        elif mode=='land':
            alt=radius=0
            name=sys.argv[2].encode('utf-8')
            if not (1<=len(name)<=40):
                raise ValueError('Destination label too long')
            logpath=Path(__file__).with_name(sys.argv[3]+'.jsonl')
        else:
            alt=radius=0
            logpath=Path(__file__).with_name('flight-stop.jsonl')
        seq=2*(time.time_ns()//2)
        began=time.monotonic()
        struct.pack_into('<qif',box,0,seq-1,{'demo':1,'land':2,'stop':0}[mode],alt)
        struct.pack_into('<f',box,20,radius)
        struct.pack_into('<i',box,84,len(name))
        box[88:88+len(name)]=name
        struct.pack_into('<q',box,0,seq)
        with logpath.open('w',encoding='utf-8') as file:
            file.write(json.dumps(dict(ms=int(time.time()*1000),event='selected',height=alt,radius=radius,name=name.decode('utf-8')))+'\n')
            previous=None
            while time.monotonic()-began<80:
                if struct.unpack_from('<q',box,72)[0]!=seq:
                    if time.monotonic()-began>3:
                        raise RuntimeError('Flight mod did not acknowledge the command')
                    time.sleep(.025)
                    continue
                reading=sample(box)
                if reading is None:
                    time.sleep(.015)
                    continue
                phase,alt,vert,horiz,lateral,heading,travel,angle,gear,touchdown=reading
                fields=dict(ms=int(time.time()*1000),t=round(time.monotonic()-began,3),phase=PHASES[phase],
                            altitude=round(alt,2),vertical_speed=round(vert,2),horizontal_speed=round(horiz,2),
                            offset=round(lateral,2),heading=round(heading,1),distance=round(travel,2),
                            heading_error=round(angle,1),contact=bool(gear),touchdown_speed=round(touchdown,2))
                line=json.dumps(fields)
                file.write(line+'\n')
                file.flush()
                if phase!=previous:
                    print(line,flush=True)
                    previous=phase
                if phase>=6:
                    return 0 if phase in (6,9) or mode=='stop' else 1
                time.sleep(0.04)
    raise RuntimeError('Flight timed out')

if __name__=='__main__':
    try:
        sys.exit(main())
    except (RuntimeError,ValueError,PermissionError) as exc:
        print(str(exc),file=sys.stderr)
        sys.exit(1)


