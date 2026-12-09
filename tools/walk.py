import ctypes
from ctypes import wintypes
import json
import mmap
from pathlib import Path
import struct
import sys
import time

root = Path(__file__).parent
user32 = ctypes.WinDLL('user32', use_last_error=True)
user32.GetForegroundWindow.restype = wintypes.HWND
user32.GetWindowThreadProcessId.argtypes = (wintypes.HWND, ctypes.POINTER(wintypes.DWORD))
user32.MapVirtualKeyW.argtypes = (wintypes.UINT, wintypes.UINT)

class KeyboardInput(ctypes.Structure):
    _fields_ = [('key', wintypes.WORD), ('scan', wintypes.WORD),
                ('flags', wintypes.DWORD), ('time', wintypes.DWORD),
                ('info', ctypes.c_size_t)]

class MouseInput(ctypes.Structure):
    _fields_ = [('x', wintypes.LONG), ('y', wintypes.LONG), ('data', wintypes.DWORD),
                ('flags', wintypes.DWORD), ('time', wintypes.DWORD), ('info', ctypes.c_size_t)]

class Payload(ctypes.Union):
    _fields_ = [('keyboard', KeyboardInput), ('mouse', MouseInput)]

class Input(ctypes.Structure):
    _fields_ = [('kind', wintypes.DWORD), ('payload', Payload)]

user32.SendInput.argtypes = (wintypes.UINT, ctypes.POINTER(Input), ctypes.c_int)
user32.SendInput.restype = wintypes.UINT

def event(name, detail=None):
    row = {'ms': round(time.time()*1000), 'event': name}
    if detail is not None:
        row['value'] = detail
    line = json.dumps(row, ensure_ascii=False)
    print(line, flush=True)
    with (root/'walk-events.jsonl').open('a', encoding='utf-8') as log:
        log.write(line+'\n')

class Bridge:
    def __init__(self, pid=0):
        self.pid = pid
        self.motion = mmap.mmap(-1, 64, tagname=r'Local\CodexOuterWildsFeedback', access=mmap.ACCESS_READ)
        self.prompts = mmap.mmap(-1, 4096, tagname=r'Local\CodexOuterWildsVisiblePrompts', access=mmap.ACCESS_READ)
        self.camera = None
        self.keys = set()
        self.last_prompt = None
        self.ground_seen = None
        self.frame = None
        self.fresh = time.monotonic()

    def state(self):
        for _ in range(4):
            seq, frame, ready, grounded, speed = struct.unpack_from('<qiiif', self.motion)
            if seq and not seq&1 and seq==struct.unpack_from('<q', self.motion)[0]:
                break
        else:
            raise RuntimeError('No live game feedback')
        for _ in range(4):
            seq, length = struct.unpack_from('<qi', self.prompts)
            if seq&1 or length<0 or length>4080:
                continue
            raw = self.prompts[16:16+length]
            if seq==struct.unpack_from('<q', self.prompts)[0]:
                break
        else:
            raw = b''
        prompts = raw.decode('utf-8').splitlines()
        if frame != self.frame:
            self.fresh = time.monotonic()
            self.frame = frame
        return bool(ready), bool(grounded), max(0.0, speed), prompts

    def live(self):
        if not self.has_focus():
            raise RuntimeError('Game lost foreground')
        ready, grounded, speed, prompts = self.state()
        if not ready or time.monotonic()-self.fresh > 0.3:
            raise RuntimeError('Player input unavailable')
        if prompts != self.last_prompt:
            event('visible_prompts',prompts)
            self.last_prompt = prompts
        return grounded, speed, prompts

    def has_focus(self):
        owner = wintypes.DWORD()
        user32.GetWindowThreadProcessId(user32.GetForegroundWindow(), ctypes.byref(owner))
        return owner.value == self.pid

    def key(self, name, pressed):
        if pressed and not self.has_focus():
            raise RuntimeError('Game lost foreground before key press')
        if pressed== (name in self.keys):
            return
        scan = user32.MapVirtualKeyW({'W':0x57, 'A':0x41, 'D':0x44, 'S':0x53, 'SPACE':0x20, 'E':0x45}[name],0)
        item = Input(kind=1, payload=Payload(keyboard=KeyboardInput(0,scan,8 if pressed else 10,0,0)))
        if user32.SendInput(1, ctypes.byref(item), ctypes.sizeof(item)) != 1:
            raise ctypes.WinError(ctypes.get_last_error())
        if pressed:
            self.keys.add(name)
        else:
            self.keys.remove(name)

    def turn(self, milliseconds, dx, dy):
        if self.camera is None:
            self.camera = mmap.mmap(-1, 64, tagname=r'Local\CodexOuterWildsCamera')
        command = (time.time_ns()//2)*2
        struct.pack_into('<qfff', self.camera, 0, command-1, milliseconds, dx, dy)
        struct.pack_into('<q', self.camera, 0, command)
        return command

    def done_turn(self, command):
        return command==struct.unpack_from('<q',self.camera,32)[0]

def run(bridge, plan):
    event('run_start')
    bridge.live()
    try:
        for step in plan:
            mode = step['mode']
            note = step.get('note')
            seconds = step.get('seconds', 4.0)
            advance = mode not in ('turn','interact')
            bridge.key('W', advance)
            start = last = time.monotonic()
            distance, stalled, airborne = 0.0, 0.0, False
            command = 0
            if 'turn' in step:
                length, dx, dy = step['turn']
                command = bridge.turn(length,dx,dy)
            event(mode, note)
            if mode == 'interact':
                _,_,prompts = bridge.live()
                if not any(step['match'] in p for p in prompts):
                    raise RuntimeError('Expected visible interaction prompt is absent')
                bridge.key('E',True)
                time.sleep(0.09)
                bridge.key('E',False)
                break
            if mode == 'jump':
                grounded,_,prompts = bridge.live()
                if not grounded or not any('跳跃' in p for p in prompts):
                    raise RuntimeError('Jump is gated by the displayed tutorial and grounded feedback')
                bridge.key('SPACE',True)

            while True:
                ground, speed, prompts = bridge.live()
                now = time.monotonic()
                duration, dt = now-start, now-last
                last = now
                distance += min(dt,0.05)*min(speed,15.0)
                stalled = stalled+dt if ground and speed<0.35 else 0.0

                if mode=='turn' and bridge.done_turn(command):
                    break
                if mode=='walk':
                    if 'meters' in step and distance>=step['meters'] and (not command or bridge.done_turn(command)):
                        break
                    if 'prompt' in step and any(step['prompt'] in p for p in prompts) and (not command or bridge.done_turn(command)):
                        break
                    if not ('meters' in step or 'prompt' in step) and duration>=seconds:
                        break
                    if stalled>step.get('stall',0.55) and duration>0.6:
                        raise RuntimeError('Forward input stalled on contact')
                if mode=='approach_jump':
                    if stalled>0.16 and any('跳跃' in text for text in prompts) and (not command or bridge.done_turn(command)):
                        event('ledge_reached', '屏幕提示跳跃，地面前进受阻')
                        break
                if mode=='jump':
                    if duration>=step.get('charge',0.48) and 'SPACE' in bridge.keys:
                        bridge.key('SPACE',False)
                        event('jump_release')
                    if 'SPACE' not in bridge.keys:
                        if not ground and not airborne:
                            airborne=True
                            event('airborne')
                        if airborne and ground:
                            event('landed')
                            break
                if duration>seconds:
                    raise RuntimeError(f'{mode} ended without expected feedback')
                time.sleep(0.008)
            event('phase_end', {'mode':mode,'seconds':round(time.monotonic()-start,2),'travel':round(distance,1)})
    finally:
        for name in tuple(bridge.keys):
            bridge.key(name,False)
        event('run_end')

def main():
    if sys.argv[1] == 'status':
        ready, grounded, speed, prompts = Bridge().state()
        print(json.dumps(dict(ready=ready, ground=grounded, speed=round(speed,1), prompts=prompts),
                         ensure_ascii=False))
    else:
        bridge = Bridge(int(sys.argv[2]))
        plan = json.loads(Path(sys.argv[3]).read_text(encoding='utf-8-sig'))
        run(bridge, plan)

if __name__ == '__main__':
    try:
        main()
    except Exception as error:
        print(str(error),file=sys.stderr)
        sys.exit(1)
