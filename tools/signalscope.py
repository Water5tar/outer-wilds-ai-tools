"""Signalscope status, gradual target sweep, and horizontal blind scan."""

from __future__ import annotations

import argparse
from functools import wraps
import json
import math
import mmap
from pathlib import Path
import struct
import subprocess
import sys
import time
from typing import Any

ROOT = Path(__file__).resolve().parent
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

import capture_pause
import master_audio
from visited_space import compass
from capture_pause import file_lock  # noqa: E402

CHANNEL = r"Local\CodexOuterWildsSignalscope"
CAPACITY = 65536
PAYLOAD_OFFSET = 36
ACTION_STATUS = 1
CAMERA_CHANNEL = r"Local\CodexOuterWildsCamera"
UNITS_PER_360_DEG = 1855
UNITS_PER_DEG = UNITS_PER_360_DEG / 360.0
DEFAULT_SCAN_DURATION = 4.0
SECTORS = (
    ("正前方(0°)", "保持正前方附近微调"),
    ("右前方(+45°)", "向右转约 45°（约 input.exe aim - 400 232 0）"),
    ("右侧(+90°)", "向右转约 90°（约 input.exe aim - 600 465 0）"),
    ("右后方(+135°)", "向右转约 135°（约 input.exe aim - 750 696 0）"),
    ("正后方(180°)", "向后转约 180°（约 input.exe aim - 900 928 0）"),
    ("左后方(-135°)", "向左转约 135°（约 input.exe aim - 750 -696 0）"),
    ("左侧(-90°)", "向左转约 90°（约 input.exe aim - 600 -465 0）"),
    ("左前方(-45°)", "向左转约 45°（约 input.exe aim - 400 -232 0）"),
)


def configure_stdio() -> None:
    for stream in (sys.stdout, sys.stderr):
        if hasattr(stream, "reconfigure"):
            try:
                stream.reconfigure(encoding="utf-8", errors="replace")
            except Exception:
                pass


def query_signalscope(action: int, target_index: int = 0, timeout_sec: float = 3.0) -> tuple[int, dict[str, Any]]:
    if action != ACTION_STATUS:
        raise ValueError("Only ACTION_STATUS queries are supported.")
    with file_lock(ROOT / "checkpoints" / "signalscope.lock", 5.0), mmap.mmap(
        -1, CAPACITY, tagname=CHANNEL
    ) as box:
        pid = struct.unpack_from("<i", box, 24)[0]
        if not pid:
            raise RuntimeError(
                "Signalscope assist is unavailable. Launch Outer Wilds via OWML with the updated mod first."
            )

        req_id = time.time_ns() & ~1
        struct.pack_into("<qii", box, 0, req_id - 1, action, target_index)
        struct.pack_into("<q", box, 0, req_id)

        deadline = time.monotonic() + timeout_sec
        while time.monotonic() < deadline:
            ack_id, cur_pid, status_code, payload_len = struct.unpack_from("<qiii", box, 16)
            if ack_id != req_id:
                time.sleep(0.02)
                continue
            if cur_pid != pid:
                raise RuntimeError("The game session exited while reading signalscope.")
            raw = box[PAYLOAD_OFFSET : PAYLOAD_OFFSET + max(0, min(payload_len, CAPACITY - PAYLOAD_OFFSET))]
            data = json.loads(raw.decode("utf-8")) if raw else {}
            return status_code, data

    raise RuntimeError("Timed out waiting for signalscope assist response.")


def signal_level(value: float) -> str:
    for threshold, label in ((0.15, "无明显信号"), (0.40, "微弱"), (0.72, "中等"), (0.92, "较强")):
        if value < threshold:
            return label
    return "已对准（绿圈）"


def strength(signal: dict) -> float:
    return float(signal.get("strength") or 0.0)


def friendly_error(msg: str | None) -> str:
    if msg and "not in character/scope mode" in msg.lower():
        return ("当前在飞船驾驶座内（船载信号镜固定在机头，步行信号镜脚本不可用）。"
                "请先按空格匹配星球速度稳住船身，保持按 Y 开启船载信号镜、1/4 切频段，"
                "直接用 input.exe aim 缓慢转动飞船机头上下左右看挡风玻璃上的白半圆合拢成绿圈。")
    return msg or "Signalscope query failed."


def report_action_errors(action):
    @wraps(action)
    def run(*args, **kwargs):
        try:
            return action(*args, **kwargs)
        except (OSError, RuntimeError, ValueError) as exc:
            return {"ok": False, "error": friendly_error(str(exc))}
    return run


def sanitize_status(raw: dict) -> dict:
    if not raw.get("ok"):
        result = {"ok": False, "error": friendly_error(raw.get("error"))}
        if "status_code" in raw:
            result["status_code"] = raw["status_code"]
        return result
    strongest = max(raw.get("signals") or [], key=strength, default={})
    peak = strength(strongest)
    aligned = None
    if peak >= 0.92:
        known = bool(strongest.get("known"))
        aligned = {"label": str(strongest.get("label") or "未知") if known else "未知",
                   "known": known, "distance_m": int(strongest["distance_m"]) if strongest.get("distance_m") is not None else None}
    return {"ok": True, "frequency": raw.get("frequency", ""), "zoomed": bool(raw.get("zoomed")),
            "current_strength": round(peak, 2), "signal_level": signal_level(peak), "aligned_signal": aligned}


def summarize_blind_scan(samples, frequency, *, stopped=False):
    # The first coordinate is measured clockwise travel from the initial view.
    peaks = {}
    for angle, value in samples:
        sector = math.ceil((angle - 22.5) / 45.0) % 8
        peaks[sector] = max(peaks.get(sector, 0.), value)
    angle = samples[-1][0]
    best = max(peaks, key=peaks.get)
    peak = peaks[best]
    full = angle >= 359 and len(peaks) == 8
    other_peaks = [v for i, v in peaks.items() if i != best]
    distinct_peak = other_peaks and peak - max(other_peaks) >= .03
    direction = SECTORS[best][0] if peak >= .18 and distinct_peak else None
    hint = "几个方向的反应没有拉开，可抬头或低头约 30° 再扫。"
    if direction:
        hint = "从起扫处看，最强反应在" + direction + "。"
    if not full and not stopped:
        hint = "只比较了已扫过的方向。" + (hint if direction else "其余方位还未比较。")
    return dict(ok=True, frequency=frequency, scanned_deg=round(angle, 1), full_circle=full,
                auto_aimed=False, peak_strength=round(peak, 2), peak_level=signal_level(peak),
                coarse_direction=direction, coarse_yaw_hint=hint,
                sector_peaks={SECTORS[i][0]: round(v, 2) for i, v in peaks.items() if v >= .15})


def read_heading():
    heading = compass().get("yaw")
    return heading if heading is not None and math.isfinite(heading) else None


def actor_reading(data):
    """Only observed readings, never internal target directions or unidentified labels."""
    reading = {"频段": data.get("frequency", "")}
    if "scanned_deg" in data and data["scanned_deg"] is None:
        reading["实扫角度"] = "无法核实"
    for key, label in (("scanned_deg", "实扫角度"), ("full_circle", "扫完整圈"),
                       ("current_strength", "当前强度"), ("signal_level", "当前反应"),
                       ("peak_strength", "扫过最强"), ("coarse_direction", "起扫时的相对方向"),
                       ("reminder", "提示"), ("coarse_yaw_hint", "扫向")):
        if data.get(key) is not None:
            reading[label] = data[key]
    aligned = data.get("aligned_signal")
    reading["已对准"] = bool(aligned or data.get("aligned"))
    if reading["已对准"]:
        source = aligned or data
        reading["名称"] = source.get("label", "未知") if source.get("known") else "未知"
        if source.get("distance_m") is not None:
            reading["距离（米）"] = source["distance_m"]
    return reading


@report_action_errors
def run_status() -> dict:
    code, raw = query_signalscope(ACTION_STATUS)
    return dict(sanitize_status(raw), status_code=code)


def _aim_step(dx_deg: float, dy_up_deg: float, deg_per_sec: float,
              min_sec: float, max_sec: float) -> tuple[bool, str]:
    total_deg = math.hypot(dx_deg, dy_up_deg)
    dur_sec = max(min_sec, min(max_sec, total_deg / deg_per_sec))
    aim_x = int(round(max(-4500, min(4500, dx_deg * UNITS_PER_DEG))))
    aim_y = int(round(max(-4500, min(4500, -dy_up_deg * UNITS_PER_DEG))))
    proc = subprocess.run(
        [str(ROOT / "input.exe"), "aim", "-", str(int(round(dur_sec * 1000))), str(aim_x), str(aim_y)],
        stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, encoding="utf-8", errors="replace",
    )
    message = proc.stdout.strip() if isinstance(proc.stdout, str) else ""
    if message:
        cancel_camera_aim()
        return False, "镜头动作被截断：" + message
    return proc.returncode == 0, proc.stderr.strip()


@report_action_errors
def run_sweep(target_index: int = 0) -> dict:
    code, raw = query_signalscope(ACTION_STATUS)
    if not raw.get("ok"):
        return dict(sanitize_status(raw), status_code=code)
    if raw.get("zoomed"):
        return {"ok": False, "error": "请先退出放大模式再扫视。"}
    signals = raw.get("signals") or []
    freq = raw.get("frequency", "")
    if not signals:
        return {**sanitize_status(raw), "found": False, "aligned": False,
                "reminder": "当前频段未收到任何信号，可按 1/4 切换频段。"}

    idx = max(0, min(target_index, len(signals) - 1))
    target = signals[idx]
    steps_taken = 0
    yaw = float(target.get("yaw_deg") or 0.0)
    deg = float(target.get("degrees_from_scope", 999.0))
    if abs(yaw) > 10.0 and deg > 4.0 and strength(target) < 0.92:
        dx_deg = yaw * 0.90
        if abs(yaw) > 15.0:
            dx_deg = math.copysign(max(0.0, abs(yaw) - min(8.0, abs(yaw) * 0.15)), yaw)
        ok, err = _aim_step(dx_deg, 0.0, deg_per_sec=65.0, min_sec=0.45, max_sec=2.8)
        if not ok:
            return {"ok": False, "error": friendly_error(err)}
        steps_taken += 1
        time.sleep(0.12)

    pitch_sign: int | None = None
    prev_deg: float | None = None
    prev_rem_pitch = 0.0
    for _ in range(3):
        code, raw = query_signalscope(ACTION_STATUS)
        if not raw.get("ok"):
            return dict(sanitize_status(raw), status_code=code)
        signals = raw.get("signals") or []
        if not signals:
            return dict(sanitize_status(raw), found=False, aligned=False, reminder="扫视时已失去信号。")
        target = signals[min(idx, len(signals) - 1)]
        yaw = float(target.get("yaw_deg") or 0.0)
        pitch_abs = float(target.get("pitch_deg") or 0.0)
        deg = float(target.get("degrees_from_scope", 999.0))
        if deg <= 3.0 or strength(target) >= 0.92:
            break
        if pitch_sign is None:
            pitch_sign = 1 if pitch_abs >= 0 else -1
        elif prev_deg is not None and (deg > prev_deg + 1.0 or (
                prev_rem_pitch >= 6.0 and prev_deg - deg < prev_rem_pitch * 0.25 and deg > 6.0)):
            pitch_sign = -pitch_sign

        rem_yaw = max(-45.0, min(45.0, yaw))
        rem_pitch_mag = min(35.0, math.sqrt(max(0.0, deg * deg - min(abs(yaw), deg) ** 2)))
        dy_up = pitch_sign * rem_pitch_mag if rem_pitch_mag >= 1.5 else 0.0
        speed = 42.0 if steps_taken <= 1 else 32.0
        ok, err = _aim_step(rem_yaw, dy_up, deg_per_sec=speed, min_sec=0.25, max_sec=1.35)
        if not ok:
            return {"ok": False, "error": friendly_error(err)}
        steps_taken += 1
        prev_deg, prev_rem_pitch = deg, rem_pitch_mag
        time.sleep(0.08)

    code, raw = query_signalscope(ACTION_STATUS)
    if not raw.get("ok"):
        return dict(sanitize_status(raw), status_code=code)
    signals = raw.get("signals") or []
    if not signals:
        return dict(sanitize_status(raw), found=False, aligned=False, reminder="扫视时已失去信号。")
    target = signals[min(idx, len(signals) - 1)]
    final_st = strength(target)
    aligned = final_st >= .92
    known = aligned and bool(target.get("known"))
    return {
        "ok": True, "frequency": freq, "found": True, "aligned": aligned,
        "label": str(target.get("label") or "未知") if known else "未知", "known": known,
        "distance_m": int(target["distance_m"]) if aligned and target.get("distance_m") is not None else None,
        "current_strength": round(final_st, 2), "signal_level": signal_level(final_st), "steps": steps_taken,
        "reminder": "已对准，可以留镜细听。" if aligned else "白弧尚未合拢，可继续调整朝向和仰角。",
    }


def validate_duration(duration: float) -> None:
    if not 3.0 <= duration <= 6.0:
        raise ValueError("--duration must be between 3.0 and 6.0 seconds.")


def cancel_camera_aim() -> bool:
    try:
        import _winapi

        # mmap alone would silently create an empty channel if the mod exited.
        handle = _winapi.OpenFileMapping(0x0002, False, CAMERA_CHANNEL)  # FILE_MAP_WRITE
        try:
            with mmap.mmap(-1, 64, tagname=CAMERA_CHANNEL) as view:
                old_seq = struct.unpack_from("<q", view, 0)[0]
                new_seq = (old_seq | 1) + 1
                struct.pack_into("<qfff", view, 0, new_seq - 1, 0.0, 0.0, 0.0)
                struct.pack_into("<q", view, 0, new_seq)
        finally:
            _winapi.CloseHandle(handle)
    except (ImportError, OSError, ValueError, struct.error):
        return False
    return True


def stop_scan(proc: subprocess.Popen) -> bool:
    cancelled = cancel_camera_aim()
    if proc.poll() is None:
        proc.terminate()
        try:
            proc.communicate(timeout=1.0)
        except subprocess.TimeoutExpired:
            proc.kill()
            proc.communicate()
    return cancelled


@report_action_errors
def run_scan(duration: float = DEFAULT_SCAN_DURATION, full: bool = False) -> dict:
    validate_duration(duration)
    code, raw = query_signalscope(ACTION_STATUS)
    if not raw.get("ok"):
        return dict(sanitize_status(raw), status_code=code)
    if raw.get("zoomed"):
        return {"ok": False, "error": "请先退出放大模式再水平盲扫。"}
    frequency = raw.get("frequency", "")
    initial_strength = max(map(strength, raw.get("signals") or []), default=0.0)
    if not full and initial_strength >= 0.60:
        return {"ok": True, "frequency": frequency, "scanned_deg": 0, "auto_aimed": False,
                "already_strong_ahead": True, "stopped_on_peak": True, "full_circle": False,
                "peak_strength": round(initial_strength, 2),
                "current_strength": round(initial_strength, 2), "signal_level": signal_level(initial_strength),
                "aligned_signal": sanitize_status(raw)["aligned_signal"],
                "reminder": "正前方已有较强信号，无需转圈；直接看当前画面半圆用小幅度 input.exe aim（50~150 单位）微调即可合拢。"}
    heading = read_heading()
    samples = [(0. if heading is not None else None, initial_strength)]
    peak = initial_strength
    current = raw

    def sample():
        nonlocal heading, current, peak
        next_heading = read_heading()
        _, current = query_signalscope(ACTION_STATUS)
        if not current.get("ok"):
            raise RuntimeError(friendly_error(current.get("error")))
        angle = samples[-1][0]
        if angle is None or next_heading is None:
            angle = None
        else:
            angle += (next_heading - heading + 180.) % 360. - 180.
        heading = next_heading
        value = max(map(strength, current.get("signals") or []), default=0.)
        samples.append((angle, value))
        peak = max(peak, value)
        return angle, value

    units = UNITS_PER_360_DEG
    seconds = duration
    reason = None
    interrupted = ""
    for _ in range(3):
        start_angle = samples[-1][0]
        start = time.monotonic()
        cmd = [str(ROOT / "input.exe"), "aim", "-", str(round(seconds * 1000)), str(units), "0"]
        with subprocess.Popen(cmd, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                              encoding="utf-8", errors="replace") as proc:
            try:
                while proc.poll() is None:
                    angle, value = sample()
                    if not full and (angle is None or angle > 0.5):
                        if value >= .88:
                            reason = "aligned_peak"
                        elif peak >= .50 and value <= peak - .06:
                            reason = "passed_peak"
                    if reason or (angle is not None and angle >= 360.):
                        if not stop_scan(proc):
                            raise RuntimeError("未能向镜头发送刹停指令。")
                        break
                    if time.monotonic() - start > seconds + 2.:
                        raise RuntimeError("水平盲扫转向超时。")
                    try:
                        proc.communicate(timeout=.025)
                        break
                    except subprocess.TimeoutExpired:
                        pass
                if not (reason or (samples[-1][0] is not None and samples[-1][0] >= 360.)):
                    out, err = proc.communicate()
                    if proc.returncode:
                        raise RuntimeError((err or "").strip() or "扫镜输入失败。")
                    interrupted = (out or "").strip()
                    if interrupted:
                        cancel_camera_aim()
            finally:
                if proc.poll() is None:
                    stop_scan(proc)
        angle, _ = sample()
        if angle is None:
            break
        turn = angle - start_angle
        if interrupted or reason or angle >= 359. or turn < 3.:
            break
        # Different in-game sensitivities can require more input for the remaining arc.
        remaining = 360. - angle
        units = min(4500, max(1, round(units * remaining / turn)))
        seconds = min(duration, max(.18, duration * remaining / 360.))

    if samples[-1][0] is None:
        result = dict(scanned_deg=None, full_circle=False, auto_aimed=False, peak_strength=round(peak, 2),
                      coarse_yaw_hint="当前没有连续的罗盘朝向，无法核实转了多少度。")
    else:
        result = summarize_blind_scan(samples, frequency, stopped=bool(reason))
    result.update(sanitize_status(current))
    if interrupted:
        result["reminder"] = "扫镜提前停下，只比较了已经扫过的方向。"
    if samples[-1][0] is not None and abs(samples[-1][0]) < .5:
        result["reminder"] = "镜头几乎没转，只读到了当前朝向的信号。"
    if reason:
        hint = ("刚扫过较强信号，略往左回拉再微调。" if reason == "passed_peak"
                else "在较强反应处停下，看白弧是否合拢。")
        result.update(stopped_on_peak=True, stop_reason=reason, reminder=hint)
    return result


def parse_action(argv: list[str]) -> argparse.Namespace:
    parser = argparse.ArgumentParser(prog="signalscope.py", description=__doc__)
    sub = parser.add_subparsers(dest="command", required=True)
    sub.add_parser("status")
    sweep = sub.add_parser("sweep")
    sweep.add_argument("--index", type=int, default=0)
    scan = sub.add_parser("scan")
    scan.add_argument("--duration", type=float, default=DEFAULT_SCAN_DURATION)
    scan.add_argument("--full", action="store_true")
    args = parser.parse_args(argv)
    if args.command == "sweep" and args.index < 0:
        parser.error("--index must be nonnegative.")
    if args.command == "scan":
        try:
            validate_duration(args.duration)
        except ValueError as exc:
            parser.error(str(exc))
    return args


def recording_take():
    """Resolve the one open take by its live audio stream, never by newest filename."""
    # The frozen window may be in the background. Read its last acknowledged
    # state without waiting for Unity to service a new command.
    audio = master_audio.request("status")
    with mmap.mmap(-1, 64, tagname=capture_pause.CHANNEL, access=mmap.ACCESS_READ) as page:
        held, pid, locked = struct.unpack_from("<iii", page, 52)
        audio_paused, = struct.unpack_from("<i", page, 36)
    if pid != audio["pid"]:
        raise RuntimeError("现场与原声的游戏进程不符，扫镜未执行。")
    if not audio["recording"]:
        if held or audio_paused:
            raise RuntimeError("游戏已冻结且没有正在录制的 take，扫镜未执行。")
        return None
    if not held or not audio_paused or locked:
        raise RuntimeError("录制还没交回可操作的冻结画面，扫镜未执行。")
    candidates = []
    for path in ROOT.glob("*-native.json"):
        name = path.name[:-len("-native.json")]
        if (ROOT / (name + "-native.stop")).exists() or (ROOT / (name + "-picture/control/closed")).exists():
            continue
        try:
            meta = json.loads(path.read_text(encoding="utf-8-sig"))
        except (OSError, ValueError):
            continue
        if (meta.get("take") == name and meta.get("game_pid") == pid
                and meta.get("audio_path") and audio["path"]
                and Path(meta["audio_path"]) == Path(audio["path"])):
            candidates.append(name)
    if len(candidates) != 1:
        raise RuntimeError("无法从当前原声确定唯一的 take，请用 act.py run --take 本段名 -- signalscope.py 执行原动作。")
    return candidates[0]


def main() -> int:
    configure_stdio()
    args = parse_action(sys.argv[1:])
    try:
        if args.command != "status":
            take = recording_take()
            if take:
                return subprocess.run([sys.executable, str(ROOT / "act.py"), "run", "--take", take,
                                       "--", "signalscope.py", *sys.argv[1:]]).returncode
        if args.command == "sweep":
            data = run_sweep(args.index)
        elif args.command == "scan":
            data = run_scan(args.duration, full=args.full)
        else:
            data = run_status()
    except (OSError, RuntimeError, ValueError) as exc:
        data = {"ok": False, "error": friendly_error(str(exc))}
    print(json.dumps(data, ensure_ascii=False), file=sys.stdout if data["ok"] else sys.stderr)
    return 0 if data["ok"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
