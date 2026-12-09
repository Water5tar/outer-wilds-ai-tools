"""Recorded, bounded suit and scout actions. Every beat ends at a verified hold."""
import json
import math
import struct
from pathlib import Path
import tempfile

import capture_pause

INPUT = str(Path(__file__).with_name("input.exe"))
BEAT = "到达本拍时限"
GLIDE_CLOSED = "滑冰辅助已关闭。正常走路用普通移动键。"


def native_step_mode(pid, live, mode):
    """Old DLLs steer characters in modes 0 and 3. Mode 5 leaves the input axes alone."""
    if mode not in (0, 3) or live.get("iceAssistVersion") not in (1, 2) or live.get("dead"):
        return mode
    if not live.get("scout") and not live.get("iceControl"):
        return mode
    import known_bodies
    owner = pid
    try:
        with capture_pause.file_lock(known_bodies.ROOT/"checkpoints"/"known-bodies.lock", 1), known_bodies.open_running_bridge() as box:
            owner = struct.unpack_from("<i", box, 248)[0]
            hud = known_bodies.request(box, "hud", timeout=.35) if owner == pid else {}
    except (OSError, RuntimeError, struct.error):
        hud = {}
    if owner != pid:
        raise RuntimeError("游戏进程已改变。")
    # The old DLL refuses mode 5 in the ship and clears ice there already.
    # Everywhere else a character can still be standing on a surface, even in shallow water.
    if hud.get("status") != "ok":
        return 5 if live.get("iceControl") or live.get("frame") else mode
    return mode if hud.get("inside_ship") else 5


def watch_scout_support(pid, done):
    """Preserve the standing requirement when an old DLL uses the native-input mode."""
    while not done.wait(.025):
        try:
            reply = capture_pause.request("survival_status", pid, timeout=.35)
            if reply["capture_paused"]:
                return None
            if (reply["survival"].get("scout") or {}).get("grounded") is True:
                continue
            reason = "脚下已失去支撑"
        except (OSError, RuntimeError, KeyError):
            reason = "侦察兵脚下读数中断"
        capture_pause.freeze_recording(pid)
        return reason
    return None


def fail(result, message):
    result.update(ok=False, error=message)
    result.setdefault("observation", {"signals": [], "new": False})["error"] = message
    return 1, result


def require_hold():
    pid = capture_pause.current_process()[0]
    if capture_pause.recording_protocol() < 8:
        raise ValueError("当前游戏尚未加载新版舱外工具。")
    status = capture_pause.prepare_recording_status()
    if status["pid"] != pid or not status["capture_paused"] or status["checkpoint_locked"]:
        raise ValueError("请先核对当前录制冻结帧。")
    return pid


def suit(action, record, options, seconds, distance):
    if not math.isfinite(seconds) or not .1 <= seconds <= 6 or not 1 <= distance <= 8:
        raise ValueError("时长为 0.1～6 秒，安全停距为 1～8 米。")
    pid = require_hold()
    if action == "stop" and capture_pause.recording_protocol() >= 8:
        import eva
        try:
            air = eva.inspect(pid)
        except (OSError, RuntimeError, ValueError):
            air = {}
        if air.get("state") == "surface" and math.hypot(*eva.vector(air, "freeAcceleration")) > 6:
            # The old all-axis hover explicitly rejects planetary gravity.
            # Use the suit's regular, measured brake pulse for this request.
            side, ms, note = eva.brake_pulse(air)
            if side is not None:
                ms = min(ms, round(seconds*1000))
                cmd = [INPUT, "eva", str(pid), "move", eva.KEYS[side], str(ms), "0", "0"]
                rc, result = record(**{**options, "resolved_cmd": cmd, "hold_sec": 0.})
                result["eva"] = {"提示": note, "按键": eva.KEYS[side], "时长_毫秒": ms}
                return rc, result
    remaining, frame, reports = seconds, 0, []
    while remaining > .015:
        duration = min(.85, remaining)
        mode = 1 if action == "stop" else 2
        rc, result = record(**{**options, "resolved_cmd": None, "hold_sec": duration,
                              "step_control": (mode, duration, distance, frame)})
        info = result.get("survival") or {}
        reports.append({k: info.get(k) for k in ("reason", "frame", "initialVelocity", "velocity", "position",
                                                "initialLateral", "forwardSpeed", "lateralSpeed")})
        result["eva"] = {"各拍": list(reports), "坐标": "位置相对参照刚体，速度依身上右、上、前轴（米/秒）"}
        if rc:
            return rc, result
        if not result.get("capture_paused") or not info.get("reason"):
            return fail(result, "未确认本拍的舱外控制结果。")
        reason = info["reason"]
        if reason in ("悬停已稳住", "前方已到安全停距"):
            return 0, result
        if reason != BEAT or result.get("transition_ms"):
            return fail(result, reason)
        frame = info["frame"]
        remaining -= duration
    if action == "stop":
        return fail(result, "已到刹车时限，请看当前漂移速度。")
    return 0, result


def native_button(path, millis, *, mouse_only=True):
    device, _, control = (path or "").lower().partition("/")
    buttons = {"leftbutton": "left", "rightbutton": "right", "middlebutton": "middle"}
    if device == "<mouse>" and control in buttons:
        return ["hold-button", buttons[control], str(millis)]
    if not mouse_only and device == "<keyboard>" and len(control) == 1 and control.isalnum():
        return ["move", control.upper(), str(millis), "0", "0"]
    raise ValueError("当前原生绑定无法用受控按键执行，已保持冻结。")


def scout(record, options, steps):
    if not 1 <= steps <= 24:
        raise ValueError("探路拍数为 1～24。")
    pid = require_hold()

    def read(check_start=False):
        report = capture_pause.request("survival_status", pid)
        state = report["survival"].get("scout")
        if (not report["capture_paused"] or not state or not state["grounded"]
                or (check_start and not state["stable"])):
            raise ValueError("请原地站稳，再用侦察兵探路。")
        return state

    state = read(check_start=True)
    folder = Path(tempfile.mkdtemp(prefix=options["log_path"].stem + "-scout-",
                                   dir=options["log_path"].parent))
    rows = []
    last_result = {}

    def beat(label, keys, duration=.25):
        nonlocal last_result
        path = folder / (label + ".jpg")
        rc, result = record(**{**options, "shot_path": path, "resolved_cmd": [INPUT, *keys],
                               "hold_sec": 0, "step_control": (3, duration, 2., 0)})
        last_result = result
        info = result.get("survival") or {}
        if rc or result.get("shot_error") or not result.get("shot") or info.get("reason") != BEAT:
            raise ValueError(result.get("error") or result.get("cmd_stderr") or result.get("shot_error")
                             or info.get("reason") or "未取得这拍的冻结画面。")
        return read(), result

    try:
        if not state["equipped"]:
            state, _ = beat("装备", native_button(state["equip"], 90, mouse_only=False), .65)
        if not state["equipped"]:
            raise ValueError("未确认已装备手持发射器。")
        if state["launched"]:
            state, _ = beat("收回旧侦察兵", native_button(state["retrieve"], 700, mouse_only=False), .85)
            if state["launched"]:
                state, _ = beat("等候收回", ["wait", "150"], .55)
            if state["launched"]:
                raise ValueError("旧侦察兵尚未收回，已停在原地。")
        if state["photoMode"]:
            state, _ = beat("切换", native_button(state["toggle"], 80, mouse_only=False))
        if state["photoMode"] or not state["equipped"]:
            raise ValueError("未确认已切到发射模式。")
        state, result = beat("发射", native_button(state["primary"], 65))
        if not state["launched"]:
            raise ValueError("原生发射按键已结束，未看到侦察兵离手。")
        probe = state["probe"]
        for index in range(1, steps+1):
            previous = state["photos"]
            state, result = beat(f"{index:02d}", native_button(state["primary"], 65))
            if (not state["launched"] or state["probe"] != probe or state["photos"] <= previous
                    or state["photoProbe"] != probe):
                raise ValueError("监视屏未收到这次发射的新照片，已停在本拍。")
            if state["distance"] is None or state["danger"] is None:
                raise ValueError("距离标记不可读，已冻结，危险状态未知。")
            row = {"拍": index, "距离_米": round(state["distance"], 2),
                   "拍照时距离_米": round(state["photoDistance"], 2), "红三角危险": state["danger"],
                   "照片序号": state["photos"], "截图": result["shot"], "游戏时间": result["game_time"]}
            rows.append(row)
            with (folder / "沿途.jsonl").open("a", encoding="utf-8") as log:
                log.write(json.dumps(row, ensure_ascii=False) + "\n")
            if state["danger"] or state["anchored"]:
                break
        result["scout"] = {"沿途": rows, "目录": str(folder)}
        return 0, result
    except (OSError, ValueError, RuntimeError) as exc:
        last_result["scout"] = {"沿途": rows, "目录": str(folder)}
        return fail(last_result, str(exc))

