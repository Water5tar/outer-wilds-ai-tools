"""Continue one player-selected jump across individually verified recording intervals."""
from pathlib import Path
import subprocess

import capture_pause
import known_bodies


class KeyboardJump:
    """The already-running older mod can measure a landing and report ground contact."""

    def __init__(self, pid, distance):
        self.pid = pid
        self.distance = distance
        self.child = None
        self.outcome = None

    def prepare(self):
        if capture_pause.current_process()[0] != self.pid:
            raise RuntimeError("游戏接点已经改变。")

    def run(self):
        if self.outcome is not None:
            return self.outcome
        if self.child is None:
            self.child = subprocess.Popen(
                [str(Path(__file__).with_name("input.exe")), "jump-keys", str(self.pid), str(self.distance)],
                stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True,
                encoding="utf-8", errors="replace", creationflags=subprocess.CREATE_NO_WINDOW)
        try:
            code = self.child.wait(timeout=.86)
        except subprocess.TimeoutExpired:
            return 0, "", ""
        self.outcome = code, self.child.stdout.read().strip(), self.child.stderr.read().strip()
        return self.outcome

    def close(self):
        # The interval owns only its recording resources. The outer jump owns the keys.
        pass

    def release(self):
        if self.child is not None:
            self.child.stdin.close()
            self.child.wait(timeout=8)
            self.child.stdout.close()
            self.child.stderr.close()

    def contact(self):
        with capture_pause.file_lock(known_bodies.ROOT/"checkpoints"/"known-bodies.lock", 1):
            with known_bodies.open_running_bridge() as bridge:
                reading = known_bodies.request(bridge, "hud")
        if reading.get("status") != "ok" or reading.get("inside_ship"):
            return "现场状态已改变，请看当前帧。"
        if reading.get("in_water") and not reading.get("grounded"):
            return "这次跳跃已入水。"
        return None


def record_jump(point, interval, **options):
    pid = capture_pause.current_process()[0]
    protocol = capture_pause.recording_protocol()
    options["open_terrain"] = False
    parts = []
    keyboard = None

    def record(runner):
        if capture_pause.current_process()[0] != pid:
            raise RuntimeError("游戏进程已改变，跳跃已结束。")
        rc, result = interval(jump_runner=runner, **options)
        parts.append(result)
        return rc, result

    def finish(rc, result):
        result.update(intervals=len(parts), dsp_dur=round(sum(p["dsp_dur"] for p in parts), 3),
                      wall_dur=round(sum(p["wall_dur"] for p in parts), 3),
                      max_step_sec=max(max(p["dsp_dur"], p["wall_dur"]) for p in parts))
        return rc, result

    if protocol < 6:
        if abs(point.x-.5) > .08:
            raise ValueError("当前进程用按键连跳。请先把想落脚的位置转到画面横向中央，再点它起跳。")
        measure = type(point)("assess", 7, point.x, point.y, 0., 0.)
        rc, result = record(measure)
        reading = result.get("landing_reading") or {}
        if rc or not reading.get("当前着地") or "提示" in reading or result.get("transition_ms"):
            return finish(rc, result)
        keyboard = KeyboardJump(pid, reading["距所选落点_水平米"])

    try:
        for _ in range(8):
            rc, result = record(keyboard or point)
            if rc or result.get("transition_ms") or result.get("walking_stop") or result.get("checkpoint_locked"):
                break
            if keyboard:
                contact = keyboard.contact()
                if contact or keyboard.child.poll() is not None:
                    # A child may finish while this interval's footage is being checked.
                    code, status, error = keyboard.run() if keyboard.child.poll() is not None else (0, "", "")
                    rc = code
                    if error:
                        result["cmd_stderr"] = error
                    result["landing_reading"] = {"提示": contact or {
                        "landed": "脚下重新有了支撑，看看落在哪儿。",
                        "inspect": "已交回操作，看这一帧再选下一步。"
                    }.get(status, status or "请看当前帧。")}
                    break
            elif not (result.get("landing_reading") or {}).get("继续本跳"):
                break
            else:
                point.continuation = True
                point.landing_reading = None
        else:
            result["landing_reading"] = {"提示": "已交回操作，看这一帧再选下一步。"}
        result["ok"] = not rc
        return finish(rc, result)
    finally:
        if keyboard:
            keyboard.release()
