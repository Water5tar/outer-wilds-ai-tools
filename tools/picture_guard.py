"""Record each active step with a fresh window capture and check it against the foreground game."""
from __future__ import annotations

from dataclasses import dataclass
import hashlib
import json
import math
import os
from pathlib import Path
import re
import subprocess
import shutil
import sys
import tempfile
import threading
import time
import uuid

import numpy as np
from PIL import Image, ImageOps

import capture_pause
import master_audio

SIZE = (96, 54)
FRAME_BYTES = SIZE[0] * SIZE[1] * 3
FPS = 60
SOURCE_CLOCK = re.compile(rb"Duration: N/A,\s+start:\s+([\d.]+)")
INPUT_SIZE = re.compile(rb"^\s*Stream #0:0[^\r\n]*?Video: (?:wrapped_avframe|bmp|rawvideo)\b[^\r\n]*?\b(\d+)x(\d+)\b", re.M)
PLAIN_THUMBNAIL = "scale=96:54:flags=area,format=rgb24"
BACKUP_FPS = 30
VERSION = 2
SHORT_LOSS_MS = 2000
RECOVERY_MS = 350
MEDIA_ERRORS = (ValueError, OSError, subprocess.SubprocessError)


class IncompleteVideo(ValueError):
    """The final cluster of a live file may not have been flushed yet."""


@dataclass
class VerifiedSource:
    path: Path
    first: int
    frames: int
    fps: int
    source: str
    primary_error: str = ""
    review_ranges: tuple = ()


def read_json(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def digest(path):
    result = hashlib.sha256()
    with path.open("rb") as stream:
        for block in iter(lambda: stream.read(1024 * 1024), b""):
            result.update(block)
    return result.hexdigest()


def current_ms():
    return time.time_ns() / 1_000_000


def screenshot(pid):
    begin = current_ms()
    picture = capture_pause.legacy_game_picture(pid)
    if picture is None:
        raise RuntimeError("验画时看不到前台游戏窗口，请保持游戏冻结并恢复前台。")
    with picture:
        thumb = np.array(ImageOps.pad(picture.convert("RGB"), SIZE, method=Image.Resampling.BOX, color="black"))
    return (begin + current_ms()) / 2, thumb


def difference(left, right):
    delta = np.abs(left.astype(np.int16) - right).mean(axis=2)
    tiles = delta.reshape(delta.shape[0] // 6, 6, SIZE[0] // 6, 6).mean(axis=(1, 3))
    return max(float(delta.mean()) / 4.0, float(np.percentile(tiles, 96)) / 12.0)


def presentation_windows(marks, start, end):
    """Only a reported visual sequence needs motion evidence. Loading alone may be still."""
    windows = []
    began = anchor = None
    for stamp, kind in [*marks, (end, 4)]:
        stamp = max(start, min(stamp, end))
        if kind == 2:
            if began is not None and stamp-anchor >= 650:
                windows.append((anchor, min(end, stamp+180)))
                anchor = stamp
        elif kind in (1, 3, 4, 5):
            if began is not None and stamp-began >= 750:
                windows.append((began, stamp))
            began = anchor = stamp if kind in (1, 3) else None
    return windows


def check_presentation(samples, windows, review=None):
    for left, right in windows:
        group = [pic for ms, pic in samples if left <= ms <= right]
        if len(group) < 2 or not any(difference(group[0], pic) > 0.65 for pic in group[1:]):
            if review is not None:
                review.append((left, right))
                continue
            raise ValueError("游戏正在切换画面，但这段只验到静止或变化不足的画面，已保留素材。")


def matches_between_frames(picture, left, right):
    """Test small camera movements estimated solely from the recorded endpoints."""
    # The same bundled OpenCV is used by act.py. Standalone export also calls this checker.
    deps = str(Path(__file__).resolve().with_name("python-deps"))
    if deps not in sys.path:
        sys.path.insert(0, deps)
    try:
        import cv2
    except ImportError:
        return False

    return (_matches_affine_motion(cv2, picture, left, right)
            or _matches_local_motion(cv2, picture, left, right))


def _matches_affine_motion(cv2, picture, left, right):
    identity = np.eye(3, dtype=np.float32)
    try:
        correlation, affine = cv2.findTransformECC(
            cv2.cvtColor(left, cv2.COLOR_RGB2GRAY), cv2.cvtColor(right, cv2.COLOR_RGB2GRAY),
            identity[:2].copy(), cv2.MOTION_AFFINE,
            (cv2.TERM_CRITERIA_COUNT | cv2.TERM_CRITERIA_EPS, 35, 1e-5), None, 3)
    except cv2.error:
        return False
    corners = np.float32([[0, 0, 1], [95, 0, 1], [0, 53, 1], [95, 53, 1]])
    displacement = np.linalg.norm(corners @ (affine - identity[:2]).T, axis=1).max()
    if not (correlation >= .94 and .6 <= displacement <= 6):
        return False
    transform = np.vstack((affine, identity[2]))
    inverse = np.linalg.inv(transform)
    for fraction in (.25, .375, .5, .625, .75):
        mid = identity + fraction * (transform - identity)
        a = cv2.warpAffine(left, mid[:2], SIZE, borderMode=cv2.BORDER_REPLICATE)
        b = cv2.warpAffine(right, (mid @ inverse)[:2], SIZE, borderMode=cv2.BORDER_REPLICATE)
        if difference(a, b) <= 1 and difference(picture, a) <= 1 and difference(picture, b) <= 1:
            # A small new object or overlay must not disappear inside an average over the whole image.
            residual = np.minimum(np.abs(picture.astype(np.int16)-a), np.abs(picture.astype(np.int16)-b))
            if residual.reshape(9, 6, 16, 6, 3).mean(axis=(1, 3, 4)).max() <= 20:
                return True
    return False


def _matches_local_motion(cv2, picture, left, right):
    """Allow nearby and distant surfaces to move at different speeds."""
    a = cv2.cvtColor(left, cv2.COLOR_RGB2GRAY)
    b = cv2.cvtColor(right, cv2.COLOR_RGB2GRAY)
    estimator = cv2.DISOpticalFlow_create(cv2.DISOPTICAL_FLOW_PRESET_MEDIUM)
    try:
        forward = estimator.calc(a, b, None)
        backward = estimator.calc(b, a, None)
    except cv2.error:
        return False
    for field in (forward, backward):
        typical, large = np.percentile(np.linalg.norm(field, axis=2), (50, 99))
        if not (typical >= .25 and large <= 10):
            return False

    grid = np.indices(a.shape, dtype=np.float32)[::-1].transpose(1, 2, 0).copy()

    def sample(data, at):
        return cv2.remap(data, at, None, cv2.INTER_LINEAR, borderMode=cv2.BORDER_REPLICATE)

    def source_points(field, fraction):
        at = grid - fraction * field
        for _ in range(2):
            at = grid - fraction * sample(field, at)
        return at

    bounds = np.array(SIZE) - 1
    for t in (.5, .375, .625, .25, .75):
        u, v = source_points(forward, t), source_points(backward, 1-t)
        x, y = sample(left, u), sample(right, v)
        # Both endpoints must explain the entire desktop snapshot, including new prompts.
        if max(difference(picture, x), difference(picture, y)) > 1:
            continue
        err_x = np.abs(picture.astype(np.int16) - x).mean(axis=2)
        err_y = np.abs(picture.astype(np.int16) - y).mean(axis=2)
        if cv2.blur(np.minimum(err_x, err_y), (4, 4)).max() > 24:
            continue
        # A board may hide part of the background. Test agreement between endpoints
        # only where both really saw the same surface, with support across the image.
        covered = (np.all((u >= 0) & (v >= 0) & (u <= bounds) & (v <= bounds), axis=2)
                   & (np.linalg.norm(u + sample(forward, u) - v, axis=2) <= 1)
                   & (np.linalg.norm(v + sample(backward, v) - u, axis=2) <= 1))
        if covered.mean() < .85 or covered.reshape(2, a.shape[0]//2, 2, a.shape[1]//2).mean(axis=(1, 3)).min() < .65:
            continue
        err = np.abs(x.astype(np.int16) - y).mean(axis=2)
        if err[covered].mean() <= 4 and difference(x, np.where(covered[:, :, None], y, x)) <= 1:
            return True
    return False


def verify_frames(frames, epoch, first_ms, last_ms, references, fps=FPS, *, windows=(), review=None):
    """Check coverage throughout gameplay, including static reading and motion that returns to its start."""
    if not len(frames) or last_ms <= first_ms:
        raise IncompleteVideo("没有覆盖本步的录像。")
    lo = round((first_ms - epoch) * fps / 1000)
    hi = round((last_ms - epoch) * fps / 1000)
    if lo < 0 or lo >= len(frames) or hi > len(frames):
        raise IncompleteVideo("录像没有拍全本步的首尾。")
    refs = [(t, pic) for t, pic in references if first_ms - 120 <= t <= last_ms + 120]
    gaps = [(a[0], b[0]) for a, b in zip(refs, refs[1:]) if b[0]-a[0] > 350]
    if not refs:
        gaps.append((first_ms, last_ms))
    else:
        if refs[0][0] > first_ms + 150:
            gaps.append((first_ms, refs[0][0]))
        if refs[-1][0] < last_ms - 150:
            gaps.append((refs[-1][0], last_ms))
    if gaps:
        if review is None:
            raise ValueError("操作中有一段没有可对照的实机画面。")
        review.extend(gaps)
    tolerance = max(1, round(fps * 0.085))
    direct = []
    missing = []
    for t, picture in refs:
        center = min(hi, max(lo, round((t - epoch) * fps / 1000)))
        # Desktop presentation, sampling and video timestamps can differ by a few frames.
        first = max(0, center - tolerance)
        candidates = frames[first:center + tolerance + 1]
        match = next((first+i for i, frame in enumerate(candidates) if difference(picture, frame) <= 1), None)
        direct.append(match)
        if match is not None:
            continue
        # A live sample may be between two moving 30 Hz frames. Allow a small local
        # displacement only when adjacent recorded pictures actually show motion.
        if fps == BACKUP_FPS and any(
            difference(left, right) > 1 and min(difference(picture, left), difference(picture, right)) <= 1.35
            for left, right in zip(candidates, candidates[1:])
        ):
            continue
        missing.append((len(direct)-1, center))
    for index, center in missing:
        t, picture = refs[index]
        if fps == FPS and not windows and 0 < index < len(refs)-1:
            before, after = direct[index-1], direct[index+1]
            if (before is not None and after is not None
                    and first_ms <= refs[index-1][0] < t < refs[index+1][0] <= last_ms
                    and max(t-refs[index-1][0], refs[index+1][0]-t) <= 180):
                # Only between adjacent real frames, in order, with motion on both sides.
                def between(i):
                    left, right = frames[i], frames[i+1]
                    return (difference(left, right) > 1
                            and any(difference(left, f) > .65 for f in frames[max(lo, i-3):i])
                            and any(difference(right, f) > .65 for f in frames[i+2:min(hi, i+5)])
                            and matches_between_frames(picture, left, right))
                if any(between(i) for i in range(max(lo+1, before+1, center-3), min(hi-2, after-1, center+3))):
                    continue
        if review is None:
            raise ValueError(f"录像与实机在本步 {(t - first_ms)/1000:.2f} 秒处对不上。")
        review.append((refs[index-1][0] if index else first_ms,
                       refs[index+1][0] if index+1 < len(refs) else last_ms))
    if windows:
        # Require the chosen recording itself to show the change inside the action.
        check_presentation([(epoch+i*1000/fps, frames[i]) for i in range(lo, hi)], windows, review)
    return lo, max(1, hi - lo)


def reference_filter(log, encoded_size):
    """Recreate the client-area thumbnail used by screenshot() from the padded recording."""
    if log is None or not log.is_file():
        return PLAIN_THUMBNAIL
    with log.open("rb") as stream:
        header = stream.read(32768)
    match = INPUT_SIZE.search(header.split(b"Stream mapping:", 1)[0])
    if not match:
        match = re.search(rb"showinfo@ow_first[^\n]*?\bn:\s*0\b[^\n]*?\bs:(\d+)x(\d+)\b", header)
    if not match:
        return PLAIN_THUMBNAIL
    iw, ih = map(int, match.groups())
    width, height = encoded_size
    if iw * height == ih * width or min(iw, ih) <= 0:
        return PLAIN_THUMBNAIL
    # FFmpeg fits the client into the recording, then rounds its size down to even.
    # Its integer rescale before that rounds half up. NV12 aligns the pad origin to even pixels.
    cw = min(width, (2 * height * iw + ih) // (2 * ih)) // 2 * 2
    ch = min(height, (2 * width * ih + iw) // (2 * iw)) // 2 * 2
    align = 2 if encoded_size == (1280, 720) else 1
    pixel_format = re.search(rb"^\s*Stream #0:0: Video: h264\b[^\r\n]*?\b(nv12|yuv420p|yuv444p)\b",
                             header, re.M)
    if pixel_format:
        align = 1 if pixel_format[1] == b"yuv444p" else 2
    x, y = (width-cw)//2//align*align, (height-ch)//2//align*align
    # PIL fits the original client directly into 96x54 and uses round-to-even for centering.
    tw = min(SIZE[0], round(SIZE[1]*iw/ih))
    th = min(SIZE[1], round(SIZE[0]*ih/iw))
    if min(cw, ch, tw, th) <= 0:
        raise ValueError("录像日志中的窗口宽高无法还原实机验画范围。")
    return (f"crop={cw}:{ch}:{x}:{y}:exact=1,scale={tw}:{th}:flags=area,format=rgb24,"
            f"pad={SIZE[0]}:{SIZE[1]}:{round((SIZE[0]-tw)/2)}:{round((SIZE[1]-th)/2)}")


def backup_capture_log(path, epoch):
    # A failed backend can leave its log beside the successful one. Bind it by start time.
    for log in (path.with_suffix(".stderr"), path.with_suffix(".graphics.stderr"), path.with_suffix(".gdi.stderr")):
        if log.is_file():
            try:
                if abs(media_clock(log) - epoch) < 0.01:
                    return log
            except ValueError:
                continue
    return None


def decode(ffmpeg, path, *, offset=None, duration=None, thumbnail=PLAIN_THUMBNAIL):
    command = [ffmpeg, "-nostdin", "-v", "error", "-xerror", "-filter_threads", "1", "-threads", "2"]
    if offset is not None:
        command.extend(["-ss", f"{offset:.8f}"])
    command.extend(["-i", str(path)])
    if duration is not None:
        command.extend(["-t", f"{duration:.8f}"])
    command.extend(["-map", "0:v:0", "-an", "-vf", thumbnail,
                    "-fps_mode", "passthrough", "-threads", "1", "-f", "rawvideo", "-"])
    raw = subprocess.run(command, check=True, capture_output=True, timeout=40).stdout
    return np.frombuffer(raw, dtype=np.uint8).reshape(-1, SIZE[1], SIZE[0], 3)


def media_clock(stderr):
    with stderr.open("rb") as stream:
        header = stream.read(32768)
        capture_clock = re.search(rb"showinfo@ow_first[^\n]*?\bn:\s*0\s+pts:\s*(\d{16,})\b", header)
        if capture_clock:
            return int(capture_clock[1]) / 1000.
        match = SOURCE_CLOCK.search(header)
    if not match or float(match[1]) < 1_000_000_000:
        raise ValueError("找不到原片的开录时间。")
    return float(match[1]) * 1000


def step_folder(stem):
    return stem.with_name(stem.name + "-picture")


def video_stem(stem, segment):
    if segment == "":
        return stem
    if not isinstance(segment, str) or not re.fullmatch("[0-9a-f]{32}", segment):
        raise ValueError("录像分段编号无效。")
    return step_folder(stem) / "parts" / segment


def frame_offset(first, fps):
    # Millisecond container timestamps round some 60 Hz frames down. Seek just before the intended frame.
    return max(0, first - 0.125) / fps


def merged_ranges(ranges, start, end):
    merged = []
    for left, right in sorted(ranges):
        left, right = max(start, math.floor(left)), min(end, math.ceil(right))
        if right <= left:
            continue
        if merged and left <= merged[-1][1]:
            merged[-1] = (merged[-1][0], max(right, merged[-1][1]))
        else:
            merged.append((left, right))
    return tuple(merged)


def review_tail(start, end, ranges, prior):
    """Count active suspect time across stops; a stable stretch ends the incident."""
    suspect, healthy = prior
    cursor = start
    for left, right in ranges:
        if healthy + left-cursor >= RECOVERY_MS:
            suspect = 0
        suspect += right-left
        if suspect > SHORT_LOSS_MS:
            raise ValueError("疑似丢画已累计超过 2 秒，中间没有恢复稳定画面。")
        healthy = 0
        cursor = right
    healthy += end-cursor
    return (suspect, healthy) if suspect and healthy < RECOVERY_MS else (0, 0)


def choose_source(ffmpeg, stem, start, end, refs, backup, backup_epoch, *, live=False, single=False,
                  marks=(), prior=None, approved=None):
    windows = presentation_windows(marks, start, end)
    screen_review = [] if prior is not None else None
    try:
        check_presentation(refs, windows, screen_review)
    except ValueError as exc:
        raise RuntimeError("前台实机画面不足以核实这段过场。"+str(exc)) from exc

    def inspect(pixels, epoch, fps, path, anchor, name):
        issues = None if screen_review is None else list(screen_review)
        first, count = verify_frames(pixels, epoch, start, end, refs, fps, windows=windows, review=issues)
        ranges = merged_ranges(issues or (), start, end)
        if ranges:
            review_tail(start, end, ranges, prior)
            if approved is not None and any(not any(a <= l and r <= b for a, b in approved) for l, r in ranges):
                raise ValueError("复验发现录制回执之外的画面异常。")
        return VerifiedSource(path, anchor+first, count, fps, name, review_ranges=ranges)

    main = stem.with_name(stem.name + "-native.mkv")
    primary_pick = None
    try:
        main_log = stem.with_name(stem.name + "-native.stderr")
        epoch = media_clock(main_log)
        thumbnail = reference_filter(main_log, (1920, 1080))
        anchor = max(0, int((start - epoch) * FPS / 1000) - FPS // 4)
        window_epoch = epoch + anchor * 1000 / FPS
        for attempt in range(3 if live else 1):
            try:
                pixels = decode(ffmpeg, main, offset=frame_offset(anchor, FPS),
                                duration=(end-window_epoch)/1000 + .22, thumbnail=thumbnail)
                primary_pick = inspect(pixels, window_epoch, FPS, main, anchor, "continuous")
                if not primary_pick.review_ranges or single or backup is None:
                    return primary_pick
                primary_error = "主录像有短暂画面差异。"
                break
            except (IncompleteVideo, subprocess.CalledProcessError):
                if not live or attempt == 2:
                    raise
                time.sleep(0.3 * (attempt + 1))
    except MEDIA_ERRORS as primary:
        if not live:
            diagnostics = getattr(primary, "stderr", b"") or b""
            resource_error = any(term in diagnostics.lower() for term in (
                b"cannot allocate memory", b"malloc of size", b"out of memory", b"resource temporarily unavailable"))
            if (resource_error or isinstance(primary, (subprocess.TimeoutExpired, PermissionError))
                    or getattr(primary, "winerror", None) in (8, 14, 1455)
                    or isinstance(primary, FileNotFoundError) and main.exists()):
                raise RuntimeError("主路验画遇到系统资源或读取问题，尚不能判定丢画，请稍后重新导出。") from primary
        if single:
            raise RuntimeError(f"本步主录像未验过。{primary}") from primary
        primary_error = str(primary)
    try:
        if backup is None or backup_epoch is None:
            raise ValueError("本步没有可用的备用录像。")
        thumbnail = reference_filter(backup_capture_log(backup, backup_epoch), (1280, 720))
        standby = inspect(decode(ffmpeg, backup, thumbnail=thumbnail), backup_epoch, BACKUP_FPS, backup, 0, "backup")
        standby.primary_error = primary_error
        if primary_pick is not None and sum(r-l for l,r in primary_pick.review_ranges) <= sum(r-l for l,r in standby.review_ranges):
            return primary_pick
        return standby
    except MEDIA_ERRORS as secondary:
        if primary_pick is not None:
            return primary_pick
        raise RuntimeError(f"本步两路录像均未验过，禁止续走或出片。主路 {primary_error}。备用 {secondary}") from secondary


def verified_clip(stem, clip, version, ffmpeg):
    folder = step_folder(stem)
    if (folder / "pending").exists():
        raise ValueError(f"{stem.name} 还有未验过的操作，不能出片。")
    key = clip.picture_id or ""
    if not re.fullmatch("[0-9a-f]{32}", key):
        raise ValueError("这一步没有验画记录，不能出片。")
    receipt = read_json(folder / (key + ".json"))
    path = folder / (key + ".mkv")
    if (receipt["version"] != version or receipt["resume_ms"] != clip.resume_ms
            or receipt["freeze_ms"] != clip.freeze_ms or receipt["pid"] != clip.pid):
        raise ValueError("验画记录与这一步的原片不符，不能出片。")
    if version == 1:
        if digest(path) != receipt["sha256"]:
            raise ValueError("旧录像与验画记录不符，不能出片。")
        selected = VerifiedSource(path, receipt["first"], receipt["frames"], FPS, receipt.get("source", "step"))
    else:
        proof = folder / (key + ".references.npz")
        if digest(proof) != receipt["references_sha256"]:
            raise ValueError("实机验画依据已改变，不能出片。")
        with np.load(proof, allow_pickle=False) as images:
            refs = list(zip(images["ms"], images["rgb"]))
        # The recorder is closed now. Recheck even provisional fallbacks before choosing the delivery source.
        primary_stem = video_stem(stem, receipt.get("segment", ""))
        approved = receipt.get("review_ranges_ms", ())
        selected = choose_source(ffmpeg, primary_stem, clip.resume_ms, clip.freeze_ms, refs,
                                 path if receipt["backup_sha256"] else None, receipt["backup_epoch"],
                                 single=receipt.get("single", False), marks=receipt.get("transition_marks", ()),
                                 prior=(0, 0) if approved else None, approved=approved)
        if selected.source == "backup" and digest(path) != receipt["backup_sha256"]:
            raise ValueError("备用录像与录制时不符，不能出片。")
    clip.first = clip.resume_frame = selected.first
    clip.frames = selected.frames
    clip.source_fps = selected.fps
    clip.picture_source = selected.source
    clip.review_ranges = selected.review_ranges
    clip.freeze_frame = clip.first + clip.frames
    return selected.path


def commit_verified_step(folder, key, pid, start, end, selected, samples, segment, single, marks,
                         *, adaptive, backup=None, backup_epoch=None, continuity=None):
    pending = folder / "pending"
    if pending.read_text(encoding="ascii") != key:
        raise ValueError("待验编号已改变，不能提交本步回执。")
    receipt = dict(version=VERSION, pid=pid, resume_ms=start, freeze_ms=end,
                   source=selected.source, primary_error=selected.primary_error,
                   samples=samples, references_sha256=digest(folder / (key + ".references.npz")),
                   backup_epoch=backup_epoch, backup_sha256=digest(backup) if backup is not None else None,
                   segment=segment, single=single, transition_marks=marks)
    if selected.review_ranges:
        receipt["review_ranges_ms"] = selected.review_ranges
    temp = folder / (key + ".tmp")
    temp.write_text(json.dumps(receipt), encoding="utf-8")
    temp.replace(folder / (key + ".json"))
    if adaptive:
        temp = folder / "control" / (key + ".last.tmp")
        temp.write_text(key, encoding="ascii")
        temp.replace(folder / "control" / "last-step")
    if continuity is not None:
        path, end_dsp, tail = continuity
        if tail[0]:
            path.parent.mkdir(exist_ok=True)
            stage = path.with_suffix(".tmp")
            stage.write_text(json.dumps({"end_dsp": end_dsp, "tail": tail}), encoding="utf-8")
            stage.replace(path)
        else:
            path.unlink(missing_ok=True)
    pending.unlink()


class StepCapture:
    def __init__(self, stem, pid, ffmpeg):
        if not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9-]{0,63}", stem.name):
            raise ValueError("无效的 take 名称。")
        meta = read_json(stem.with_name(stem.name + "-native.json"))
        if (meta.get("picture_guard") != VERSION or meta["game_pid"] != pid
                or stem.with_name(stem.name + "-native.stop").exists()):
            raise ValueError("当前游戏没有对应的双路录制，请冻结并用新 take 开录。")
        self.stem, self.pid, self.ffmpeg = stem, pid, ffmpeg
        self.epoch = None
        self.audio = meta.get("audio_path")
        self.native_source = meta.get("native_source", "graphics")
        self.adaptive = meta.get("video_policy") == "restart_after_pause"
        self.segment = ""
        self.protect = True
        self.backup_recorded = False
        self.review_ranges = ()
        self.folder = step_folder(stem)
        self.folder.mkdir(exist_ok=True)
        self.pending = self.folder / "pending"
        self.key = uuid.uuid4().hex
        self.path = self.folder / (self.key + ".mkv")
        self.log = self.path.with_suffix(".stderr")
        self.proc = self.sampler = None
        self.stop = threading.Event()
        self.ready = threading.Event()
        self.references = []
        self.error = None
        self.armed = False

    def sample(self):
        try:
            while not self.stop.is_set():
                try:
                    self.references.append(screenshot(self.pid))
                    self.ready.set()
                except (OSError, RuntimeError):
                    if not self.ready.is_set():
                        raise
                    # A missing sample after start leaves a timed gap for review.
                self.stop.wait(0.055)
        except Exception as exc:
            self.error = str(exc)
            self.ready.set()

    def start(self):
        if self.pending.exists():
            raise RuntimeError("上一步画面尚未验过，已阻止继续操作。请保留现场和素材。")
        audio = master_audio.request("status", self.pid)
        if not audio["recording"] or audio["path"] != self.audio:
            raise RuntimeError("这次录制的原声已停止或已换段，游戏保持冻结。")
        hwnd = capture_pause.find_main_hwnd(self.pid)
        if not hwnd:
            raise RuntimeError("找不到游戏窗口。")
        if not capture_pause.request("status", self.pid)["capture_paused"]:
            raise RuntimeError("开录验画需要先冻结游戏。")
        if self.adaptive:
            self.prepare_main()
        if self.protect:
            self.start_backup(hwnd)
        self.sampler = threading.Thread(target=self.sample, daemon=True)
        self.sampler.start()
        if not self.ready.wait(2) or self.error:
            raise RuntimeError(self.error or "实机验画未就绪，游戏保持冻结。")
        if self.stem.with_name(self.stem.name + "-native.stop").exists():
            raise RuntimeError("本段已要求收录，游戏保持冻结。")
        with self.pending.open("x", encoding="ascii") as marker:
            marker.write(self.key)

    def request_video(self, replace_segment=None):
        control = self.folder / "control"
        request_id = uuid.uuid4().hex
        request = {"id": request_id, "replace_segment": replace_segment}
        latest = control / "last-step"
        if latest.exists():
            key = latest.read_text(encoding="ascii")
            if not re.fullmatch("[0-9a-f]{32}", key):
                raise ValueError("上一步的录像回执无效。")
            last = read_json(self.folder / (key + ".json"))
            request.update(last_segment=last["segment"], last_freeze_ms=last["freeze_ms"], last_source=last["source"])
        tmp = control / (request_id + ".tmp")
        tmp.write_text(json.dumps(request), encoding="utf-8")
        tmp.replace(control / "request.json")
        reply = control / (request_id + ".json")
        deadline = time.monotonic() + 45
        while not reply.exists():
            if time.monotonic() >= deadline or (control / "closed").exists() or self.stem.with_name(self.stem.name + "-native.stop").exists():
                raise RuntimeError("主录屏未就绪，游戏保持冻结。")
            time.sleep(.05)
        data = read_json(reply)
        reply.unlink()
        if data.get("id") != request_id or not data.get("ok"):
            raise RuntimeError("主录屏未就绪，游戏保持冻结。" + str(data.get("error", "")))
        return data

    def prepare_main(self):
        replace = None
        for _ in range(2):
            data = self.request_video(replace)
            self.segment = data["segment"]
            active = video_stem(self.stem, self.segment)
            self.native_source = data["backend"]
            self.protect = data["protect"]
            if not self.protect:
                return
            first = active.with_name(active.name + "-first.rgb").read_bytes()
            _, current = screenshot(self.pid)
            if len(first) == FRAME_BYTES and difference(current, np.frombuffer(first, np.uint8).reshape(current.shape)) <= 1:
                return
            replace = self.segment
        raise RuntimeError("重开的主录屏首帧与现场不符，游戏保持冻结。")

    def start_backup(self, hwnd):
        preferred = self.folder / "source"
        methods = ["gdi", "graphics"]
        first_method = preferred.read_text() if preferred.exists() else (
            "graphics" if self.native_source == "gdi" else "gdi")
        if first_method == "graphics":
            methods.reverse()
        failures = []
        for method in methods:
            _, expected = screenshot(self.pid)
            self.path = self.folder / (self.key + "." + method + ".mkv")
            self.log = self.path.with_suffix(".stderr")
            try:
                self.open_window(method, hwnd, expected)
                break
            except (RuntimeError, ValueError, OSError) as exc:
                self.close_encoder()
                failures.append(str(exc))
        else:
            raise RuntimeError("独立录屏未就绪，游戏保持冻结。" + " ".join(failures))
        preferred.write_text(method)

    def open_window(self, method, hwnd, expected):
        from capture_device import adapter, backup_codec
        source = (["-f", "gdigrab", "-draw_mouse", "0", "-framerate", str(BACKUP_FPS), "-i", f"hwnd={hwnd}"]
                  if method == "gdi" else ["-f", "lavfi", "-i",
                  f"gfxcapture=hwnd={hwnd}:capture_cursor=0:max_framerate={BACKUP_FPS},hwdownload,format=bgra"])
        fmt = ("scale=1280:720:force_original_aspect_ratio=decrease:force_divisible_by=2:"
               "out_color_matrix=bt709:out_range=tv,pad=1280:720:(ow-iw)/2:(oh-ih)/2,setsar=1,format=nv12")
        thumb = "scale=96:54:flags=area:force_original_aspect_ratio=decrease,pad=96:54:(ow-iw)/2:(oh-ih)/2,format=rgb24"
        full_map = ["-map", "0:v:0", "-vf", fmt]
        first_map = ["-map", "0:v:0", "-vf", thumb]
        spec = adapter(self.ffmpeg) if method=="graphics" else None
        if spec:
            # lavfi's private graph cannot receive the selected D3D device.
            # Stamp only the first texture. Keep native capture timestamps for video.
            graph = (source[-1]+",split[full][first];[full]setpts=PTS-STARTPTS,"+fmt+"[v];"
                     "[first]trim=end_frame=1,settb=1/1000000,setpts=time(0)/TB,"
                     "showinfo@ow_first=checksum=0,"+thumb+",setpts=PTS-STARTPTS[t]")
            source = ["-init_hw_device",spec,"-filter_hw_device","gpu",
                      "-filter_complex_threads","2","-filter_complex",graph]
            full_map,first_map = ["-map","[v]"],["-map","[t]"]
        else:
            source = ["-use_wallclock_as_timestamps","1",*source]
        command = [self.ffmpeg, "-hide_banner", "-nostats", "-n", "-threads", "1", *source,
                   "-filter_threads", "2", *full_map, "-an", *backup_codec(self.ffmpeg),
                   "-bf", "0", "-g", str(BACKUP_FPS), "-r", str(BACKUP_FPS),
                   "-fps_mode", "cfr", "-colorspace", "bt709", "-color_primaries", "bt709", "-color_trc", "bt709",
                   str(self.path), *first_map,
                   "-frames:v", "1", "-threads", "1", "-flush_packets", "1", "-f", "rawvideo", "pipe:1"]
        with self.log.open("xb") as stderr:
            self.proc = subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=stderr,
                                         creationflags=subprocess.CREATE_NO_WINDOW)
        first = []
        stream = self.proc.stdout
        reader = threading.Thread(target=lambda: first.append(stream.read(FRAME_BYTES)), daemon=True)
        reader.start()
        reader.join(6)
        if not first or len(first[0]) != FRAME_BYTES:
            raise RuntimeError("新录屏没有交回首帧，游戏保持冻结。")
        actual = np.frombuffer(first[0], np.uint8).reshape(SIZE[1], SIZE[0], 3)
        deadline = time.monotonic() + 1.5
        while True:
            size = re.search(rb"Video: h264\b[^\r\n]*?\b1280x720\b[^\r\n]*?\b30 fps\b", self.log.read_bytes())
            if size or self.proc.poll() is not None or time.monotonic() >= deadline:
                break
            time.sleep(0.025)
        if not size or self.proc.poll() is not None:
            raise RuntimeError("显卡备用录像没有按 720p、30 帧启动。")
        if difference(expected, actual) > 1:
            raise RuntimeError("新录屏首帧与前台游戏不符，游戏保持冻结。")
        self.epoch = media_clock(self.log)

    def close_encoder(self):
        if self.proc is not None:
            proc, self.proc = self.proc, None
            try:
                if proc.poll() is None:
                    proc.stdin.write(b"q\n")
                    proc.stdin.flush()
                proc.wait(timeout=5)
            except (OSError, subprocess.TimeoutExpired):
                proc.kill()
                proc.wait()
            finally:
                for pipe in (proc.stdin, proc.stdout):
                    try:
                        pipe.close()
                    except OSError:
                        pass
            return proc.returncode
        return None

    def close(self):
        self.stop.set()
        if self.sampler is not None:
            self.sampler.join(timeout=2)
        self.close_encoder()
        if not self.armed and self.pending.exists() and self.pending.read_text() == self.key:
            self.pending.unlink()

    def finish(self, resume, freeze):
        # Allow a few display refreshes after the freeze acknowledgement to reach the encoder.
        time.sleep(0.18)
        self.stop.set()
        self.sampler.join(timeout=2)
        if self.sampler.is_alive() or self.error:
            raise RuntimeError(self.error or "实机验画未结束，已保持冻结。")
        rc = self.close_encoder()
        start, end = resume["ms"], freeze["ms"]
        proof = self.folder / (self.key + ".references.npz")
        np.savez_compressed(proof, ms=np.array([t for t, _ in self.references]),
                            rgb=np.stack([pic for _, pic in self.references]))
        backup = self.path if rc == 0 and self.path.is_file() else None
        self.backup_recorded = backup is not None
        marks = freeze.get("transition", {}).get("marks", ())
        primary_stem = video_stem(self.stem, self.segment)
        # act.py holds the action lock. A new take can resume the very same frozen DSP instant.
        continuity_path = self.stem.parent / "checkpoints" / f"picture-review-{self.pid}.json"
        prior = None
        if "dsp_time" in resume and "dsp_time" in freeze:
            prior = (0, 0)
            if continuity_path.exists():
                state = read_json(continuity_path)
                if abs(resume["dsp_time"] - state["end_dsp"]) <= 1/48000:
                    prior = tuple(state["tail"])
        try:
            selected = choose_source(self.ffmpeg, primary_stem, start, end, self.references,
                                     backup, self.epoch, live=True, single=not self.protect, marks=marks, prior=prior)
        except RuntimeError:
            if self.protect:
                raise
            # The game is frozen. Close the same file and check its flushed tail before declaring a loss.
            try:
                self.request_video(replace_segment=self.segment)
            except (OSError, RuntimeError):
                # The old file can be complete even if starting its successor failed.
                # A separate successful handshake is required before the next action.
                pass
            selected = choose_source(self.ffmpeg, primary_stem, start, end, self.references, None, None,
                                     single=True, marks=marks, prior=prior)
        canonical = self.folder / (self.key + ".mkv")
        if backup is not None and backup != canonical:
            backup.replace(canonical)
        self.path = canonical
        if selected.source == "backup":
            selected.path = canonical
        self.verified_source = selected
        self.review_ranges = selected.review_ranges
        continuity = None
        if prior is not None:
            continuity = (continuity_path, freeze["dsp_time"], review_tail(start, end, selected.review_ranges, prior))
        commit_verified_step(self.folder, self.key, self.pid, start, end, selected, len(self.references),
                             self.segment, not self.protect, marks, adaptive=self.adaptive,
                             backup=canonical if backup is not None else None, backup_epoch=self.epoch,
                             continuity=continuity)
        return selected.source

    def save_glance(self, output, when, start, end):
        source = self.verified_source
        if not start <= when < end or any(left <= when <= right for left, right in source.review_ranges):
            raise ValueError("侧窗帧没有通过实机核对。")
        offset = min(source.frames-1, round((when-start)*source.fps/1000))
        seek = frame_offset(source.first + offset, source.fps)
        shot = subprocess.run([self.ffmpeg, "-nostdin", "-v", "error", "-xerror", "-threads", "2",
                               "-ss", f"{seek:.8f}", "-i", str(source.path), "-map", "0:v:0", "-an",
                               "-frames:v", "1", "-vf", "scale=1280:-2", "-threads", "1", "-c:v", "mjpeg",
                               "-q:v", "3", "-f", "image2pipe", "-"], capture_output=True, check=True, timeout=12)
        if not shot.stdout.startswith(b"\xff\xd8") or not shot.stdout.endswith(b"\xff\xd9"):
            raise ValueError("没有读到这一步的侧窗帧。")
        output.parent.mkdir(parents=True, exist_ok=True)
        with tempfile.TemporaryDirectory(dir=output.parent) as temp:
            staged = Path(temp) / "glance.jpg"
            staged.write_bytes(shot.stdout)
            staged.replace(output)


def verify_finished(ffmpeg, output, clips, *, intro_caption=False):
    """Compare the decoded delivery with the verified step pictures after the edit."""
    command = [ffmpeg, "-nostdin", "-v", "error", "-xerror", "-filter_threads", "1", "-threads", "2", "-i", str(output),
               "-map", "0:v:0", "-an", "-vf", "scale=96:54:flags=area,format=rgb24",
               "-fps_mode", "passthrough", "-threads", "1", "-f", "rawvideo", "-"]
    with subprocess.Popen(command, stdout=subprocess.PIPE) as proc:
        try:
            for idx, (path, clip) in enumerate(clips):
                raw = proc.stdout.read(clip.output_frames * FRAME_BYTES)
                if len(raw) != clip.output_frames * FRAME_BYTES:
                    raise ValueError("导出的视频中途少了画面。")
                if not clip.picture_id:
                    continue
                result = np.frombuffer(raw, np.uint8).reshape(-1, SIZE[1], SIZE[0], 3)
                expected = decode(ffmpeg, path, offset=frame_offset(clip.first, clip.source_fps),
                                  duration=(clip.frames + 1) / clip.source_fps)[:clip.frames]
                if len(expected) != clip.frames:
                    raise ValueError("验过的原片长度与导出清单不符。")
                for i in sorted({*range(0, len(result), 6), len(result) - 1}):
                    at = min(len(expected) - 1, round(i * clip.frames / clip.output_frames))
                    candidates = expected[max(0, at-2):at+3]
                    frame = result[i]
                    if idx == 0 and intro_caption and i < 3.9 * FPS:
                        frame = frame[:36]
                        candidates = candidates[:, :36]
                    if not any(difference(frame, ref) <= 1 for ref in candidates):
                        raise ValueError(f"导出第 {idx+1} 步的画面与验过的实录不符。")
            if proc.stdout.read(1) or proc.wait() != 0:
                raise ValueError("导出的视频多出画面或无法完整解码。")
        finally:
            proc.kill()


def publish(source, output):
    # Install the complete, checked file without overwriting an existing delivery.
    with tempfile.TemporaryDirectory(dir=output.parent, prefix=".verified-") as tmp:
        staged = Path(tmp) / output.name
        shutil.move(str(source), str(staged))
        if os.name == "nt":
            staged.rename(output)
        else:
            os.link(staged, output)

