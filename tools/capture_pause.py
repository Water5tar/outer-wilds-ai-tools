import argparse
import ctypes
from ctypes import wintypes
from contextlib import contextmanager
import json
import mmap
import msvcrt
from pathlib import Path
import struct
import sys
import time


CHANNEL = r'Local\CodexOuterWildsCapturePause'
COMMAND = {'status':0,'freeze':1,'resume':2,'checkpoint':3,'continue':4,'recording_freeze':5,
           'short_step':6,'plain_step':7,'unlock_held':8,'observe_step':9,'jump_continue':10,'drop_step':11,
           'survival_status':12}
ROOT = Path(__file__).resolve().parent


class LockBusy(RuntimeError):
    pass


class HoldChanged(RuntimeError):
    pass


@contextmanager
def file_lock(path, timeout):
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open('a+b') as lock:
        deadline = time.monotonic() + timeout
        while True:
            lock.seek(0)
            try:
                msvcrt.locking(lock.fileno(), msvcrt.LK_NBLCK, 1)
                break
            except OSError:
                if time.monotonic() >= deadline:
                    raise LockBusy('Another checkpoint command is running.')
                time.sleep(.035)
        try:
            yield
        finally:
            lock.seek(0)
            msvcrt.locking(lock.fileno(), msvcrt.LK_UNLCK, 1)


def current_process():
    with mmap.mmap(-1,64,tagname=CHANNEL) as bridge:
        return struct.unpack_from('<ii',bridge,56)


def transition_picture(image):
    """Recognise the full black/loading screen and the violet memory replay on the old mod."""
    import numpy as np
    pixels = np.asarray(image.resize((160, 90)).convert('RGB'), dtype=np.int16)
    # The loading emblem is in the lower right. A suit HUD or a wake/input prompt
    # elsewhere on the screen is enough to distinguish it from a blank frame.
    if max(pixels[:75].max(), pixels[75:, :135].max()) < 20:
        return True
    sides = np.concatenate((pixels[:, :40], pixels[:, -40:]), axis=1)
    red, green, blue = sides.transpose(2, 0, 1)
    luminous_violet = (blue > 70) & (blue > red + 30) & (blue > green + 35)
    return luminous_violet.mean() > 0.055 and (green < 35).mean() > 0.65


def find_main_hwnd(pid: int) -> int:
    """Find the largest visible top-level window handle owned by pid."""
    if pid <= 0:
        return 0
    user32 = ctypes.windll.user32
    WNDENUMPROC = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)

    user32.EnumWindows.argtypes = [WNDENUMPROC, wintypes.LPARAM]
    user32.EnumWindows.restype = wintypes.BOOL
    user32.IsWindowVisible.argtypes = [wintypes.HWND]
    user32.IsWindowVisible.restype = wintypes.BOOL
    user32.GetWindowThreadProcessId.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.DWORD)]
    user32.GetWindowThreadProcessId.restype = wintypes.DWORD
    user32.GetWindow.argtypes = [wintypes.HWND, wintypes.UINT]
    user32.GetWindow.restype = wintypes.HWND
    user32.GetClientRect.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.RECT)]
    user32.GetClientRect.restype = wintypes.BOOL

    candidates: list[tuple[int, int]] = []

    def enum_cb(hwnd: int, _lparam: int) -> bool:
        if not user32.IsWindowVisible(hwnd):
            return True
        win_pid = wintypes.DWORD(0)
        user32.GetWindowThreadProcessId(hwnd, ctypes.byref(win_pid))
        if win_pid.value != pid:
            return True
        if user32.GetWindow(hwnd, 4):  # GW_OWNER
            return True
        rect = wintypes.RECT()
        if not user32.GetClientRect(hwnd, ctypes.byref(rect)):
            return True
        area = max(0, rect.right - rect.left) * max(0, rect.bottom - rect.top)
        if area > 0:
            candidates.append((area, int(hwnd)))
        return True

    user32.EnumWindows(WNDENUMPROC(enum_cb), 0)
    if not candidates:
        return 0
    candidates.sort(reverse=True)
    return candidates[0][1]


def activate_game_window(pid):
    import psutil
    import pywintypes
    import win32com.client
    import win32gui
    import win32process

    try:
        name = psutil.Process(pid).name()
    except psutil.Error as error:
        raise RuntimeError('The game process could not be verified.') from error
    if name.casefold() != 'outerwilds.exe':
        raise RuntimeError('The capture channel no longer belongs to the game.')
    hwnd = find_main_hwnd(pid)
    if not hwnd:
        raise RuntimeError('The game has no visible main window.')
    if win32gui.IsIconic(hwnd):
        ctypes.windll.user32.ShowWindowAsync(wintypes.HWND(hwnd), 9)  # SW_RESTORE
    if win32gui.GetForegroundWindow() != hwnd:
        try:
            win32com.client.Dispatch('WScript.Shell').AppActivate(pid)
        except pywintypes.com_error as error:
            raise RuntimeError('Windows could not activate the game window.') from error
    deadline = time.monotonic() + 2
    while time.monotonic() < deadline:
        foreground = win32gui.GetForegroundWindow()
        if foreground == hwnd and win32process.GetWindowThreadProcessId(hwnd)[1] == pid and not win32gui.IsIconic(hwnd):
            return
        time.sleep(.025)
    raise RuntimeError('Windows did not bring the game to the foreground. No resume command was sent.')


def prepare_recording_status(expected_pid=None):
    return request('status', expected_pid, prepare_recording=True)


def legacy_game_picture(pid):
    from PIL import ImageGrab
    ui = ctypes.windll.user32
    ui.GetForegroundWindow.restype = wintypes.HWND
    hwnd = wintypes.HWND(ui.GetForegroundWindow())
    owner = wintypes.DWORD()
    ui.GetWindowThreadProcessId(hwnd, ctypes.byref(owner))
    if owner.value != pid or ui.IsIconic(hwnd):
        return None
    ui.SetThreadDpiAwarenessContext.restype = ctypes.c_void_p
    old_dpi = ui.SetThreadDpiAwarenessContext(ctypes.c_void_p(-4))
    try:
        rect, origin = wintypes.RECT(), wintypes.POINT()
        if not ui.GetClientRect(hwnd, ctypes.byref(rect)) or not ui.ClientToScreen(hwnd, ctypes.byref(origin)):
            return None
        if rect.right <= 0 or rect.bottom <= 0:
            return None
        return ImageGrab.grab((origin.x, origin.y, origin.x + rect.right, origin.y + rect.bottom),
                              all_screens=True)
    finally:
        if old_dpi:
            ui.SetThreadDpiAwarenessContext(ctypes.c_void_p(old_dpi))


def recording_protocol():
    with mmap.mmap(-1,64,tagname=CHANNEL) as bridge:
        return struct.unpack_from('<i', bridge, 12)[0]


def wait_recorded_time(pid, start_dsp, seconds, deadline):
    """Wait for the recorded audio budget; never release an intervening hold."""
    target = round((start_dsp + seconds) * 48000)
    while True:
        status = request('status', pid)
        if status['capture_paused']:
            return round(status['dsp_time'] * 48000) >= target
        if round(status['dsp_time'] * 48000) >= target:
            return True
        if time.monotonic() >= deadline:
            raise RuntimeError('原声计时中断，已结束本拍。')
        time.sleep(.008)


def freeze_recording(expected_pid):
    if recording_protocol() >= 1:
        while True:
            event = request('recording_freeze', expected_pid)
            if event['capture_paused']:
                event['action'] = 'freeze'
                return event
            time.sleep(0.06)

    # A currently running game may still have the previous DLL. Keep the
    # recorder rolling through the visible handoff without restarting that game.
    stable_since = None
    waiting = False
    deadline = time.monotonic() + 90
    warning = None
    while True:
        try:
            picture = legacy_game_picture(expected_pid)
            if picture is None:
                warning = 'Legacy transition check could not see the foreground game window.'
                break
            transition = transition_picture(picture)
        except (OSError, ValueError, ImportError) as exc:
            warning = f'Legacy transition check unavailable: {exc}'
            break
        now = time.monotonic()
        if transition:
            waiting = True
            stable_since = None
        elif not waiting:
            break
        elif stable_since is None:
            stable_since = now
        elif now - stable_since >= 3:
            break
        # An active scene load may not service control messages for several
        # seconds. Read the last acknowledgement without interrupting the load.
        with mmap.mmap(-1,64,tagname=CHANNEL) as bridge:
            frozen, pid = struct.unpack_from('<ii', bridge, 52)
        if pid != expected_pid:
            raise RuntimeError('The game session changed while waiting for the transition.')
        if frozen:
            break
        if now >= deadline:
            warning = 'Legacy transition check timed out after 90 seconds.'
            break
        time.sleep(0.15)
    event = request('freeze', expected_pid)
    if warning:
        event['transition_warning'] = warning
        print(warning, file=sys.stderr)
    return event


def read_transition(sequence):
    capacity = 512
    with mmap.mmap(-1, 24+capacity*12, tagname=r'Local\CodexOuterWildsStepPictures',
                   access=mmap.ACCESS_READ) as page:
        ack, blocked, count = struct.unpack_from('<qqi', page)
        if ack != sequence or not 0 <= count <= capacity or blocked < 0:
            raise RuntimeError('这步的过场验画记录不完整，已保留现场。')
        marks = [struct.unpack_from('<qi', page, 24+12*i) for i in range(count)]
        if struct.unpack_from('<q', page)[0] != sequence:
            raise RuntimeError('验画时游戏应答已改变。')
        return {'deferred_ms': blocked, 'marks': marks}

SURVIVAL = r'Local\CodexOuterWildsSurvival'


def survival_reply(sequence):
    with mmap.mmap(-1, 4096, tagname=SURVIVAL, access=mmap.ACCESS_READ) as page:
        ack, size = struct.unpack_from('<qi', page, 32)
        if ack != sequence or not 0 < size <= 4048:
            raise RuntimeError('未取得本步的安全读数。')
        return json.loads(page[48:48+size].decode('utf-8'))


def recorded_start(sequence, pid):
    with mmap.mmap(-1, 32, tagname=r'Local\CodexOuterWildsStepStart', access=mmap.ACCESS_READ) as page:
        ack, wall, dsp, game, scale = struct.unpack_from('<qqdff', page)
        if ack != sequence or scale <= 0 or struct.unpack_from('<q', page)[0] != sequence:
            return None
        return dict(action='resume', sequence=sequence, pid=pid, ms=wall, dsp_time=dsp, game_time=game,
                    time_scale=scale, capture_paused=False, audio_paused=False, step_limited=False,
                    observation_flags=0, checkpoint_locked=False)


def request(action, expected_pid=None, *, step=None, timeout=None, expected_hold=None, only_if_running=False,
            prepare_recording=False):
    with file_lock(ROOT/'checkpoints'/'bridge.lock', 5 if timeout is None else timeout), mmap.mmap(-1,64,tagname=CHANNEL) as bridge:
        pid, _ = struct.unpack_from('<ii',bridge,56)
        if expected_pid is not None and pid != expected_pid:
            raise RuntimeError('The game session changed before the command ran.')
        reuse_freeze = False
        if prepare_recording:
            if action not in ('status', 'survival_status', 'freeze'):
                raise ValueError('Recording preparation requires a status or freeze command.')
            if not pid:
                raise RuntimeError('No live game has registered the recording controls.')
            previous, opcode = struct.unpack_from('<qi', bridge)
            pending = previous != struct.unpack_from('<q', bridge, 16)[0]
            reuse_freeze = pending and action == 'freeze' and opcode == COMMAND['freeze']
            if previous & 1 or (pending and not reuse_freeze and opcode not in (COMMAND['status'], COMMAND['survival_status'])):
                raise RuntimeError('A previous game command has not been acknowledged; the window was left in place.')
            if action != 'freeze' and struct.unpack_from('<i', bridge, 52)[0]:
                activate_game_window(pid)
        if expected_hold is not None:
            audio, dsp = struct.unpack_from('<id', bridge, 36)
            held = struct.unpack_from('<i', bridge, 52)[0]
            pending = struct.unpack_from('<q', bridge)[0] != struct.unpack_from('<q', bridge, 16)[0]
            if pending or not held or not audio or round(dsp*48000) != round(expected_hold*48000):
                raise HoldChanged('空中动作的冻结接点已改变。')
        if only_if_running and struct.unpack_from('<i', bridge, 52)[0]:
            return None  # Leave an intervening manual hold or checkpoint in place.
        if action == 'drop_step' and struct.unpack_from('<i', bridge, 12)[0] < 7:
            raise RuntimeError('当前游戏尚未加载主动走下功能，本步未放行。')
        sequence = time.time_ns() // 2 * 2
        protocol = struct.unpack_from('<i', bridge, 12)[0]
        if (step is not None or action == 'survival_status') and protocol < 8:
            raise RuntimeError('当前游戏尚未加载舱外急停和探路拍照。')
        if step is not None:
            with mmap.mmap(-1, 4096, tagname=SURVIVAL) as page:
                struct.pack_into('<qiffi', page, 0, sequence, *step)
        # Timed recording releases keep the game's camera-input filter for the
        # whole interval. A human's ordinary resume keeps normal mouse control.
        opcode = 13 if action == 'resume' and expected_hold is not None and protocol >= 11 else COMMAND[action]
        if reuse_freeze:
            sequence = previous
        else:
            struct.pack_into('<qi',bridge,0,sequence-1,opcode)
            struct.pack_into('<q',bridge,0,sequence)
        protocol = struct.unpack_from('<i', bridge, 12)[0]
        # Scene loading can stop servicing the bridge while picture and sound keep recording.
        deadline = time.monotonic() + (timeout if timeout is not None else
                                       (90 if protocol >= 5 else 30) if action == 'recording_freeze' else 5)
        # Unity may stop updating entirely in the background. Publish the hold
        # before restoring focus so its first update sees the freeze request.
        focus_at = time.monotonic() + .15 if prepare_recording and action == 'freeze' else None
        while time.monotonic() < deadline:
            ack, wall, scale, audio, dsp, game, owned, reply_pid, locked = struct.unpack_from('<qqfidfiii',bridge,16)
            if reply_pid != pid:
                raise RuntimeError('The game session changed while waiting for acknowledgement.')
            if ack == sequence:
                if prepare_recording and action == 'freeze' and (not owned or not audio or scale != 0):
                    raise RuntimeError('The game did not confirm a frozen picture and paused audio.')
                if action in ('resume','short_step','plain_step','observe_step','jump_continue','drop_step') and locked:
                    raise RuntimeError('The game is held by an explicit checkpoint. Use quota_checkpoint.py resume.')
                event = dict(action=action,ms=wall,game_time=game,time_scale=scale,step_limited=((owned & 3)==2),
                            observation_flags=(owned >> 2) & 63,
                            audio_paused=bool(audio),dsp_time=dsp,capture_paused=bool(owned),
                            pid=pid,checkpoint_locked=bool(locked),sequence=sequence)
                if protocol >= 9 and owned and action in ('short_step','plain_step','observe_step','jump_continue','drop_step'):
                    start = recorded_start(sequence, pid)
                    if start is not None:
                        event['recorded_start'] = start
                if owned and action == 'recording_freeze' and struct.unpack_from('<i', bridge, 12)[0] >= 5:
                    event['transition'] = read_transition(sequence)
                    event['walking_stop'] = (owned >> 8) & 3
                    event['support_turned'] = bool(owned & 1024)
                if owned and action == 'recording_freeze' and struct.unpack_from('<i', bridge, 12)[0] >= 4:
                    try:
                        with mmap.mmap(-1, 64, tagname=r'Local\CodexOuterWildsCamera', access=mmap.ACCESS_READ) as camera:
                            rejected, accepted = struct.unpack_from('<ff', camera, 56)
                        if rejected >= 0 and accepted >= 0:
                            event['camera_input'] = dict(filtered_native_peak=round(rejected, 3),
                                                         accepted_command_peak=round(accepted, 3))
                    except OSError:
                        pass  # The freeze acknowledgement is valid even if diagnostics are unavailable.
                if protocol >= 8 and (action == 'survival_status' or (owned and action == 'recording_freeze')):
                    event['survival'] = survival_reply(sequence)
                return event
            if focus_at is not None and time.monotonic() >= focus_at:
                activate_game_window(pid)
                focus_at = None
            time.sleep(.01)
    raise RuntimeError('The game did not acknowledge capture control.')


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('action',choices=['status','freeze','resume','checkpoint','continue'])
    parser.add_argument('--log',type=Path)
    parser.add_argument('--prepare-recording', action='store_true',
                        help='Prepare the first recording freeze or read a confirmed hold in the foreground.')
    args = parser.parse_args()
    if args.prepare_recording and (args.action not in ('status', 'freeze') or args.log):
        parser.error('--prepare-recording is for status or the initial freeze without a recording log.')
    try:
        if args.action == 'freeze' and not args.log:
            data = request('freeze', prepare_recording=True)
        elif args.prepare_recording:
            data = prepare_recording_status()
        elif args.action == 'freeze' and args.log:
            data = freeze_recording(current_process()[0])
        else:
            data = request(args.action)
    except RuntimeError as error:
        if args.action == 'status' and str(error) == 'The game did not acknowledge capture control.':
            raise SystemExit('当前游戏没有回复状态查询。核对已冻结的现场用 capture_pause.py status --prepare-recording；'
                             '准备从眼前画面开录时用 capture_pause.py freeze --prepare-recording。')
        raise SystemExit(str(error))
    line = json.dumps(data)
    if args.log and args.action != 'status':
        with args.log.open('a',encoding='utf-8') as log:
            log.write(line+'\n')
    print(line)


if __name__ == '__main__':
    main()
