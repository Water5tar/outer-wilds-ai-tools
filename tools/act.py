"""Atomic game action wrapper: resume -> execute -> immediate freeze -> observe."""

from __future__ import annotations

import argparse
from contextlib import ExitStack, contextmanager, nullcontext
from concurrent.futures import ThreadPoolExecutor, TimeoutError as FutureTimeout
import json
import math
import mmap
from pathlib import Path
import struct
import subprocess
import sys
import tempfile
import threading
import time
from typing import Any, Iterator

ROOT = Path(__file__).resolve().parent
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

deps = ROOT / "python-deps"
if deps.is_dir() and str(deps) not in sys.path:
    sys.path.insert(0, str(deps))

import capture_pause  # noqa: E402
import airborne_step
import flight  # noqa: E402
import eva  # noqa: E402
import known_bodies  # noqa: E402
import recording_notes  # noqa: E402
import actor_feedback  # noqa: E402
from capture_pause import find_main_hwnd  # noqa: E402
import signalscope  # noqa: E402
import survival
import terrain_map  # noqa: E402

DEFAULT_FFMPEG = "ffmpeg"
DEFAULT_SHOT = ROOT / "current-game.jpg"
DEFAULT_MAX_INPUT_SEC = 1.5
KNOWN_TOOLS = (
    "input.exe",
    "point.py",
    "flow.py",
    "explore.py",
    "signalscope.py",
    "flight.py",
    "known_bodies.py",
    "trail.py",
    "walk.py",
)


def configure_stdio() -> None:
    for stream in (sys.stdout, sys.stderr):
        if hasattr(stream, "reconfigure"):
            try:
                stream.reconfigure(encoding="utf-8", errors="replace")
            except Exception:
                pass


def resolve_command(cmd: list[str]) -> list[str]:
    """Resolve bare local tool names under ROOT and run .py scripts with sys.executable."""
    items = list(cmd)
    if items and items[0] == "--":
        items = items[1:]
    if not items:
        raise ValueError("Missing command after '--'.")

    head = items[0]
    tail = items[1:]
    head_path = Path(head)

    if head in KNOWN_TOOLS or head_path.name in KNOWN_TOOLS:
        candidate = head_path if head_path.is_file() else (ROOT / head_path.name)
        if not candidate.is_file():
            raise FileNotFoundError(f"Tool not found: {candidate}")
        if candidate.suffix.lower() == ".py":
            return [sys.executable, str(candidate), *tail]
        return [str(candidate), *tail]

    if head_path.suffix.lower() == ".py":
        candidate = head_path if head_path.is_file() else (ROOT / head)
        if candidate.is_file():
            return [sys.executable, str(candidate), *tail]

    if head_path.suffix.lower() == ".exe" and not head_path.is_file():
        candidate = ROOT / head
        if candidate.is_file():
            return [str(candidate), *tail]

    return items


LOCOMOTION_SCRIPTS = frozenset({"flow.py", "point.py", "explore.py", "walk.py", "signalscope.py"})
LOCOMOTION_KEYS = frozenset({"-", "W", "A", "S", "D", "SP", "SHIFT", "CTRL", "R"})
CLOSING_SURFACE = "正在快速接近近处表面"
def _command_parts(resolved_cmd: list[str]) -> tuple[str, list[str]]:
    if not resolved_cmd:
        return "", []
    head_name = Path(resolved_cmd[0]).name.lower()
    if head_name.startswith("python") and len(resolved_cmd) > 1:
        return Path(resolved_cmd[1]).name.lower(), resolved_cmd[2:]
    return head_name, resolved_cmd[1:]


def _input_steps(resolved_cmd: list[str]) -> Iterator[tuple[str, list[str]]]:
    tool, args = _command_parts(resolved_cmd)
    if tool != "input.exe":
        return
    sizes = {"aim": 4, "move": 4, "button": 1, "hold-button": 2, "click": 2, "wait": 1, "eva": 1,
             "cockpit": 0, "glance": 1, "liftoff": 0, "cruise": 0, "jump-keys": 2}
    i = 0
    while i < len(args):
        mode = args[i].lower()
        if mode == "click" and i + 1 < len(args) and args[i + 1] in ("left", "right", "middle"):
            mode = "button"
        count = sizes.get(mode)
        if count is None or i + count >= len(args):
            return
        yield mode, args[i + 1:i + 1 + count]
        i += 1 + count


def estimate_input_exe_sec(resolved_cmd: list[str]) -> float | None:
    target_name, args = _command_parts(resolved_cmd)
    if target_name != "input.exe":
        return None
    total_sec = 0.0
    idx = 0
    try:
        while idx < len(args):
            mode = args[idx].lower()
            idx += 1
            if mode == "eva":
                idx += 1
                continue
            if mode == "cockpit":
                total_sec += 0.15  # Allow one fresh cockpit update after unfreezing.
            elif mode == "cruise":
                total_sec += 31.
            elif mode == "liftoff":
                total_sec += 28.0
            elif mode == "glance" and idx < len(args) and args[idx] in ("left", "right"):
                total_sec += 0.77
                idx += 1
            elif mode == "wait" and idx < len(args):
                total_sec += int(args[idx]) / 1000.0
                idx += 1
            elif mode in ("move", "aim") and idx + 3 < len(args):
                total_sec += int(args[idx + 1]) / 1000.0
                idx += 4
            elif mode == "hold-button" and idx + 1 < len(args):
                millis = int(args[idx + 1])
                if args[idx] not in ("left", "right", "middle") or not 50 <= millis <= 5000:
                    return None
                total_sec += millis / 1000.0
                idx += 2
            elif mode in ("button", "click") and idx < len(args) and args[idx] in ("left", "right", "middle"):
                total_sec += 0.095
                idx += 1
            elif mode == "click" and idx + 1 < len(args):
                total_sec += 0.135
                idx += 2
            else:
                return None
    except (ValueError, OverflowError):
        return None
    return round(total_sec, 3)


def is_locomotion_command(resolved_cmd: list[str]) -> bool:
    """Return True for movement, turning or scanning without an interaction."""
    target_name, args = _command_parts(resolved_cmd)
    if target_name in LOCOMOTION_SCRIPTS:
        return True
    if target_name != "input.exe":
        return False

    idx = 0
    saw_mode = False
    while idx < len(args):
        mode = args[idx].lower()
        idx += 1
        if mode == "eva" and idx < len(args) and args[idx].isdigit():
            idx += 1
            continue
        if mode == "cockpit":
            continue
        if mode == "glance" and idx < len(args) and args[idx] in ("left", "right"):
            idx += 1
            saw_mode = True
            continue
        if mode in ("button", "hold-button", "click"):
            return False
        if mode == "wait":
            if idx >= len(args):
                return False
            idx += 1
            saw_mode = True
            continue
        if mode in ("move", "aim"):
            if idx + 3 >= len(args):
                return False
            key_tokens = [tok.strip().upper() for tok in args[idx].split("+") if tok.strip()]
            if not key_tokens or any(tok not in LOCOMOTION_KEYS for tok in key_tokens):
                return False
            idx += 4
            saw_mode = True
            continue
        return False
    return saw_mode


NUDGE_AXES = {"left": ("A", "D"), "right": ("D", "A"), "forward": ("W", "S"), "back": ("S", "W")}
PILOT_INPUT_ACTIONS = tuple("nudge-"+side for side in NUDGE_AXES) + ("brake", "pull-up", "sink", "glance-left", "glance-right")
SURVEY_ACTIONS = tuple("scan-" + side for side in NUDGE_AXES)
PILOT_ACTIONS = PILOT_INPUT_ACTIONS + SURVEY_ACTIONS + flight.HEIGHT_ACTIONS + ("liftoff", "autopilot")


def pilot_command(action: str) -> list[str]:
    if action in flight.HEIGHT_ACTIONS:
        return ["flight.py", action]
    command = ["input.exe", "cockpit"]
    if action == "liftoff":
        return command + ["liftoff"]
    if action == "autopilot":
        return command + ["cruise"]
    if action in SURVEY_ACTIONS:
        key, _ = NUDGE_AXES[action[5:]]
        return command + ["move", key, "950", "0", "0"]
    if action.startswith("nudge-"):
        push, counter = NUDGE_AXES[action[6:]]
        for key in (push, counter):
            command.extend(["move", key, "240", "0", "0"])
    elif action.startswith("glance-"):
        command.extend(["glance", action[7:]])
    else:
        key, ms = {"brake": ("SP", 450), "pull-up": ("SHIFT", 550), "sink": ("CTRL", 150)}[action]
        command.extend(["move", key, str(ms), "0", "0"])
    return command


def check_log_ready_for_resume(log_path: Path) -> None:
    """Prevent appending a second unmatched resume event to an open interval."""
    if not log_path.exists():
        return
    lines = [line.strip() for line in log_path.read_text(encoding="utf-8-sig").splitlines() if line.strip()]
    if not lines:
        return
    last = json.loads(lines[-1])
    if last.get("action") == "resume":
        raise RuntimeError(
            f"{log_path.name} already ends with an unclosed 'resume' event; freeze it before running act.py."
        )


def append_pause_log(log_path: Path, data: dict[str, Any]) -> None:
    log_path.parent.mkdir(parents=True, exist_ok=True)
    with log_path.open("a", encoding="utf-8") as fh:
        fh.write(json.dumps(data, ensure_ascii=False) + "\n")


def compute_total_dsp(log_path: Path) -> float:
    """Return total active DSP seconds across completed resume..freeze pairs."""
    return recording_notes.active_seconds(recording_notes.read_steps(log_path))




def capture_shot(ffmpeg: str, pid: int, shot_path: Path) -> tuple[str | None, str | None]:
    """Capture the frozen game window strictly after freeze completes."""
    time.sleep(0.03)
    hwnd = find_main_hwnd(pid)
    if not hwnd:
        return None, f"Could not find visible game window for pid={pid}."
    shot_path.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=shot_path.parent) as tmp:
        fresh = Path(tmp) / shot_path.name
        cmd = [ffmpeg, "-nostdin", "-y", "-v", "error", "-f", "lavfi", "-i",
               f"gfxcapture=hwnd={hwnd}:capture_cursor=0:max_framerate=30,hwdownload,format=bgra",
               "-vf", "scale=960:-2", "-frames:v", "1", "-update", "1", str(fresh)]
        try:
            proc = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=8)
            if proc.returncode and "Failed to create D3D11VA device" in proc.stderr:
                from capture_device import adapter
                spec = adapter(ffmpeg)
                options = dict(capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=8)
                if spec:
                    graph = cmd[8] + ",scale=960:-2[shot]"
                    alternate = cmd[:5] + ["-init_hw_device",spec,"-filter_hw_device","gpu",
                                           "-filter_complex",graph,"-map","[shot]"] + cmd[11:]
                    proc = subprocess.run(alternate, **options)
                if proc.returncode:
                    alternate = cmd[:5] + ["-f","gdigrab","-draw_mouse","0","-i",f"hwnd={hwnd}"] + cmd[9:]
                    proc = subprocess.run(alternate, **options)
        except subprocess.TimeoutExpired:
            return None, "No fresh window frame in 8s. Run capture_pause.py status --prepare-recording and retry."
        if proc.returncode or not fresh.exists() or not fresh.stat().st_size:
            return None, proc.stderr.strip() or "FFmpeg did not produce a new game frame."
        fresh.replace(shot_path)
    return str(shot_path.resolve()), None


SCENE_DELTA_THUMB_SIZE = (160, 90)
SCENE_DELTA_MAD_THRESHOLD = 0.045
SCENE_DELTA_P95_THRESHOLD = 0.12
SCENE_DELTA_MAX_AGE_SEC = 600.0


def load_shot_thumb(shot_path: Path, max_age_sec: float | None = None) -> Any:
    """Load shot_path as a normalized float32 RGB thumbnail, or None on miss/error."""
    try:
        if not shot_path.is_file():
            return None
        if max_age_sec is not None and (time.time() - shot_path.stat().st_mtime) > max_age_sec:
            return None
        import numpy as np
        from PIL import Image

        with Image.open(shot_path) as img:
            rgb = img.convert("RGB").resize(SCENE_DELTA_THUMB_SIZE)
            return np.asarray(rgb, dtype=np.float32) / 255.0
    except Exception:
        return None


def compute_scene_delta(prev_thumb: Any, curr_thumb: Any) -> dict[str, Any] | None:
    """Return MAD/p95 delta metrics between two thumbnails, or None if unavailable."""
    if prev_thumb is None or curr_thumb is None:
        return None
    if getattr(prev_thumb, "shape", None) != getattr(curr_thumb, "shape", None):
        return None
    try:
        import numpy as np

        diff = np.abs(curr_thumb - prev_thumb)
        mad = round(float(diff.mean()), 4)
        p95 = round(float(np.percentile(diff, 95)), 4)
        changed = bool(mad >= SCENE_DELTA_MAD_THRESHOLD or p95 >= SCENE_DELTA_P95_THRESHOLD)
        return {"mad": mad, "p95": p95, "changed": changed}
    except Exception:
        return None


def run_frozen_helper(cmd: list[str]) -> dict[str, Any]:
    if len(cmd) > 1 and Path(cmd[1]).name == "audio_ear.py" and not Path(cmd[1]).is_file():
        return {"status": "unavailable", "message": "此源码包未包含节目听音服务。"}
    proc = subprocess.run(
        cmd,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        encoding="utf-8",
        errors="replace",
    )
    out = proc.stdout.strip()
    err = proc.stderr.strip()
    if out:
        try:
            parsed = json.loads(out.splitlines()[-1])
            if isinstance(parsed, dict):
                return parsed
        except json.JSONDecodeError:
            pass
    return {"rc": proc.returncode, "stdout": out, "stderr": err}


POINT_CHANNEL = r"Local\CodexOuterWildsPoint"
POINT_MAP_SIZE = 80
FAST_POLL_SEC = 0.004
POINT_PHASE_LABELS = {
    2: "walking",
    3: "arrived",
    4: "talk_visible",
    5: "refused",
    6: "stopped",
    7: "blocked",
}


class InProcessFlow:
    """In-process shared-memory runner matching flow.py with 0ms spawn and 4ms poll."""

    def __init__(
        self,
        x: float,
        y: float,
        limit: float,
        log_name: str,
        *,
        tagname: str = POINT_CHANNEL,
        log_dir: Path = ROOT,
    ) -> None:
        self.x = x
        self.y = y
        self.limit = limit
        self.log_path = log_dir / f"{log_name}.jsonl"
        self.tagname = tagname
        self._channel: mmap.mmap | None = None
        self._log_file: Any = None

    def prepare(self) -> None:
        self.log_path.parent.mkdir(parents=True, exist_ok=True)
        self._channel = mmap.mmap(-1, POINT_MAP_SIZE, tagname=self.tagname)
        self._log_file = self.log_path.open("w", encoding="utf-8")

    def run(self) -> tuple[int, str, str]:
        assert self._channel is not None and self._log_file is not None
        channel = self._channel
        log_file = self._log_file
        seq = (time.time_ns() // 2) * 2
        base = time.monotonic()
        stdout_lines = [f"One route selection at ({self.x}, {self.y}), travel budget {self.limit} m"]

        struct.pack_into("<qi4f", channel, 0, seq - 1, 3, self.x, self.y, self.limit, 0.0)
        struct.pack_into("<q", channel, 0, seq)
        log_file.write(
            json.dumps(dict(ms=int(time.time() * 1000), event="selected", x=self.x, y=self.y, limit=self.limit)) + "\n"
        )
        log_file.flush()

        previous: tuple[int, int, int] | None = None
        last_log_t = -1.0
        last_phase: int | None = None
        while time.monotonic() - base < 35.0:
            ack = struct.unpack_from("<q", channel, 48)[0]
            now = time.monotonic()
            if ack == seq:
                phase = struct.unpack_from("<i", channel, 28)[0]
                solve_ms = struct.unpack_from("<i", channel, 36)[0]
                meters, speed, still, plans, jumps, stage = struct.unpack_from("<fffiii", channel, 56)
                key = (phase, stage, jumps)
                if phase >= 3 or phase != last_phase or key != previous or (now - last_log_t) >= 0.04:
                    row = dict(
                        ms=int(time.time() * 1000),
                        t=round(now - base, 3),
                        phase=phase,
                        meters=round(meters, 2),
                        speed=round(speed, 2),
                        longest_slow_s=round(still, 3),
                        plans=plans,
                        jumps=jumps,
                        stage=stage,
                        solve_ms=solve_ms,
                    )
                    line = json.dumps(row)
                    log_file.write(line + "\n")
                    last_log_t = now
                    last_phase = phase
                    if key != previous:
                        stdout_lines.append(line)
                        previous = key
                if phase >= 3:
                    log_file.flush()
                    return (0 if phase == 3 else 1), "\n".join(stdout_lines), ""
            elif now - base > 3.0:
                log_file.flush()
                return 1, "\n".join(stdout_lines), "No acknowledgement from the navigation module"
            time.sleep(FAST_POLL_SEC)
        log_file.flush()
        return 1, "\n".join(stdout_lines), "Navigation timed out"

    def close(self) -> None:
        if self._log_file is not None:
            try:
                self._log_file.close()
            finally:
                self._log_file = None
        if self._channel is not None:
            try:
                self._channel.close()
            finally:
                self._channel = None


class InProcessPoint:
    """In-process shared-memory runner matching point.py with 0ms spawn and 4ms poll."""

    def __init__(
        self,
        action: str,
        kind: int,
        x: float,
        y: float,
        fx: float,
        fy: float,
        *,
        tagname: str = POINT_CHANNEL,
        log_path: Path = ROOT / "point-events.jsonl",
    ) -> None:
        self.action = action
        self.kind = kind
        self.jump_pid = None
        self.approach_reading = None
        self.boarding_reading = None
        self.landing_reading = None
        self.sequence = None
        self.continuation = False
        self.x = x
        self.y = y
        self.fx = fx
        self.fy = fy
        self.tagname = tagname
        self.log_path = log_path
        self._channel: mmap.mmap | None = None
        self._log_file: Any = None

    def prepare(self) -> None:
        if self.action in ("reach","again","land"):
            from point import require_approach_support
            require_approach_support()
        if self.action in ("suit","lift","wake") and capture_pause.recording_protocol()<16:
            raise ValueError("请加载支持原生交互的新版模组。")
        if self.action=="look" and capture_pause.recording_protocol()<15:
            raise ValueError("请加载支持平视和转角的新版模组。")
        if self.action in ("jump", "assess"):
            from point import require_jump_support
            require_jump_support()
            self.jump_pid = capture_pause.current_process()[0] if self.action == "jump" else None
        self.log_path.parent.mkdir(parents=True, exist_ok=True)
        self._channel = mmap.mmap(-1, POINT_MAP_SIZE, tagname=self.tagname)
        self._log_file = self.log_path.open("a", encoding="utf-8")
        if self.action in ("reach","land"):
            from point import pin_selection
            try:
                self.sequence=pin_selection(self._channel,self.x,self.y,self.fx,self.fy)
                self.fx=-1.
            except Exception:
                self.close()
                raise
        if self.action=="look" and abs(self.x)<.8 and capture_pause.recording_protocol()>=16:
            from point import check_view_change
            try:
                check_view_change(self._channel,self.x,self.y)
            except Exception:
                self.close()
                raise
        if self.continuation:
            if (struct.unpack_from("<q", self._channel, 0)[0] != self.sequence
                    or struct.unpack_from("<q", self._channel, 48)[0] != self.sequence
                    or struct.unpack_from("<i", self._channel, 28)[0] != 8):
                self.close()
                raise RuntimeError("上一拍的跳跃已结束，保留当前帧。")

    def _emit(self, stdout_lines: list[str], event: str, **fields: Any) -> None:
        assert self._log_file is not None
        encoded = json.dumps(dict(ms=round(time.time() * 1000), event=event, **fields), ensure_ascii=False)
        stdout_lines.append(encoded)
        self._log_file.write(encoded + "\n")

    def run(self) -> tuple[int, str, str]:
        assert self._channel is not None and self._log_file is not None
        channel = self._channel
        seq = self.sequence if self.sequence is not None else (time.time_ns() // 2) * 2
        self.sequence = seq
        stdout_lines: list[str] = []
        self._emit(stdout_lines, "continued" if self.continuation else "selected", kind=self.action, x=self.x, y=self.y)
        self._log_file.flush()

        if not self.continuation:
            struct.pack_into("<qi4f", channel, 0, seq - 1, self.kind, self.x, self.y, self.fx, self.fy)
            struct.pack_into("<q", channel, 0, seq)
        start = time.monotonic()
        previous: tuple[int, int, int, int] | None = None
        from point import action_timeout, CABIN_ACTIONS, cabin_input
        last_key=0
        while time.monotonic() - start < action_timeout(self.action):
            ack = struct.unpack_from("<q", channel, 48)[0]
            if ack == seq:
                if self.action in CABIN_ACTIONS: last_key=cabin_input(channel,last_key)
                _, phase, detour, ms, waypoints = struct.unpack_from("<5i", channel, 24)
                status = (phase, detour, ms, waypoints)
                if status != previous:
                    fields = {}
                    if self.action == "board-ship" and phase >= 3:
                        from point import boarding_reading
                        fields = self.boarding_reading = boarding_reading(channel,phase)
                    if self.action in ("reach","again","land") and phase >= 3:
                        from point import approach_reading
                        fields = self.approach_reading = approach_reading(channel,phase,self.action)
                    label = POINT_PHASE_LABELS.get(phase, "waiting")
                    if self.action in ("jump", "assess") and phase >= 3:
                        from point import jump_event, jump_reading, try_directional_jump
                        directional = try_directional_jump(self.action, phase, channel, self.x, self.jump_pid)
                        if directional:
                            self.landing_reading = directional
                            self._emit(stdout_lines, "方向跳跃", **directional)
                            return 0, "\n".join(stdout_lines), ""
                        fields = jump_reading(channel, phase)
                        label = jump_event(self.action, phase, label)
                        self.landing_reading = {"event": label, **fields}
                        if phase == 8:
                            self.landing_reading["继续本跳"] = True
                    self._emit(
                        stdout_lines,
                        label,
                        detour=bool(detour),
                        plan_ms=ms,
                        waypoints=waypoints, **fields,
                    )
                    self._log_file.flush()
                    previous = status
                if phase >= 3:
                    if self.approach_reading is not None:
                        from point import finish_landing_picture
                        finish_landing_picture(channel,phase)
                        return 0, "\n".join(stdout_lines), ""
                    return (0 if phase in (3, 4, 6, 8) else 1), "\n".join(stdout_lines), ""
            elif time.monotonic() - start > 2.0:
                return 1, "\n".join(stdout_lines), "Waiting for a live point-navigation mod"
            time.sleep(FAST_POLL_SEC)
        return 1, "\n".join(stdout_lines), "Route status timed out"

    def close(self) -> None:
        if self._log_file is not None:
            try:
                self._log_file.close()
            finally:
                self._log_file = None
        if self._channel is not None:
            try:
                self._channel.close()
            finally:
                self._channel = None


class InProcessSignalscope:
    def __init__(self, command: str, duration: float = signalscope.DEFAULT_SCAN_DURATION,
                 full: bool = False, index: int = 0) -> None:
        self.command = command
        self.index = index
        self.duration = duration
        self.full = full

    @property
    def scan_window(self):
        if self.command == "scan":
            return 3 * self.duration + 2.
        if self.command == "sweep":
            return 10.
        return 0.

    def prepare(self) -> None:
        pass

    def run(self) -> tuple[int, str, str]:
        try:
            if self.command == "sweep":
                data = signalscope.run_sweep(self.index)
            elif self.command == "scan":
                data = signalscope.run_scan(self.duration, full=self.full)
            else:
                data = signalscope.run_status()
        except (OSError, RuntimeError, ValueError) as exc:
            data = {"ok": False, "error": signalscope.friendly_error(str(exc))}
        encoded = json.dumps(data, ensure_ascii=False)
        return (0, encoded, "") if data["ok"] else (1, "", encoded)

    def close(self) -> None:
        return None


def parse_inprocess_action(resolved_cmd: list[str]) -> InProcessFlow | InProcessPoint | InProcessSignalscope | flight.AltitudeAction | None:
    """Return an in-process fast-path runner for supported Python game tools, or None."""
    if not resolved_cmd:
        return None
    head_name = Path(resolved_cmd[0]).name.lower()
    if head_name.startswith("python") and len(resolved_cmd) > 1:
        target_name = Path(resolved_cmd[1]).name.lower()
        args = resolved_cmd[2:]
    else:
        target_name = head_name
        args = resolved_cmd[1:]

    if target_name == "flight.py" and len(args) == 1 and args[0] in flight.HEIGHT_ACTIONS:
        return flight.AltitudeAction(args[0])

    if target_name == "flow.py":
        if len(args) == 3 and args[0] == "ahead":
            x = y = 0.5
            limit = float(args[1])
            log_name = args[2]
        elif len(args) == 4:
            x, y, limit = map(float, args[:3])
            log_name = args[3]
        else:
            raise ValueError("Expected ahead meters log-name, or x y meters log-name")
        if not (all(math.isfinite(v) for v in (x, y, limit)) and 0 < x < 1 and 0 < y < 1 and 5 <= limit <= 105):
            raise ValueError("Expected viewport x/y and a 5-105 m travel budget")
        return InProcessFlow(x, y, limit, log_name)

    if target_name == "point.py":
        from point import CABIN_ACTIONS
        if args and args[0]=="look":
            if len(args)!=3:
                raise ValueError("请给转角和平视高度。")
            yaw,pitch=map(float,args[1:])
            if not (-180<=yaw<=180 and (-80<=pitch<=80 or pitch==100)):
                raise ValueError("左右转角为 -180 到 180 度，视线高度为 -80 到 80 度。")
            return InProcessPoint("look",14,yaw,pitch,0.,0.)
        if not args or args[0] not in ("stop", "ground", "person", "jump", "assess", "reach", "again", "land", *CABIN_ACTIONS):
            raise ValueError("Expected point.py action: stop, ground, person, jump, or assess")
        action = args[0]
        kind = {"stop": 0, "ground": 1, "person": 2, "jump": 6, "assess": 7, "reach":8, "again":9, "land":10, **CABIN_ACTIONS}[action]
        if action in ("stop","again",*CABIN_ACTIONS):
            if len(args) != 1:
                raise ValueError("point.py stop takes no extra coordinates")
            x, y, fx, fy = 0.5, 0.5, 0.0, 0.0
        else:
            if len(args) not in ((3,) if action in ("jump", "assess","land") else (3, 5)):
                raise ValueError("Expected point.py <ground|person> x y [fx fy]")
            x, y = map(float, args[1:3])
            fx, fy = map(float, args[3:5]) if len(args) == 5 else (0.0, 0.0)
            if action=="reach" and len(args)==5 and not (0<fx<1 and 0<fy<1):
                raise ValueError("想看的位置也要在画面里。")
        if not all(math.isfinite(a) for a in (x, y, fx, fy)) or not (0 < x < 1 and 0 < y < 1):
            raise ValueError("Point coordinates must be in the viewport")
        return InProcessPoint(action, kind, x, y, fx, fy)

    if target_name == "signalscope.py":
        parsed = signalscope.parse_action(args)
        return InProcessSignalscope(**vars(parsed))

    return None


def build_motion_strip(frame_paths: list[Path], out_path: Path,
                       timestamps: list[float] | None = None) -> dict[str, Any]:
    import cv2
    import numpy as np

    if len(frame_paths) < 2:
        raise ValueError("Motion capture needs at least two frames.")
    frames = []
    for path in frame_paths:
        frame = cv2.imdecode(np.frombuffer(path.read_bytes(), np.uint8), cv2.IMREAD_COLOR)
        if frame is None:
            raise ValueError(f"Unreadable motion frame: {path.name}")
        frames.append(cv2.resize(frame, (640, 360)))

    gray = [cv2.cvtColor(frame, cv2.COLOR_BGR2GRAY) for frame in frames]
    flow = np.zeros((360, 640, 2), np.float32)
    for prev, curr in zip(gray, gray[1:]):
        flow += cv2.calcOpticalFlowFarneback(prev, curr, None, 0.5, 3, 15, 3, 5, 1.2, 0)
    flow /= len(gray) - 1
    moving = np.hypot(flow[:, :, 0], flow[:, :, 1]) >= 1.2

    def region(vectors, mask):
        fx, fy = vectors[mask].mean(axis=0) if mask.any() else (0.0, 0.0)
        magnitude = math.hypot(fx, fy)
        if mask.mean() < 0.02 or magnitude < 0.8:
            direction = "static"
        elif abs(fx) >= abs(fy):
            direction = "right" if fx >= 0 else "left"
        else:
            direction = "down" if fy >= 0 else "up"
        return {"direction": direction, "mean_px": round(magnitude, 2),
                "mean_fx": round(float(fx), 2), "mean_fy": round(float(fy), 2)}

    strip = np.empty((1440, 1280, 3), np.uint8)
    for slot in range(4):
        i = min(slot, len(frames) - 1)
        x, y = slot % 2 * 640, slot // 2 * 360
        tile = strip[y:y + 360, x:x + 640]
        tile[:] = frames[i]
        label = f"F{i + 1}" if timestamps is None else f"F{i + 1} t={timestamps[i]:.2f}s"
        cv2.rectangle(tile, (0, 0), (175, 32), (0, 0, 0), -1)
        cv2.putText(tile, label, (8, 23), cv2.FONT_HERSHEY_SIMPLEX, 0.65, (255, 255, 255), 1, cv2.LINE_AA)

    panel = strip[720:]
    panel[:] = cv2.resize(frames[len(frames) // 2], (1280, 720))
    for y in range(22, 360, 44):
        for x in range(22, 640, 44):
            if moving[y, x]:
                fx, fy = flow[y, x]
                end = (round(2 * x + 5 * float(fx)), round(2 * y + 5 * float(fy)))
                color = (255, 235, 40) if fx >= 0 else (30, 120, 255)
                cv2.arrowedLine(panel, (2 * x, 2 * y), end, color, 3, cv2.LINE_AA, tipLength=0.35)
    panel[:36] = 0
    cv2.putText(panel, "OPTICAL FLOW | CYAN = RIGHT (->) | ORANGE = LEFT (<-) | Arrow = direction",
                (8, 25), cv2.FONT_HERSHEY_SIMPLEX, 0.71, (255, 255, 255), 2, cv2.LINE_AA)
    ok, encoded = cv2.imencode(".jpg", strip, [cv2.IMWRITE_JPEG_QUALITY, 92])
    if not ok:
        raise OSError("Could not encode motion strip.")
    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_path.write_bytes(encoded.tobytes())
    zones = {}
    for i, name in enumerate(("left", "center", "right")):
        cols = slice(i * 640 // 3, (i + 1) * 640 // 3)
        zones[name] = region(flow[:, cols], moving[:, cols])
    return {"frames_captured": len(frames), "moving_area_pct": round(100 * float(moving.mean()), 2),
            "overall": region(flow, moving), "zones": zones}


def build_audio_ear_cmd(take: str, *, is_dwell: bool, active_dur_sec: float) -> list[str]:
    cmd = [sys.executable, str(ROOT / "audio_ear.py"), "listen", "--take", take]
    if is_dwell:
        window = max(3.0, min(6.5, active_dur_sec + 0.5))
        cmd.extend(["--force", "--window", f"{window:.2f}"])
    return cmd


def save_landing_view(before, shot: Path, suffix="landing") -> Path:
    from PIL import Image, ImageOps
    size = (640, 360)
    pair = Image.new("RGB", (size[0]*2 + 4, size[1]))
    with Image.open(shot) as after:
        for x, frame in ((0, before), (size[0]+4, after)):
            pair.paste(ImageOps.pad(frame.convert("RGB"), size, method=Image.Resampling.LANCZOS), (x, 0))
    out = shot.with_name(f"{shot.stem}-{suffix}.jpg")
    pair.save(out, quality=89)
    return out


def shore_forward_step(cmd):
    tool, args = _command_parts(cmd or [])
    if tool != "input.exe" or len(args) != 5 or args[0].lower() != "move":
        return False
    keys = set(args[1].upper().split("+"))
    return keys in ({"W"}, {"W", "SHIFT"}) and args[2].isdigit() and int(args[2]) >= 300


def action_lock():
    return capture_pause.file_lock(ROOT / "checkpoints" / "action.lock", 5)


@contextmanager
def ready_mouse_input(command, pid):
    """Load the native driver while frozen. Only GO permits it to send input."""
    with subprocess.Popen([command[0], "--await-resume", str(pid), *command[1:]],
                          stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                          text=True, encoding="utf-8", errors="replace",
                          creationflags=subprocess.CREATE_NO_WINDOW) as child:
        with ThreadPoolExecutor(max_workers=1) as reader:
            ready = reader.submit(child.stdout.readline)
            try:
                response = ready.result(timeout=5)
            except FutureTimeout:
                child.kill()  # Still waiting for GO, so no buttons can be down.
                raise RuntimeError("鼠标输入工具准备超时。")
        if response.strip() != "READY":
            _, error = child.communicate(timeout=5)
            raise RuntimeError(error.strip() or "鼠标输入工具未就绪。")
        try:
            yield child
        finally:
            # EOF cancels a prepared step if resume was refused.
            if not child.stdin.closed:
                child.stdin.close()


def execute_interval(*, landing_view=False, shore=False, eva_action=None, terrain=None, lock_held=False,
                     suit_seconds=None, stop_distance=2., scout_steps=None, frame_location=None, direct_vision=False, **options):
    with nullcontext() if lock_held else action_lock():
        with ExitStack() as images:
            before = None
            if shore:
                tracking = shore_forward_step(options.get("resolved_cmd"))
                shore_before = known_bodies.look_at_shore("start" if tracking else "clear")
            if landing_view or shore:
                try:
                    pid = capture_pause.current_process()[0]
                    before = capture_pause.legacy_game_picture(pid)
                    if before is not None:
                        images.enter_context(before)
                except OSError:
                    pass
            if scout_steps is not None or eva_action in ("approach", "stop"):
                single = {k: v for k, v in options.items() if k != "reading"}
                if scout_steps is not None:
                    rc, result = survival.scout(_one_interval, single, scout_steps)
                else:
                    rc, result = survival.suit(eva_action, _one_interval, single, suit_seconds, stop_distance)
            elif eva_action:
                rc, result = eva.maneuver(eva_action, _record_action, save_landing_view, options)
            else:
                rc, result = _record_action(**options)
            if shore and result.get("capture_paused"):
                if shore_before["state"] == "visual":
                    result["shore"] = shore_before
                else:
                    phase = "after" if rc == 0 and tracking and shore_before["state"] == "tracking" else "reset"
                    result["shore"] = known_bodies.look_at_shore(phase)
                signals = (result.get("observation") or {}).get("signals", [])
                if result["shore"]["state"] in ("visual", "unavailable") and CLOSING_SURFACE in signals:
                    result["shore"]["note"] = ("这一步正在逼近近处表面，坡度未知。先松开推进，看左右水线；"
                                              "岩面挡住视野就先退开，看到斜坡从水下接上岸再靠近。")
                    if signals == [CLOSING_SURFACE]:
                        result.pop("motion_note", None)
            if (landing_view or shore) and rc == 0:
                kind = "shore" if shore else "landing"
                field = kind + "_view"
                if before is not None and result.get("shot") and not result.get("shot_error"):
                    try:
                        result[field] = str(save_landing_view(before, Path(result["shot"]), kind))
                    except (OSError, ValueError):
                        pass
                if not result.get(field):
                    result[kind + "_note"] = "本步未取得前后两张画面，先看当前冻结画面。"
        if result.get("scout"):
            result.setdefault("observation", {"signals": [], "new": False})["scout"] = result["scout"]
        if terrain is not None:
            target = Path(terrain) if terrain is not None else ROOT / "terrain-map.png"
            report = terrain_map.capture_if_available(target)
            if report["ok"]:
                result["terrain_map"] = str(target.resolve())
                result["terrain_summary"] = report["summary"]
            else:
                result["terrain_note"] = report["message"]
        alert = result.get("observation")
        if alert and (alert["new"] or options.get("audio_ear")):
            ear_cmd = [sys.executable, str(ROOT / "audio_ear.py"), "listen", "--take", options["take"], "--event"]
            try:
                result["audio_ear"] = run_frozen_helper(ear_cmd)
            except OSError:
                result["audio_ear"] = {"status": "unavailable", "message": "本次回听未取得，先看冻结画面。"}
        if result.get("capture_paused") and result.get("pid"):
            from visited_space import compass, compass_lines
            from interactables import unseen_hint
            surface = compass(result["pid"], consume_note=True, include_planet=True)
            planet = surface.pop("planet", None)
            arrival = surface.pop("arrival_note", None)
            result = {"方位": " ｜ ".join(compass_lines(surface)), **result}
            if arrival:
                result["来路"] = arrival
                result.setdefault("observation", {"signals": [], "new": False})["来路"] = arrival
            if surface:
                observation = result.setdefault("observation", {"signals": [], "new": False})
                observation["compass"] = {**surface, "读数": result["方位"]}
                if surface.get("wander"):
                    observation["route_note"] = "已在这一小片地面往返超过 90 秒，可看看星球足迹，或回船从高处看看。"
            nearby = unseen_hint(result["pid"])
            if nearby:
                result.setdefault("observation", {"signals": [], "new": False})["nearby_unseen"] = nearby
            footing = known_bodies.look_at_footing(result["pid"])
            movement = footing.get("movement")
            if movement:
                result = {"方位": result["方位"], "移动模式": movement["note"], **result}
                observation = result.setdefault("observation", {"signals": [], "new": False})
                observation["移动模式"] = movement["note"]
            elif ("movement" not in footing and not footing.get("air_motion") and
                  (result.get("walking_stop") or is_locomotion_command(options.get("resolved_cmd") or []))):
                result["移动模式"] = "脚下读数不足，可按画面行动。"
            if footing["state"] in ("surface", "unsettled"):
                result.setdefault("observation", {"signals": [], "new": False})["footing"] = footing
            if footing.get("air_motion"):
                result.setdefault("observation", {"signals": [], "new": False})["air_motion"] = footing["air_motion"]
            if result.get("eva"):
                result.setdefault("observation", {"signals": [], "new": False})["eva"] = result["eva"]
            from revisit_memory import after_hold
            try:
                if frame_location is None:
                    memory = after_hold(options["log_path"], result["pid"], planet)
                else:
                    ground = {}
                    memory = after_hold(options["log_path"], result["pid"], planet, ground)
                    if ground.get("grounded") and planet and "lat" in surface and surface.get("facing") != "ship":
                        frame_location.update(planet=planet, point=[surface["lat"], surface["lon"]])
                if memory:
                    result["revisit_memory"] = memory
            except (OSError, ValueError, KeyError) as exc:
                result["revisit_note"] = f"旧卡暂时读不到，可按眼前特征查分集实录。{exc}"
        # Carry ground and landing feedback into the actor's compact view after
        # motion-triggered recording and audio decisions have finished.
        if result.get("walking_stop") or result.get("footing_note") or result.get("landing_reading"):
            observation = result.setdefault("observation", {"signals": [], "new": False})
            for field in ("walking_stop", "footing_note", "landing_reading"):
                if result.get(field):
                    observation[field] = result[field]
        if direct_vision or frame_location is not None:
            # A scout photo, an interrupted dwell, or an already-stable EVA may
            # finish without a current-game.jpg of its own.
            shot = result.get("shot")
            if result.get("capture_paused") and (not shot or Path(shot).resolve() != DEFAULT_SHOT.resolve()):
                result["shot"], result["shot_error"] = capture_shot(options["ffmpeg"], result["pid"], DEFAULT_SHOT)
            if result.get("shot_error") or not result.get("shot"):
                cause = result.get("shot_error") or result.get("error") or "无冻结截图"
                result.update(ok=False, error=f"{cause}。请用 see 重看，不要重复刚才的动作。")
                rc = rc or 1
        if direct_vision:
            if "total_dsp_sec" not in result:
                result["total_dsp_sec"] = compute_total_dsp(options["log_path"])
            result = direct_receipt(result)
        return rc, result


def _record_action(*, hold_sec, resolved_cmd, motion_out=None, reading=False, **options):
    tool, arguments = _command_parts(resolved_cmd or [])
    if tool == "point.py" and arguments[:1] == ["jump"]:
        from jump_recording import record_jump
        return record_jump(parse_inprocess_action(resolved_cmd), _one_interval, resolved_cmd=resolved_cmd,
                           hold_sec=hold_sec, **options)
    single_dwell = (1.1 < hold_sec <= DEFAULT_MAX_INPUT_SEC and not reading and motion_out is None
                    and capture_pause.recording_protocol() >= 8)
    if resolved_cmd is not None or hold_sec <= 1.1 or single_dwell:
        return _one_interval(hold_sec=hold_sec, resolved_cmd=resolved_cmd, motion_out=motion_out, **options)

    # Keep the full reading/listening time. Each subinterval has its own edit boundaries.
    count = max(4 if motion_out else 1, math.ceil(hold_sec / 1.1))
    slots = {round(i * (count - 1) / 3) for i in range(4)} if motion_out else set()
    shot, ear, visited = options["shot_path"], options["audio_ear"], options["visited_path"]
    elapsed = wall = cmd = 0.0
    intervals = 0
    frames, times = [], []
    with tempfile.TemporaryDirectory() as tmp:
        for idx in range(count):
            final = idx == count - 1
            sample = Path(tmp) / f"{idx}.jpg" if idx in slots else None
            capture = shot if final and shot is not None else sample
            duration = hold_sec/count
            if reading:
                # Each freeze can arrive a few frames late. Spend only the remaining recorded budget.
                duration = min(1.1, max(0, (hold_sec - elapsed) / (count - idx)))
                if duration == 0:
                    if shot is not None:
                        result["shot"], error = capture_shot(options["ffmpeg"], result["pid"], shot)
                        if error:
                            result["shot_error"] = error
                    if visited is not None:
                        result["visited"] = run_frozen_helper(
                            [sys.executable, str(ROOT / "visited_space.py"), "view", "--output", str(visited)])
                    break
            rc, result = _one_interval(**{**options, "audio_ear": False, "visited_path": visited if final else None,
                                         "alert_shot": shot or DEFAULT_SHOT,
                                         "shot_path": capture}, resolved_cmd=None, hold_sec=duration)
            intervals += 1
            elapsed += result["dsp_dur"]
            wall += result["wall_dur"]
            cmd += result["cmd_dur"]
            if rc:
                return rc, result
            if ((result.get("observation") or {}).get("new") or result.get("transition_ms")
                    or result.get("walking_stop")):
                result.update(dsp_dur=round(elapsed, 3), wall_dur=round(wall, 3), cmd_dur=round(cmd, 3),
                              intervals=idx + 1, requested_hold_sec=hold_sec,
                              overhead_ms=round(max(0, wall-cmd)*1000, 1))
                return rc, result
            if sample is not None and result["shot"]:
                frames.append(Path(result["shot"]))
                times.append(elapsed)
        result.update(dsp_dur=round(elapsed, 3), wall_dur=round(wall, 3), cmd_dur=round(cmd, 3),
                      hold_sec=hold_sec, intervals=intervals, shot=result["shot"] if shot else None,
                      overhead_ms=round(max(0, wall-cmd)*1000, 1))
        if motion_out:
            if len(frames) >= 2:
                result["motion_summary"] = build_motion_strip(frames, motion_out, times)
                result["motion_strip"] = str(motion_out.resolve())
                if result["motion_summary"]["moving_area_pct"] >= 5:
                    result["motion_note"] = f"请先查看 {motion_out.name}，确认移动方向。"
            else:
                result["motion_error"] = "Not enough frozen frames for the motion strip."
        if ear:
            result["audio_ear"] = run_frozen_helper(build_audio_ear_cmd(options["take"], is_dwell=True,
                                                                         active_dur_sec=elapsed))
    return rc, result


def _one_interval(
    *,
    take: str,
    log_path: Path,
    ffmpeg: str,
    shot_path: Path | None,
    visited_path: Path | None,
    audio_ear: bool,
    hold_sec: float,
    resolved_cmd: list[str] | None,
    motion_out: Path | None = None,
    open_terrain: bool = False,
    allow_drop: bool = False,
    alert_shot: Path | None = None,
    verify_picture: bool = False,
    jump_runner=None,
    step_control=None,
) -> tuple[int, dict[str, Any]]:
    inproc = jump_runner or (parse_inprocess_action(resolved_cmd) if resolved_cmd is not None else None)
    check_log_ready_for_resume(log_path)

    prev_thumb = (
        load_shot_thumb(shot_path, max_age_sec=SCENE_DELTA_MAX_AGE_SEC)
        if shot_path is not None
        else None
    )

    motion = {}
    hwnd = 0
    if motion_out is not None and resolved_cmd is None:
        try:
            pid = int(capture_pause.current_process()[0])
            hwnd = find_main_hwnd(pid)
            if not hwnd:
                motion["motion_error"] = f"Could not find visible game window for pid={pid}."
        except Exception as exc:
            motion["motion_error"] = str(exc)

    cmd_rc = 0
    cmd_stdout = ""
    cmd_stderr = ""
    cmd_dur = 0.0
    freeze_data: dict[str, Any] | None = None
    game_pid = capture_pause.current_process()[0]
    scout_watch = None

    with ExitStack() as stack:
        if isinstance(inproc, flight.AltitudeAction):
            inproc.prepare(game_pid)
            stack.callback(inproc.close)
        protocol = capture_pause.recording_protocol()
        if protocol >= 8:
            live_hold = capture_pause.request("survival_status", game_pid, prepare_recording=verify_picture)
            if live_hold.get("survival", {}).get("dead") and (resolved_cmd is not None or step_control is not None):
                raise RuntimeError("角色已死亡，已停止发送操作键。收录过场请用 dwell。")
        picture = None
        if verify_picture:
            if protocol < 8 and isinstance(inproc, InProcessSignalscope) and inproc.scan_window:
                capture_pause.prepare_recording_status(game_pid)
            try:
                from picture_guard import StepCapture
            except ModuleNotFoundError as exc:
                if exc.name != "picture_guard":
                    raise
                raise RuntimeError("缺少录屏验画模块。") from exc
            picture = StepCapture(ROOT / take, game_pid, ffmpeg)
            stack.callback(picture.close)
            picture.start()
        if inproc is not None and not isinstance(inproc, flight.AltitudeAction):
            inproc.prepare()
        tmp_dir = None
        legacy_timer = None
        done = threading.Event()
        completion_timeout = inproc.scan_window if isinstance(inproc, InProcessSignalscope) else 0.
        if protocol >= 8 and isinstance(inproc, flight.AltitudeAction) and inproc.action == "landing-view":
            completion_timeout = 3.2
        if protocol >= 8 and isinstance(inproc, (InProcessFlow, InProcessPoint)):
            completion_timeout = 38. if isinstance(inproc, InProcessFlow) else 21.
            if isinstance(inproc, InProcessPoint):
                from point import action_timeout
                completion_timeout = action_timeout(inproc.action) + 2.
        if protocol >= 8 and any(mode in ("liftoff", "cruise") for mode, _ in _input_steps(resolved_cmd or [])):
            completion_timeout = estimate_input_exe_sec(resolved_cmd) + 2.
        air_seconds = 0.
        pulse = None
        if protocol >= 8:
            live = live_hold.get("survival") or {}
            manual = resolved_cmd is None or (_command_parts(resolved_cmd)[0] == "input.exe"
                      and not any(mode == "cockpit" for mode, _ in _input_steps(resolved_cmd)))
            requested = (estimate_input_exe_sec(resolved_cmd or []) or 0.) + hold_sec
            if (manual and inproc is None and step_control is None and requested > 0
                    and live_hold.get("capture_paused") and live_hold.get("audio_paused")
                    and not live_hold.get("checkpoint_locked") and not live.get("dead")):
                air_seconds = requested
        mouse = None
        if (inproc is None and resolved_cmd and Path(resolved_cmd[0]).resolve() == ROOT / "input.exe"
                and (air_seconds or any(mode in ("button", "hold-button") for mode, _ in _input_steps(resolved_cmd)))):
            mouse = stack.enter_context(ready_mouse_input(resolved_cmd, game_pid))
        resume_data = None
        if protocol < 2 and open_terrain:
            if inproc is not None:
                inproc.close()
            raise RuntimeError("当前模组无法核实大平地，请去掉 --open-terrain，改用短步。")
        try:
            began = time.monotonic()
            action = ("plain_step" if open_terrain else "short_step") if protocol >= 2 else "resume"
            if allow_drop:
                action = "drop_step"
            if isinstance(inproc, InProcessPoint) and inproc.continuation:
                action = "jump_continue"
            if protocol >= 3 and resolved_cmd is None and step_control is None:
                action = "observe_step"
            if picture is not None:
                picture.armed = True
            try:
                step = step_control
                if protocol >= 8 and step is None:
                    estimated = estimate_input_exe_sec(resolved_cmd or [])
                    seconds = (estimated if estimated is not None else (1.25 if resolved_cmd else 0)) + hold_sec
                    step = (0, max(.04, seconds), 2., 0)
                if step and protocol >= 8 and not (air_seconds or completion_timeout):
                    if step[0] == 4:
                        raise ValueError(survival.GLIDE_CLOSED)
                    step = (survival.native_step_mode(game_pid, live, step[0]), *step[1:])
                if completion_timeout:
                    held = live_hold if protocol >= 8 else capture_pause.request("status", game_pid)
                    if held.get("checkpoint_locked"):
                        raise RuntimeError("现场已锁定，动作未执行。")
                    pulse = airborne_step.Pulse(game_pid, completion_timeout, held["dsp_time"], until_done=True)
                    stack.callback(pulse.close)
                    resume_data = pulse.read()
                elif air_seconds:
                    pulse = airborne_step.Pulse(game_pid, air_seconds, live_hold["dsp_time"])
                    stack.callback(pulse.close)
                    resume_data = pulse.read()
                else:
                    resume_data = capture_pause.request(action, game_pid, **({"step": step} if step else {}))
            except Exception:
                if picture is not None and pulse is None:
                    capture_pause.freeze_recording(game_pid)
                raise
            early_stop = resume_data.get("recorded_start") is not None
            if early_stop:
                resume_data = resume_data["recorded_start"]
            resume_data["action"] = "resume"
            if resume_data.get("audio_paused") or resume_data.get("capture_paused"):
                if picture is not None and resume_data.get("capture_paused"):
                    picture.armed = False
                if protocol >= 8 and resume_data.get("capture_paused"):
                    stopped = capture_pause.request("survival_status", game_pid).get("survival") or {}
                    if stopped.get("reason"):
                        raise RuntimeError("起步即急停：" + stopped["reason"])
                raise RuntimeError("Game refused to resume audio; verify foreground and native pause state.")
            if picture is not None:
                resume_data["picture_id"] = picture.key
            if mouse is not None and not early_stop:
                mouse.stdin.write("GO\n")
                mouse.stdin.flush()
            append_pause_log(log_path, resume_data)
            if not early_stop and step_control and step_control[0] == 3 and step[0] == 5:
                scout_watch = stack.enter_context(ThreadPoolExecutor(max_workers=1)).submit(
                    survival.watch_scout_support, game_pid, done)
            if protocol < 2 and not completion_timeout:
                # The live, older DLL can freeze, but cannot arm its own deadline.
                def stop_old_step():
                    if not done.wait(max(0, began + 1.15 - time.monotonic())):
                        return capture_pause.freeze_recording(game_pid)
                legacy_timer = stack.enter_context(ThreadPoolExecutor(max_workers=1)).submit(stop_old_step)
            if early_stop:
                cmd_rc = 1
                cmd_stderr = "起步已被保护收住，本步已收录。先看冻结画面。"
            elif inproc is not None:
                t0 = time.monotonic()
                try:
                    cmd_rc, cmd_stdout, cmd_stderr = inproc.run()
                except Exception as exc:
                    cmd_rc = 1
                    cmd_stderr = str(exc)
                cmd_dur = time.monotonic() - t0
                if cmd_rc == 0 and hold_sec > 0.0:
                    time.sleep(hold_sec)
            elif resolved_cmd is not None:
                t0 = time.monotonic()
                if mouse is not None:
                    stdout, stderr = mouse.communicate()
                    cmd_rc = mouse.returncode
                else:
                    proc = subprocess.run(resolved_cmd, capture_output=True, text=True,
                                          encoding="utf-8", errors="replace")
                    stdout, stderr, cmd_rc = proc.stdout, proc.stderr, proc.returncode
                cmd_dur = time.monotonic() - t0
                cmd_stdout = stdout.strip()
                cmd_stderr = stderr.strip()
                if cmd_rc == 0 and hold_sec > 0.0:
                    time.sleep(hold_sec)
            else:
                t0 = time.monotonic()
                if hwnd:
                    try:
                        tmp_dir = Path(stack.enter_context(tempfile.TemporaryDirectory()))
                        window = max(0.65, hold_sec - 0.08)
                        cmd = [ffmpeg, "-nostdin", "-y", "-v", "error", "-f", "lavfi", "-i",
                               f"gfxcapture=hwnd={hwnd}:capture_cursor=0:max_framerate=30,hwdownload,format=bgra",
                               "-t", f"{window:.3f}", "-vf", f"fps={4 / window:.3f},scale=640:-2",
                               "-frames:v", "4", str(tmp_dir / "f%02d.png")]
                        proc = subprocess.Popen(cmd, stderr=subprocess.PIPE, stdout=subprocess.DEVNULL,
                                                encoding="utf-8", errors="replace")
                        try:
                            _, err = proc.communicate(timeout=max(0, t0 + hold_sec + 0.5 - time.monotonic()))
                            if proc.returncode:
                                motion["motion_error"] = err.strip() or f"ffmpeg exited with {proc.returncode}"
                        finally:
                            if proc.poll() is None:
                                proc.kill()
                                proc.communicate()
                    except Exception as exc:
                        motion["motion_error"] = str(exc)
                if not step_control:
                    time.sleep(max(0, t0 + hold_sec - time.monotonic()))
                cmd_dur = time.monotonic() - t0
            if step_control and not cmd_rc:
                with mmap.mmap(-1, 64, tagname=capture_pause.CHANNEL, access=mmap.ACCESS_READ) as page:
                    deadline = time.monotonic() + 1.45
                    while not struct.unpack_from('<i', page, 52)[0] and time.monotonic() < deadline:
                        time.sleep(.008)
        finally:
            try:
                done.set()
                freeze_data = legacy_timer.result() if legacy_timer is not None else None
                if freeze_data is not None:
                    freeze_data["step_limited"] = True
                if resume_data is not None and not resume_data.get("capture_paused"):
                    if freeze_data is None:
                        if pulse is not None:
                            freeze_data = pulse.finish(cancelled=bool(cmd_rc or sys.exc_info()[0]))
                            if freeze_data.get("manual_error"):
                                cmd_rc = cmd_rc or 1
                                cmd_stderr = cmd_stderr or freeze_data["manual_error"]
                        else:
                            freeze_data = capture_pause.freeze_recording(game_pid)
                    if step and step[0] == 5:
                        # Old DLLs publish proximity to ice even in their native-input mode.
                        # Their raw flag describes the surface, not an active controller.
                        info = freeze_data.get("survival")
                        if info:
                            info.update(iceControl=False, autoIceControl=False)
                    if scout_watch:
                        reason = scout_watch.result()
                        info = freeze_data.setdefault("survival", {})
                        if reason and info.get("reason") in (None, survival.BEAT):
                            info["reason"] = reason
                    if picture is not None:
                        freeze_data["picture_id"] = picture.key
                    append_pause_log(log_path, freeze_data)
                    if picture is not None:
                        try:
                            picture_source = picture.finish(resume_data, freeze_data)
                        except Exception as exc:
                            if cmd_rc or cmd_stderr:
                                raise RuntimeError(f"子命令退出 {cmd_rc}，{cmd_stderr or cmd_stdout}；验画：{exc}") from exc
                            raise
            finally:
                if inproc is not None:
                    inproc.close()

        if tmp_dir is not None:
            try:
                paths = sorted(tmp_dir.glob("f*.png"))
                if len(paths) < 2:
                    motion.setdefault("motion_error", f"Only {len(paths)} motion frames captured.")
                else:
                    times = [i * window / 4 for i in range(len(paths))]
                    motion["motion_summary"] = build_motion_strip(paths, motion_out, times)
                    motion["motion_strip"] = str(motion_out.resolve())
            except Exception as exc:
                motion["motion_error"] = str(exc)

    assert freeze_data is not None
    dsp_dur = round(float(freeze_data["dsp_time"]) - float(resume_data["dsp_time"]), 3)
    wall_dur = round((int(freeze_data["ms"]) - int(resume_data["ms"])) / 1000.0, 3)
    planned_active = cmd_dur + (hold_sec if resolved_cmd is not None and cmd_rc == 0 else 0.0)
    overhead_ms = round(max(0.0, (wall_dur - planned_active) * 1000.0), 1)
    total_dsp_sec = compute_total_dsp(log_path)
    if freeze_data.get("step_limited"):
        # A navigation task interrupted by this freeze has not arrived at its target.
        selected_jump = isinstance(inproc, InProcessPoint) and inproc.action in ("jump", "assess")
        if not selected_jump and cmd_rc == 0 and not cmd_stderr and not cmd_stdout.lstrip().startswith(('{', '已离开近地层', '原生自动驾驶已接手')):
            cmd_rc, cmd_stdout = 0, "本步已冻结。看当前画面再决定下一步。"
            if open_terrain and not freeze_data.get("walking_stop") and not freeze_data.get("observation_flags"):
                cmd_stdout = "周围地形未通过长步检查，已按普通步时限收步。看清下一段平缓通路后再接着走。"
    deferred = freeze_data.get("transition", {}).get("deferred_ms", 0)
    # The cap validates requested time. A full-length action can take another
    # render frame and mixer block to acknowledge its end.
    measured_limit = max(DEFAULT_MAX_INPUT_SEC, (completion_timeout or air_seconds or (step[1] if protocol >= 10 and step else 0)) + .15)
    measured_active = dsp_dur if pulse is not None else max(wall_dur, dsp_dur)
    timing_note = None
    if not open_terrain and measured_active - deferred/1000 > measured_limit:
        timing_note = f"本拍实录 {dsp_dur:.3f} 秒，预计上限 {measured_limit:g} 秒。"
        if pulse is None or freeze_data.get("manual_error") or not (
                freeze_data.get("capture_paused") and freeze_data.get("audio_paused")):
            cmd_rc = 1
            cmd_stderr += " " + timing_note

    result: dict[str, Any] = {
        **motion,
        "ok": cmd_rc == 0,
        "take": take,
        "pid": int(freeze_data["pid"]),
        "in_process": inproc is not None,
        "cmd_rc": cmd_rc,
        "step_limited": bool(freeze_data.get("step_limited")),
        "dsp_dur": dsp_dur,
        "wall_dur": wall_dur,
        "cmd_dur": round(cmd_dur, 3),
        "hold_sec": round(hold_sec, 3),
        "overhead_ms": overhead_ms,
        "dsp_end": round(float(freeze_data["dsp_time"]), 3),
        "game_time": round(float(freeze_data["game_time"]), 3),
        "total_dsp_sec": total_dsp_sec,
        "audio_paused": bool(freeze_data["audio_paused"]),
        "capture_paused": bool(freeze_data["capture_paused"]),
        "shot": None,
        "cmd_stdout": cmd_stdout,
        "cmd_stderr": cmd_stderr,
    }

    info = freeze_data.get("survival") or {}
    if timing_note:
        result["timing_note"] = timing_note
    if info.get("notice"):
        result["observation"] = {"signals": [info["notice"]], "new": False}
    if early_stop:
        result["stopped_at_start"] = True
    if info.get("reason") or info.get("dead") or step_control or info.get("velocity") is not None:
        result["survival"] = info
        if info.get("reason") not in (None, survival.BEAT, "悬停已稳住"):
            result["observation"] = {"signals": [info["reason"]], "new": True, "急停": info}
    speed = info.get("velocity")
    if speed is not None and not info.get("dead"):
        result["身上速度"] = note = speed_reading(speed)
        result.setdefault("observation", {"signals": [], "new": False})["身上速度"] = note
    if deferred:
        result["transition_ms"] = deferred
        shot_path = alert_shot or shot_path or DEFAULT_SHOT
    if "legacy_walk_limited" in cmd_stdout.splitlines():
        result["footing_note"] = "这次按键已发完，当前旧模组曾压住步行。可以直接向前跳或喷气。"
    elif freeze_data.get("support_turned"):
        result["footing_note"] = "刚才身体的上下方向变了。先看看脚下的支撑面朝哪边。"
    if isinstance(inproc, InProcessPoint) and inproc.landing_reading is not None:
        result["landing_reading"] = inproc.landing_reading
    if isinstance(inproc, InProcessPoint) and inproc.approach_reading is not None:
        result["靠近目标"] = inproc.approach_reading
        if inproc.approach_reading.get("移动方式") == "飞船着陆":
            result["靠近目标"] = dict(inproc.approach_reading)
            result["靠近目标"]["游戏用时_秒"] = round(freeze_data["game_time"] - resume_data["game_time"], 4)
    if isinstance(inproc, InProcessPoint) and inproc.boarding_reading:
        result["登船"] = inproc.boarding_reading
    if isinstance(inproc, InProcessPoint) and inproc.action == "look":
        from point import look_motion_note
        note = look_motion_note(freeze_data.get("survival") or {})
        if note:
            result["jetpack_note"] = note
    reason = freeze_data.get("walking_stop")
    if reason in (1, 2, 3):
        result["walking_stop_code"] = reason
        result["walking_stop"] = {1:"地形读数显示前方落脚不稳。", 2:"前方可能有阻挡，或这一步未测到前进。",
                                  3:"脚下的重力方向刚变了。"}[reason]
        shot_path = alert_shot or shot_path or DEFAULT_SHOT
    if picture is not None:
        result["picture_verified"] = picture_source
        if (cmd_rc == 0 and shot_path is not None and cmd_stdout.startswith("glance_ms=")
                and _command_parts(resolved_cmd or []) in (("input.exe", ["cockpit", "glance", "left"]),
                                                           ("input.exe", ["cockpit", "glance", "right"]))):
            try:
                when = int(cmd_stdout.removeprefix("glance_ms="))
                view = shot_path.with_name(shot_path.stem + "-glance.jpg")
                picture.save_glance(view, when, resume_data["ms"], freeze_data["ms"])
                result["glance_view"] = str(view.resolve())
            except (OSError, ValueError, subprocess.SubprocessError):
                result["glance_note"] = "这一眼没有取得可靠的侧窗画面，按实际看到的内容继续。"
        if picture.review_ranges:
            result["picture_verified"] = "review"
            result["picture_source"] = picture_source
            result["picture_note"] = "短暂画面差异已记下，照常接下一步。"
        if picture.adaptive:
            result["backup_recorded"] = picture.backup_recorded
    flags = int(freeze_data.get("observation_flags", 0))
    if pulse is not None or protocol >= 10:
        flags &= ~(1 | 4 | 8 | 16)
    if flags:
        signs = [label for bit, label in ((1, "刚失去脚下支撑"), (2, "重力或身体受力明显变化"),
                                          (4, CLOSING_SURFACE), (8, "正在快速远离近处表面"))
                 if flags & bit]
        obs = result.setdefault("observation", {"signals": [], "new": False})
        obs["signals"].extend(signs)
        obs["new"] |= bool(flags & 16)
        result["motion_note"] = "先看冻结画面，短转镜找运动方向和可见落点。选一条看得见的路线，短动一下，再看距离怎样变。"
        if flags & 32:
            result["motion_note"] = "本步运动状态暂时读不到。请看冻结画面，按眼前情况短步操作。"
            result["observation"]["status"] = "unavailable"
        shot_path = alert_shot or shot_path or DEFAULT_SHOT

    if shot_path is not None:
        captured, shot_err = capture_shot(ffmpeg, int(freeze_data["pid"]), shot_path)
        result["shot"] = captured
        if shot_err:
            result["shot_error"] = shot_err
        elif captured is not None and prev_thumb is not None:
            curr_thumb = load_shot_thumb(shot_path)
            delta = compute_scene_delta(prev_thumb, curr_thumb)
            if delta is not None:
                result["scene_delta"] = delta
                if not flags and resolved_cmd is None and delta["changed"]:
                    result["motion_note"] = (
                        "停留时画面仍在变化。先看脚下和参照物；确认是自动运镜时，可再补一次 dwell。"
                    )

    summary = result.get("motion_summary", {})
    if result.get("motion_strip") and (
        summary.get("overall", {}).get("direction", "static") != "static"
        or summary.get("moving_area_pct", 0) >= 5
    ):
        note = f"请先查看 {Path(result['motion_strip']).name}，确认真实移动方向后再判断或离开。"
        result["motion_note"] = "\n".join(filter(None, (result.get("motion_note"), note)))

    if visited_path is not None:
        result["visited"] = run_frozen_helper(
            [sys.executable, str(ROOT / "visited_space.py"), "view", "--output", str(visited_path)]
        )

    if audio_ear and not flags:
        result["audio_ear"] = run_frozen_helper(
            build_audio_ear_cmd(take, is_dwell=resolved_cmd is None, active_dur_sec=dsp_dur)
        )

    if isinstance(inproc, InProcessSignalscope) and cmd_stdout:
        result["信号镜"] = signalscope.actor_reading(json.loads(cmd_stdout))
    notice = flight.route_warning(game_pid, int(resume_data["ms"]))
    if not cmd_rc and "原生自动驾驶已接手。" in cmd_stdout.splitlines():
        result["自动驾驶"]="原生自动驾驶已接手。"
    if notice or (cmd_stdout.startswith("已离开近地层") and not cmd_rc):
        result.setdefault("observation", {"signals": [], "new": False})["signals"].append(notice or cmd_stdout)
    return command_result(cmd_rc, result)


def speed_reading(speed):
    return {"右": round(speed[0], 2), "上": round(speed[1], 2),
            "前": round(speed[2], 2), "单位": "米/秒"}


def command_result(rc, result):
    message = result.get('cmd_stderr', '').strip()
    try:
        child = json.loads(result.get('cmd_stdout', ''))
        if isinstance(child, dict) and (child.get('ok') is False or child.get('error')):
            message = str(child.get('error') or child)
    except ValueError:
        pass
    if rc or message:
        message = message or result.get('cmd_stdout') or f'子命令退出码 {rc}'
        result.update(ok=False, cmd_rc=rc or 1, error=message)
        result.setdefault('observation', {'signals': [], 'new': False})['error'] = message
        return rc or 1, result
    return 0, result


def add_common_flags(parser: argparse.ArgumentParser) -> None:
    parser.add_argument("--take", required=True, help="Recording take name, e.g. ep01-v3-b3")
    parser.add_argument("--log", type=Path, default=None, help="Pause log path (default: <take>-pause.jsonl)")
    parser.add_argument("--shot", type=Path, default=DEFAULT_SHOT, help="Post-freeze screenshot path")
    parser.add_argument("--no-shot", action="store_true", help="兼容旧参数；默认仍返回冻结截图。")
    parser.add_argument("--visited", type=Path, default=None, help="Optional visited-space PNG output after freeze")
    parser.add_argument("--terrain", nargs="?", const=ROOT / "terrain-map.png", default=None, type=Path,
                        help="Draw visible terrain after the action (optional PNG path).")
    parser.add_argument("--audio-ear", action="store_true", help="Run audio_ear.py listen after freeze")
    parser.add_argument("--actor-frame", action="store_true", help="本次显式使用旧版单帧文字转述。")
    parser.add_argument("--focus", default="", help="本拍想亲自核对的眼前特征。")
    parser.add_argument("--ffmpeg", default=DEFAULT_FFMPEG, help="Path to ffmpeg.exe")


def compute_reading_dwell_sec(chars: int, comment: bool = False, extra: float = 0.0) -> float:
    if type(chars) is not int or chars < 1:
        raise ValueError("--chars must be a positive integer.")
    if not 0.0 <= extra <= 10.0:
        raise ValueError("--extra must be between 0.0 and 10.0 seconds.")
    raw = min(chars, 74) / 5.0 + 0.6 + (2.2 if comment else 0.0) + extra
    return round(min(20.0, max(2.0, raw)), 2)


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        description="Atomic Outer Wilds action runner: resume -> run/dwell -> immediate freeze -> inspect."
    )
    sub = parser.add_subparsers(dest="subcommand", required=True)

    see = sub.add_parser("see", help="取得冻结现场的新截图。")
    see.add_argument("--actor-frame", action="store_true", help="仅本次使用旧版单帧文字转述。")
    see.add_argument("--take", required=True)
    see.add_argument("--log", type=Path)
    see.add_argument("--ffmpeg", default=DEFAULT_FFMPEG)
    see.add_argument("--goal", help="我这一段自己定的目标。")
    see.add_argument("--focus", default="", help="这一眼想核对什么。")
    see.add_argument("--view", default="现场", help="看当前现场，或选回执里的图名，如地貌、足迹、侦察1。")
    note = sub.add_parser("note", help="把自己此刻的一句话记在当前冻结画面。")
    recall = sub.add_parser("recall", help="查看本段录到哪里，以及自己现场留下的原话。")
    for command in (note, recall):
        command.add_argument("--take", required=True)
        command.add_argument("--log", type=Path, help="使用自定义暂停日志时传入同一路径。")
    note.add_argument("text", help="这一刻自己的原话、猜想或下一步打算。")

    p_run = sub.add_parser("run", help="Resume, execute one coherent movement/action command, then freeze.")
    add_common_flags(p_run)
    p_run.add_argument("--allow-drop", action="store_true", help="兼容旧指令，手动移动默认可迈下边沿。")
    p_run.add_argument("--landing-view", action="store_true", help="Compare the game view before and after this flight input.")
    p_run.add_argument("--shore", action="store_true", help="Check the near shore after this short swimming step.")
    p_run.add_argument(
        "--open-terrain", action="store_true",
        help="兼容旧指令；手动移动默认按请求时长执行。",
    )
    p_run.add_argument(
        "--hold",
        type=float,
        default=0.0,
        help="动作完成后额外留镜的秒数（0～4）。",
    )
    p_run.add_argument("cmd", nargs=argparse.REMAINDER, help="Command to execute (prefix with '--').")

    look = sub.add_parser("look",help="原地平视，或按角度转向。向右、向上为正。")
    add_common_flags(look)
    look.add_argument("level",nargs="?",choices=["horizon"])
    look.add_argument("--yaw",type=float)
    look.add_argument("--pitch",type=float)
    look.set_defaults(hold=0.,open_terrain=False,landing_view=False)
    cabin = sub.add_parser("cabin",help="从停稳的船里走出舱口，或在舱外走入光束登船。")
    add_common_flags(cabin)
    cabin.add_argument("direction", choices=("exit","board","suit","lift","wake"))
    cabin.set_defaults(hold=0., open_terrain=False, landing_view=False)
    reach = sub.add_parser("reach",help="飞船选地着陆、贴重力水晶或踩窄梯。室外赶路用 run 手控。")
    add_common_flags(reach)
    reach.add_argument("point",nargs="+",help="画面横纵比例 x y，或 again 继续靠近同一点。")
    reach.add_argument("--land",action="store_true",help="驾驶飞船，在所选空地落稳。")
    reach.add_argument("--look",nargs=2,metavar=("X","Y"),help="落脚后看向选中的可见实体。")
    reach.set_defaults(hold=0., open_terrain=False, landing_view=False)
    pilot = sub.add_parser("pilot", help="One short cockpit maneuver, then freeze and inspect.")
    add_common_flags(pilot)
    pilot.add_argument("action", choices=PILOT_ACTIONS)
    pilot.set_defaults(hold=0.0, open_terrain=False)
    suit = sub.add_parser("eva", help="舱外空中保持视角，观察或短推后冻结。")
    add_common_flags(suit)
    suit.add_argument("action", choices=(*eva.ACTIONS, "stop", "approach"), metavar="{"+",".join((*eva.ACTIONS, "approach"))+"}")
    suit.add_argument("--seconds", type=float, default=None)
    suit.add_argument("--stop-distance", type=float, default=2.)
    slide = sub.add_parser("glide", help=survival.GLIDE_CLOSED)
    add_common_flags(slide)
    slide.add_argument("action", choices=("forward", "brake", "left", "right", "up", "down"))
    slide.add_argument("--seconds", type=float, default=.45)
    scout = sub.add_parser("scout-sweep", help="原地发射侦察兵，逐拍核对监视屏。")
    add_common_flags(scout)
    scout.add_argument("--steps", type=int, default=6)

    p_dwell = sub.add_parser("dwell", help="Intentional unpaused pause to read text, watch demos, or enjoy BGM.")
    add_common_flags(p_dwell)
    p_dwell.add_argument("--motion", action="store_true")
    p_dwell.add_argument("--no-motion", action="store_true",
                         help="Disable automatic motion-strip capture during non-reading dwells.")
    p_dwell.add_argument("--motion-out", type=Path, default=ROOT / "motion-strip.jpg")
    duration = p_dwell.add_mutually_exclusive_group(required=True)
    duration.add_argument("--sec", type=float, help="Seconds (0.2..20.0) to let the game run.")
    duration.add_argument("--chars", type=int, help="Number of Chinese characters on the page.")
    p_dwell.add_argument("--comment", action="store_true", help="Allow 2.2 seconds for a comment with --chars.")
    p_dwell.add_argument("--extra", type=float, default=0.0, help="Additional reading buffer (0..10 seconds).")

    return parser


DIRECT_HINT = "请直接查看 shot 截图再决定下一步动作"


def direct_receipt(payload):
    result = actor_feedback.feedback(payload)
    # Keep native types for speeds and contact readings, and preserve the
    # original paths for all the pictures produced by this action.
    for key in ("ok", "error", "pid", "audio_paused", "capture_paused", "shot",
                "shot_error", "picture_verified", "身上速度", "walking_stop_code",
                "landing_reading", "scout", "eva", "visited", "stopped_at_start",
                "glance_note", "landing_note", "shore_note", "motion_error",
                "backup_recorded", "picture_note", "timing_note",
                *actor_feedback.VIEWS.values()):
        if payload.get(key) is not None:
            result[key] = payload[key]
    observation = payload.get("observation") or {}
    for key in ("方位", "来路", "身上速度", "移动模式", "picture_verified"):
        result.setdefault(key, payload.get(key))
    if observation.get("footing"):
        result["脚下"] = observation["footing"]
    if observation.get("signals"):
        result["提示"] = observation["signals"]
    if payload.get("survival", {}).get("dead"):
        result["dead"] = True
    if payload.get("shot"):
        result["hint"] = DIRECT_HINT
    return result


def views_path(take):
    return ROOT / (take + "-本拍辅助图.json")


def remember_views(take, payload):
    path = views_path(take)
    views = actor_feedback.current_views(payload)
    if views and "dsp_end" in payload:
        recording_notes.store_note(path, dict(pid=payload["pid"], dsp=payload["dsp_end"], views=views))
    else:
        path.unlink(missing_ok=True)


def see_direct(args, piece, live):
    from visited_space import compass, compass_lines
    pid = piece["pid"]
    shot, error = capture_shot(args.ffmpeg, pid, DEFAULT_SHOT)
    if error or not shot:
        raise ValueError("未取得冻结现场的新图：" + str(error or "无截图"))
    surface = compass(pid)
    footing = known_bodies.look_at_footing(pid)
    info = live.get("survival") or {}
    end = piece["last"]
    picture = None
    if end.get("picture_id"):
        path = ROOT / (args.take + "-picture") / (end["picture_id"] + ".json")
        if path.is_file():
            record = recording_notes.read_object(path)
            picture = "review" if record.get("review_ranges_ms") else record.get("source")
    result = dict(ok=True, shot=shot, hint=DIRECT_HINT, pid=pid,
                  capture_paused=True, audio_paused=True, dsp_end=live["dsp_time"],
                  total_dsp_sec=piece["take_sec"], picture_verified=picture,
                  方位=" ｜ ".join(compass_lines(surface)), 来路=surface.get("arrival_note"),
                  脚下=footing.get("state"), 移动模式=(footing.get("movement") or {}).get("note"),
                  dead=info.get("dead"))
    if piece["pending"]:
        result["picture_note"] = "本拍原片仍待验画。"
    result["身上速度"] = (speed_reading(info["velocity"]) if info.get("velocity") is not None
                          and not info.get("dead") else None)
    if args.goal:
        result["目标"] = args.goal
    if args.focus:
        result["看图重点"] = args.focus
    if args.view != "现场":
        path = views_path(args.take)
        try:
            saved = recording_notes.read_object(path)
        except (OSError, ValueError):
            saved = {}
        if (saved.get("pid"), saved.get("dsp")) == (pid, round(live["dsp_time"], 3)):
            views = saved["views"]
            if args.view in views:
                try:
                    actor_feedback.view_image(views, args.view)
                    result["view"] = views[args.view][0]
                except (ValueError, OSError):
                    pass
        if "view" not in result:
            result["view_note"] = "本拍没有可核对的这张辅助图，请查看 shot。"
    return result


def see_frozen(args, log_path):
    """Read the current take without waking the game or replaying an input."""
    recording_notes.take_group(args.take)
    with action_lock():
        piece = recording_notes.take_info(ROOT, args.take, log_path)
        pid = capture_pause.current_process()[0]
        if piece["pid"] != pid or piece["stopped"] or (getattr(args, "actor_frame", False) and piece["pending"]):
            raise ValueError("当前进程与已开录的原料对不上，或上一步尚未收好。请核对现场。")
        audio = recording_notes.master_audio.request("status", pid)
        if not audio["recording"] or not audio["path"] or Path(audio["path"]) != Path(piece["audio_path"]):
            raise ValueError("当前正在录的原料和这次看图的 take 对不上。")
        if not getattr(args, "actor_frame", False) and capture_pause.recording_protocol() >= 8:
            live = capture_pause.request("survival_status", pid, prepare_recording=True)
        else:
            live = capture_pause.prepare_recording_status(pid)
        end = piece["last"]
        dsp = live["dsp_time"]
        if (not live["capture_paused"] or not live["audio_paused"] or live["time_scale"] != 0
                or end and (end["action"] != "freeze" or round(end["dsp_time"]*48000) != round(dsp*48000))):
            raise ValueError("只能在与本 take 对应的冻结画面看图。")
        if not getattr(args, "actor_frame", False):
            return see_direct(args, piece, live)
        import actor_frame
        path = actor_frame.state_path(ROOT, args.take)
        state = actor_frame.load_state(path)
        stamp = [pid, round(round(dsp, 3) * 1000)]
        previous = state["pending"] or (state["recent"][-1] if state["recent"] else {})
        if previous.get("stamp") != stamp:
            state["views"] = {}
        if args.view == "现场":
            shot, error = capture_shot(args.ffmpeg, pid, DEFAULT_SHOT)
            if error or not shot:
                raise ValueError("未取得冻结现场的新图：" + str(error or "无截图"))
            image = Path(shot).read_bytes()
        else:
            image = actor_feedback.view_image(state.get("views", {}), args.view)
        if previous.get("stamp") == stamp and "location" in previous:
            location = previous["location"]
        else:
            from visited_space import compass
            from revisit_memory import travel_state
            surface = compass(pid, include_planet=True)
            location = None
            if surface.get("planet") and surface.get("facing") != "ship" and travel_state() == "ground":
                location = dict(planet=surface["planet"], point=[surface["lat"], surface["lon"]])
        actor_frame.queue(path, state, stamp=stamp, did="观察当前冻结画面",
                          result={"total_dsp_sec": piece["take_sec"]}, focus=args.focus, goal=args.goal,
                          observe=True, view=args.view, location=location)
    return actor_frame.finish(ROOT, args.take, state, image)


def main() -> int:
    configure_stdio()
    parser = build_parser()
    args = parser.parse_args()
    if args.subcommand == "glide":
        print(json.dumps({"ok": False, "error": survival.GLIDE_CLOSED}, ensure_ascii=False), file=sys.stderr)
        return 2

    log_path = args.log if args.log is not None else (ROOT / f"{args.take}-pause.jsonl")
    if args.subcommand == "see":
        try:
            print(json.dumps(see_frozen(args, log_path), ensure_ascii=False))
            return 0
        except (OSError, RuntimeError, ValueError, KeyError) as exc:
            print(json.dumps({"ok": False, "error": str(exc)}, ensure_ascii=False), file=sys.stderr)
            return 1
    if args.subcommand in ("note", "recall"):
        try:
            if args.subcommand == "note":
                report = recording_notes.add_note(ROOT, args.take, args.text, log_path)
            else:
                report = recording_notes.recall(ROOT, args.take, log_path)
        except (OSError, RuntimeError, ValueError, KeyError) as exc:
            print(json.dumps({"ok": False, "error": str(exc)}, ensure_ascii=False), file=sys.stderr)
            return 1
        print(json.dumps(report, ensure_ascii=False))
        return 0
    allow_drop = getattr(args, "allow_drop", False)
    if args.subcommand == "look":
        if args.level and args.pitch is not None:
            parser.error("平视时省略 --pitch。")
        if not args.level and args.yaw is None and args.pitch is None:
            parser.error("请选择 horizon、--yaw 或 --pitch。")
        if args.pitch is not None and not -80<=args.pitch<=80:
            parser.error("--pitch 范围为 -80 到 80 度。")
        args.cmd=["point.py","look",str(args.yaw or 0.),str(0. if args.level else (100. if args.pitch is None else args.pitch))]
        args.subcommand="run"
    if args.subcommand == "cabin":
        args.cmd=["point.py",{"exit":"exit-ship","board":"board-ship"}.get(args.direction,args.direction)]
        args.subcommand="run"
    if args.subcommand == "reach":
        if args.look and (args.land or args.point==["again"]):
            parser.error("--look 用在新选的步行或背包目标上。")
        if args.point == ["again"] and not args.land:
            args.cmd = ["point.py","again"]
        elif len(args.point) == 2:
            args.cmd = ["point.py","land" if args.land else "reach",*args.point]
            if args.look: args.cmd.extend(args.look)
        else:
            parser.error("请给画面中的 x y 比例，或用 again 继续靠近上一点。")
        args.subcommand = "run"
    shot_path = None if args.actor_frame and args.no_shot else args.shot
    if args.subcommand == "pilot":
        args.cmd = pilot_command(args.action)
        args.landing_view = shot_path is not None and args.action in PILOT_INPUT_ACTIONS and not args.action.startswith("glance-")
    if getattr(args, "landing_view", False) and shot_path is None:
        parser.error("--landing-view requires a frozen screenshot; remove --no-shot.")
    if getattr(args, "shore", False) and (args.landing_view or args.open_terrain or args.no_shot):
        parser.error("找岸用普通短步并保留冻结截图，去掉 --landing-view、--open-terrain 或 --no-shot。")

    if args.subcommand in ("eva", "scout-sweep"):
        use_motion, hold_sec, resolved_cmd = False, 0., None
        if not shot_path:
            parser.error("舱外短推要保留动后画面，请去掉 --no-shot。")
    elif args.subcommand in ("run", "pilot"):
        use_motion = False
        if not 0.0 <= args.hold <= 4.0:
            parser.error("--hold must be between 0.0 and 4.0 seconds.")
        resolved_cmd = resolve_command(args.cmd)
        if "--allow-drop" in resolved_cmd:
            parser.error("--allow-drop 放在双横线前面，例：run --take 名字 --allow-drop -- input.exe move W 450 0 0")
        hold_sec = float(args.hold)
        if hold_sec and _command_parts(resolved_cmd)[0] == "signalscope.py":
            print(json.dumps({"ok": False, "error": "扫镜结束时已回报信号，请单独留镜。"}, ensure_ascii=False), file=sys.stderr)
            return 2
        planned_sec = estimate_input_exe_sec(resolved_cmd)
        if planned_sec is None:
            tool, parts = _command_parts(resolved_cmd)
            if tool == "input.exe" and "hold-button" in parts:
                print(json.dumps({"ok": False, "error": "请核对长按命令及前后动作。hold-button 需要 left、right 或 middle 和 50～5000 的整数毫秒数。"},
                                 ensure_ascii=False), file=sys.stderr)
                return 2
    else:
        resolved_cmd = None
        if args.motion and args.no_motion:
            parser.error("--motion and --no-motion cannot be used together.")
        if args.motion and args.chars is not None:
            parser.error("--motion cannot be used with --chars.")
        if args.motion and not 0.8 <= args.sec <= 10.0:
            parser.error("--motion requires --sec between 0.8 and 10.0.")
        if args.chars is not None:
            try:
                hold_sec = compute_reading_dwell_sec(args.chars, args.comment, args.extra)
            except ValueError as exc:
                parser.error(str(exc))
        else:
            if args.comment or args.extra != 0.0:
                parser.error("--comment and nonzero --extra require --chars.")
            if not 0.2 <= args.sec <= 20.0:
                parser.error("--sec must be between 0.2 and 20.0 seconds.")
            hold_sec = float(args.sec)
        use_motion = (args.chars is None) and (not args.no_motion) and (args.motion or (1.5 <= hold_sec <= 10.0))

    view_state = None
    view_image = None
    try:
        with action_lock():
            recording_notes.take_group(args.take)
            if args.actor_frame:
                import actor_frame
                view_path = actor_frame.state_path(ROOT, args.take)
                view_state = actor_frame.load_state(view_path)
                if view_state["pending"]:
                    raise ValueError("上一拍尚未看完，用 see --actor-frame 重看，不要重复动作。")
                if not shot_path:
                    raise ValueError("单帧转述需要本拍截图。")
                did = actor_frame.action_name(args)
                view_state["views"] = {}
                pending = actor_frame.queue(view_path, view_state, stamp=None,
                                            did="已请求 " + did + "（执行情况待核实）",
                                            result={}, focus=args.focus)
            location = {} if view_state is not None else None
            rc, payload = execute_interval(
                frame_location=location, direct_vision=not args.actor_frame,
                take=args.take,
                log_path=log_path,
                ffmpeg=args.ffmpeg,
                shot_path=shot_path,
                visited_path=args.visited,
                terrain=args.terrain,
                audio_ear=bool(args.audio_ear),
                hold_sec=hold_sec,
                resolved_cmd=resolved_cmd,
                open_terrain=args.subcommand == "run" and args.open_terrain,
                allow_drop=allow_drop,
                verify_picture=True,
                motion_out=args.motion_out if use_motion else None,
                reading=args.subcommand == "dwell" and args.chars is not None,
                landing_view=getattr(args, "landing_view", False),
                shore=getattr(args, "shore", False),
                eva_action=args.action if args.subcommand == "eva" else None,
                suit_seconds=getattr(args, "seconds", None) if getattr(args, "seconds", None) is not None else
                    (4. if getattr(args, "action", None) == "stop" else 1.),
                stop_distance=getattr(args, "stop_distance", 2.), scout_steps=getattr(args, "steps", None),
                lock_held=True,
            )
            if view_state is None:
                try:
                    remember_views(args.take, payload)
                except OSError as exc:
                    payload["view_note"] = f"辅助图索引未保存，请直接查看本拍返回的路径。{exc}"
                if args.focus:
                    payload["看图重点"] = args.focus
            else:
                if "dsp_end" not in payload or "pid" not in payload:
                    raise ValueError("这一步没有完整冻结回执，请核对现场再用 see；不要直接重试操作。")
                stopped = payload.get("stopped_at_start", False)
                description = "起步即被保护收住：" + did if stopped else ("已尝试 " if rc else "") + did
                pending.update(stamp=[payload["pid"], round(payload["dsp_end"] * 1000)], location=location or None,
                               did=description, result=actor_feedback.feedback(payload))
                view_state["views"] = actor_feedback.current_views(payload)
                recording_notes.store_note(view_path, view_state)
                if rc and not stopped:
                    raise ValueError("该动作已尝试：" + str(payload.get("error") or rc)
                                     + "。先用 see 核对冻结画面。")
                if payload.get("shot") and not payload.get("shot_error"):
                    view_image = Path(payload["shot"]).read_bytes()
        if view_state is not None:
            payload = {**direct_receipt(payload), **actor_frame.finish(ROOT, args.take, view_state, view_image)}
            if stopped:
                rc = 0  # Frozen view succeeded; the actor sees that the requested action was interrupted.
    except Exception as exc:
        report = {"ok": False, "error": str(exc)}
        # Even a rejected keypress can leave a valid frame to inspect. Recheck
        # the take and freeze under the lock, without ever resending the input.
        if not args.actor_frame:
            inspect = argparse.Namespace(take=args.take, ffmpeg=args.ffmpeg, view="现场",
                                         focus=args.focus, goal=None, actor_frame=False)
            try:
                report = {**see_frozen(inspect, log_path), **report}
            except (OSError, RuntimeError, ValueError, KeyError):
                pass
        print(json.dumps(report, ensure_ascii=False), file=sys.stderr)
        return 1

    if args.subcommand == "dwell" and args.chars is not None:
        payload.update(read_chars=args.chars, computed_dwell_sec=hold_sec)
    if rc:
        print(json.dumps({"ok": False, "error": payload.get("error") or payload.get("cmd_stderr") or f"退出码 {rc}"}, ensure_ascii=False), file=sys.stderr)
    print(json.dumps(payload, ensure_ascii=False))
    return rc


if __name__ == "__main__":
    raise SystemExit(main())
