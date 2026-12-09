"""Complete a manual recording action on older game versions that interrupt falls."""
import json
import math
from pathlib import Path
import subprocess
import sys
import time
import os
import threading

sys.path.insert(0, str(Path(__file__).resolve().parent))
import capture_pause


MOTION_STOPS = ('失去支撑，下坠正在加快', '按当前速度会在本步内撞上表面')


def run_pulse(pid, seconds, stamp, publish, finished, command, *, until_done=False):
    if not math.isfinite(seconds) or seconds <= 0:
        raise ValueError('动作时长无效。')
    # The timer survives the caller or input process exiting.
    try:
        start = capture_pause.request('resume', pid, expected_hold=stamp)
    except (capture_pause.HoldChanged, capture_pause.LockBusy):
        raise  # Nothing was sent.
    except (OSError, RuntimeError):
        capture_pause.freeze_recording(pid)
        raise
    try:
        if start['capture_paused'] or start['audio_paused']:
            raise RuntimeError('游戏未进入录制动作。')
        deadline = time.monotonic() + seconds + 2.
        publish(start)
        complete = finished.wait(max(0., deadline-time.monotonic())) and command() == b'D'
        problem = ''
        # Input completion and recorded game audio are separate clocks. Wait for
        # both, so a slow frame or delayed key-down cannot shorten the action.
        if complete:
            try:
                if until_done:
                    # Navigation and scans end when the requested action reports completion.
                    # Its deadline is a watchdog, not a minimum recording length.
                    state = capture_pause.request('status', pid)
                    complete = not state['capture_paused'] and (state['dsp_time'] > start['dsp_time']
                        or capture_pause.wait_recorded_time(pid, start['dsp_time'], 1/48000, deadline))
                else:
                    complete = capture_pause.wait_recorded_time(pid, start['dsp_time'], seconds, deadline)
                # The old DLL refreshes readings only on a native step. Sample
                # it after the requested interval, with the input already up.
                if complete:
                    if not until_done or capture_pause.recording_protocol() >= 8:
                        capture_pause.request('short_step', pid, step=(0, .04, 2., 0), only_if_running=True)
                else:
                    problem = '现场已暂停，本拍提前结束。'
            except (OSError, RuntimeError) as exc:
                complete = False
                problem = str(exc)
    finally:
        end = capture_pause.freeze_recording(pid)
    end['manual_seconds'] = (end['dsp_time'] - stamp) if until_done else seconds
    end['step_limited'] = not complete
    if not complete:
        end['manual_error'] = problem or '动作未完成，已冻结。'
    else:
        info = end.get('survival') or {}
        if info.get('reason') in MOTION_STOPS:
            info['reason'] = None
        elif not until_done and info.get('reason') in ('生命下降', '附近有幽灵物质，改用短步探路'):
            info['notice'], info['reason'] = info['reason'], None
    publish(end)


class Pulse:
    def __init__(self, pid, seconds, stamp, *, until_done=False):
        self.child = subprocess.Popen([sys.executable, '-B', str(Path(__file__).resolve()),
                                      str(pid), str(seconds), str(stamp), *(["until_done"] if until_done else [])],
                                     stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                                     encoding='utf-8', creationflags=subprocess.CREATE_NO_WINDOW)

    def read(self):
        line = self.child.stdout.readline()
        if not line:
            raise RuntimeError(self.child.stderr.read().strip() or '空中短步未收到录制回执。')
        return json.loads(line)

    def finish(self, cancelled=False):
        try:
            self.child.stdin.write('C' if cancelled else 'D')
            self.child.stdin.flush()
        except BrokenPipeError:
            pass
        return self.read()

    def close(self):
        try:
            self.child.stdin.close()
        except BrokenPipeError:
            pass
        self.child.wait()
        self.child.stdout.close()
        self.child.stderr.close()


if __name__ == '__main__':
    received = threading.Event()
    signal = []
    def read_command():
        try:
            signal.append(os.read(0, 1))
        finally:
            received.set()
    threading.Thread(target=read_command, daemon=True).start()
    try:
        run_pulse(int(sys.argv[1]), float(sys.argv[2]), float(sys.argv[3]),
                  lambda row: print(json.dumps(row, ensure_ascii=True), flush=True), received, lambda: next(iter(signal), b''),
                  until_done=sys.argv[4:] == ['until_done'])
    except Exception as exc:
        print(ascii(str(exc)), file=sys.stderr)
        sys.exit(1)
