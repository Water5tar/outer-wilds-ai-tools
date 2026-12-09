"""Feed the game's regular movement keys from measured suit velocity on slippery ground."""
import math
from pathlib import Path
import subprocess
import time

import win32api
import win32gui
import win32process

import capture_pause


SCANS = {"W":0x11, "S":0x1f, "A":0x1e, "D":0x20, "SHIFT":0x2a, "CTRL":0x1d}
# In the first bridge version this mode runs the ordinary collision and footing
# checks without feeding the movement stick through a second speed controller.
NATIVE_GROUND_STEP = 5


def plan(command):
    if not command or len(command) < 2 or Path(command[0]).name.lower() != "input.exe":
        return None
    mode, *args = command[1:]
    if mode in ("button", "hold-button") and len(args) == (1 if mode == "button" else 2):
        return set(), .12 if mode == "button" else int(args[1])/1000, command
    if mode not in ("move", "aim") or len(args) != 4:
        return None
    keys = set(args[0].upper().split("+")) - {"-"}
    # Leave jump charges and composite tool interactions to the native runner.
    if not keys <= (SCANS.keys() | {"4", "Q", "F"}):
        return None
    keep = sorted(keys - SCANS.keys())
    child = [command[0], mode, "+".join(keep) or "-", *args[1:]] if keep or int(args[2]) or int(args[3]) else None
    return keys, int(args[1])/1000, child


def feedback(intent, velocity, grounded):
    side = int("D" in intent) - int("A" in intent)
    forward = int("W" in intent)
    limit = 2.0 / max(1, math.hypot(side, forward))
    # Sideways input belongs to the player. Airborne drift is damped by the
    # suit's analogue controller; tapping the opposite key fights that controller.
    want = intent & {"A", "D"}
    if velocity[2] > forward*limit + .32:
        want.add("S")
    elif velocity[2] < forward*limit - .32:
        want.add("W")
    if "SHIFT" in intent or "CTRL" in intent:
        want.update(intent & {"SHIFT","CTRL"})
    elif not grounded and velocity[1] < -.65:
        want.add("SHIFT")
    return want


def legacy_ground_walk(live, explicit, keys):
    return (not explicit and live.get("iceAssistVersion") == 1
            and live.get("iceControl") and (live.get("scout") or {}).get("grounded") is True
            and not (keys & {"SHIFT", "CTRL"}))


class Drive:
    def __init__(self, pid, plan, until_hold, legacy_ground=False):
        self.pid = pid
        self.intent, self.seconds, self.child = plan
        self.until_hold = until_hold
        self.down = set()
        self.side_presses = {"A": 0, "D": 0}
        self.samples = self.brakes = 0
        self.peak = 0.
        self.legacy_ground = legacy_ground
        self.started_fast = False
        self.stop_reason = None

    def keys(self, wanted):
        for k in list(self.down - wanted):
            win32api.keybd_event(0, SCANS[k], 10, 0)
            self.down.remove(k)
        for k in sorted(wanted - self.down):
            win32api.keybd_event(0, SCANS[k], 8, 0)
            self.down.add(k)
            if k in self.side_presses:
                self.side_presses[k] += 1

    def movement_keys(self, velocity, grounded):
        # With the old bridge a grippy low-gravity floor can also be labelled ice.
        # Looking around on that floor should not turn small measured drift into footsteps.
        if self.legacy_ground and grounded and not self.intent & SCANS.keys() and abs(velocity[2]) <= 2.32:
            return set()
        return feedback(self.intent, velocity, grounded)

    def run(self):
        proc = None
        started = time.monotonic()
        try:
            while True:
                if win32process.GetWindowThreadProcessId(win32gui.GetForegroundWindow())[1] != self.pid:
                    raise RuntimeError("游戏失去前台，已结束控速。")
                r = capture_pause.request("survival_status",self.pid,timeout=.30)
                if r["capture_paused"]: break
                info = r["survival"]
                scout = info.get("scout") or {}
                v = info.get("velocity")
                if info.get("dead") or v is None or "grounded" not in scout:
                    raise RuntimeError("当前已失去冰面控速或角色读数，已收步。")
                speed = math.hypot(v[0], v[2])
                if self.legacy_ground:
                    if not scout["grounded"]:
                        self.stop_reason = "脚下已失去支撑，先看下一拍。"
                    elif info.get("iceControl") and speed > 3.5 and not self.started_fast:
                        self.stop_reason = "滑速超过 3.5 米/秒，先刹稳再走。"
                    if self.stop_reason:
                        capture_pause.freeze_recording(self.pid)
                        break
                    if speed < 2.5:
                        self.started_fast = False
                if self.until_hold and not info.get("iceControl"):
                    raise RuntimeError("当前已离开可控速的路段，已收步。")
                elapsed = time.monotonic()-started
                if elapsed >= (1.24 if self.until_hold else self.seconds) and (not proc or proc.poll() is not None):
                    break
                wanted = (self.movement_keys(v,scout["grounded"]) if info.get("iceControl")
                          else self.intent & SCANS.keys())
                self.keys(wanted)
                self.samples += 1
                self.brakes += int("S" in wanted)
                self.peak = max(self.peak,math.hypot(v[0],v[2]))
                if self.child and proc is None:
                    proc = subprocess.Popen(self.child,stdout=subprocess.PIPE,stderr=subprocess.PIPE)
                time.sleep(.008)
            if proc:
                out,err = proc.communicate(timeout=.4)
                return proc.returncode,out.decode("utf-8","replace"),err.decode("utf-8","replace")
            return 0,"",""
        except BaseException:
            self.keys(set())
            raise
        finally:
            if proc and proc.poll() is None:
                # input.exe also watches the freeze and releases any held tool key on exit.
                capture_pause.freeze_recording(self.pid)
                proc.wait(timeout=1.)

    def arm(self, prior):
        v = prior.get("velocity")
        grounded = (prior.get("scout") or {}).get("grounded")
        if v is not None and grounded is not None and prior.get("iceControl"):
            self.started_fast = math.hypot(v[0], v[2]) > 3.5
            if win32process.GetWindowThreadProcessId(win32gui.GetForegroundWindow())[1] != self.pid:
                raise RuntimeError("开始控速前游戏已失去前台。")
            self.keys(self.movement_keys(v, grounded))

    def close(self):
        self.keys(set())
