import argparse
import ctypes
from ctypes import wintypes
import json
import math
import mmap
from pathlib import Path
import struct
import sys
import time

ROOT = Path(__file__).resolve().parent
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))
CHANNEL = r'Local\CodexOuterWildsKnownBodies'
ACTIONS = {'known':1, 'position':2, 'lock':3, 'learn':4, 'hud':5, 'shore':6, 'footing':7, 'air':8}
REPLY_OFFSET = 256
SHORE_VERSION = 0x53485201
FOOTING_VERSION = 0x46540101
HUD_FIELDS = ('grounded', 'in_water', 'in_zero_g', 'inside_ship', 'hud_targets')
TARGET_FIELDS = ('kind', 'label', 'locked', 'distance_m', 'closing_mps', 'yaw_deg', 'pitch_deg', 'in_view')


def format_direction_hint(yaw_deg, pitch_deg, closing_mps):
    yaw, pitch = abs(yaw_deg), abs(pitch_deg)
    side = '右' if yaw_deg >= 0 else '左'
    if pitch >= 85:
        direction = '正上方' if pitch_deg > 0 else '正下方'
    elif yaw <= 5:
        direction = '正前方'
    elif yaw < 75:
        direction = f'{side}前方 {yaw:.0f}°'
    elif yaw <= 105:
        direction = f'{side}侧 {yaw:.0f}°'
    else:
        behind = '正后方' if yaw >= 175 else f'{side}后方'
        direction = f'{behind} {yaw:.0f}°（需大幅向{side}转）'

    parts = [direction]
    if 5 < pitch < 85:
        if pitch <= 25:
            height = '略高' if pitch_deg > 0 else '略低'
        else:
            height = '上方' if pitch_deg > 0 else '下方'
        parts.append(f'{height} {pitch:.0f}°')
    motion = '距离基本不变'
    if closing_mps > 0:
        motion = '正在靠近'
    elif closing_mps < 0:
        motion = '正在远离'
    parts.append(motion)
    return ' · '.join(parts)


def enrich_hud_reply(reply):
    if reply.get('status') != 'ok':
        return reply
    result = {key: reply[key] for key in ('status', 'origin', *HUD_FIELDS)}
    targets = []
    for raw in result['hud_targets'] or ():
        target = {key: raw[key] for key in TARGET_FIELDS}
        target['direction_hint'] = format_direction_hint(target['yaw_deg'], target['pitch_deg'], target['closing_mps'])
        targets.append(target)
    result['hud_targets'] = targets
    return result

def open_running_bridge():
    kernel = ctypes.WinDLL('kernel32', use_last_error=True)
    kernel.OpenFileMappingW.argtypes = (wintypes.DWORD, wintypes.BOOL, wintypes.LPCWSTR)
    kernel.OpenFileMappingW.restype = wintypes.HANDLE
    kernel.CloseHandle.argtypes = (wintypes.HANDLE,)
    handle = kernel.OpenFileMappingW(0x0002|0x0004,False,CHANNEL)
    if not handle:
        raise RuntimeError('The current game session has not loaded the staged navigation catalog.')
    try:
        return mmap.mmap(-1,4096,tagname=CHANNEL)
    finally:
        kernel.CloseHandle(handle)


def shore_reading(reply):
    reading = reply.get('shore') or {}
    state = reading.get('state') or 'unavailable'
    messages = {
        'unavailable': '这次读不到近岸地形。看冻结画面，沿可见岸线找低边。',
        'ashore': '脚下有支撑，已经上岸。先沿这一侧看看脚下的地通向哪儿。',
        'out_of_water': '已经离开水体，还未确认站稳。',
        'rise': '头顶这一小段有浮起的空间。先短浮一次，再从水线附近沿岸看。',
        'look_along': '眼前还没量到能站的低边。沿看得见的岸线侧转一小段，再找缓坡。',
        'head_blocked': '头顶这一步没有确认够宽的空间。退离顶面，转头看看旁边。',
        'tracking': '已准备对照这一步。',
    }
    yaw = int(reading.get('yaw', 0))
    direction = '正前' if yaw == 0 else f'{"右" if yaw > 0 else "左"}前约 {abs(yaw)}°'
    if state == 'bank':
        distance = float(reading['distance'])
        approach = '先短浮一点，再游近它。' if reading.get('rise_first') else '朝它短游一步，再对照岸边。'
        note = f'{direction}、约 {distance:.1f} 米有一块刚露出水面的缓坡，探到的宽度够落脚。{approach}'
    else:
        note = messages.get(state, messages['unavailable'])
        if state == 'head_blocked' and yaw:
            note = f'头顶余量不足，{direction}这一小步有空间，可以先挪出去再看。'
    if reply.get('status') == 'bad_request':
        state = 'visual'
        note = '本局只能看画面，工具没有测到坡度。先沿水线转头，看清一段从水下连续露出水面的地面，再朝它短游。只有反光、看不清岸边时，先退开换角度。'
    result = {'state': state, 'note': note}
    if reading.get('stalled'):
        result['progress'] = '连续两次朝同一近壁前游，相对岩壁几乎没挪动。先松开前进，横移或退开看两侧。'
    return result


def look_at_shore(phase=''):
    from capture_pause import file_lock
    try:
        with file_lock(ROOT/'checkpoints'/'known-bodies.lock', 1), open_running_bridge() as bridge:
            if struct.unpack_from('<i', bridge, 240)[0] != SHORE_VERSION:
                return shore_reading({'status':'bad_request'})
            return shore_reading(request(bridge, 'shore', phase, timeout=1.0))
    except (OSError, RuntimeError, ValueError):
        return shore_reading({})

def footing_reading(reply):
    raw = reply.get('footing') or {}
    state = raw.get('state') if reply.get('status') == 'ok' else 'unavailable'
    if state != 'surface':
        notes = {'inactive': '当前没有站在可测的局部重力面上。',
                 'unsettled': '脚下的吸力方向或边界还未确认。先看脚下，再量下一步。',
                 'older': '当前进程没有距离读数。看清脚下，沿连续岩面短走。'}
        return {'state': state or 'unavailable', 'note': notes.get(state, '这一步没量到可靠的脚下读数。')}
    result = {'state': state}
    for key, label in (('front','前'), ('left','左'), ('right','右')):
        lane = raw[key]
        walked, field = float(lane['walk_m']), float(lane['field_m'])
        if not 0 <= walked <= field <= 3:
            raise ValueError('脚下测量距离无效')
        prefix = f'已确认可贴走 {walked:g} 米。' if walked else ''
        if lane['end'] == 'limit':
            note = '眼前至少 3 米有贴墙吸力，脚下连续，身体能通过。'
        elif lane['end'] == 'blocked':
            note = prefix + '看得见的障碍挡身，后面的吸力和落脚未知。'
        elif lane['end'] == 'sample':
            gravity = {1:f'贴墙吸力至少到 {field:g} 米', -1:'下一小步已超出测到的同向吸力', 0:'下一小步吸力未确认'}
            floor = {1:'有连续落脚', -1:'落脚不连续或太窄', 0:'落脚未确认'}
            room = {1:'身体能通过', -1:'身体被挡', 0:'身体空间未确认'}
            note = prefix + '，'.join((gravity[lane['field']], floor[lane['floor']], room[lane['room']])) + '。'
        else:
            note = prefix + '再往前看不清。' if walked else '看不清，低头或转向这一侧再量。'
        result[label] = note
    return result


def movement_reading(raw):
    """Classify the unrounded reading, with the same boundaries as WalkingGround."""
    if not isinstance(raw, dict) or raw.get('grounded') is not True:
        return None
    g = raw.get('gravity_x')
    if type(g) not in (float, int) or not math.isfinite(g) or g < 0:
        return {'mode': 'unknown', 'note': '重力读数不足。'}
    suited, pack = raw.get('suited'), raw.get('jetpack')
    if type(suited) is not bool or type(pack) is not bool:
        return {'mode': 'unknown', 'note': '装备状态未确认。'}
    usable = suited and pack
    if g >= 1.45:
        mode, label, hint = 'high', '高重力', '下落加速快，留意减速距离'
    elif not usable:
        mode, label = 'normal', '常重力'
        hint = '背包暂时不可用' if suited else '未穿宇航服'
    elif g <= .85:
        mode, label, hint = 'low', '低重力', '可连续走、跳或喷气'
    else:
        mode, label, hint = 'normal', '常重力', '可连续走、跳或喷气'
    if g < .4:
        hint += '。起跳后滞空较久' + ('，需要时轻点 CTRL 贴地' if usable else '')
    value = f'{g:.2f}'.rstrip('0')
    if value.endswith('.'):
        value += '0'
    if .85 < g < 1.45 and float(value) in (.85, 1.45):
        value = str(g)
    return {'mode': mode, 'very_low_gravity': g < .4, 'jetpack': usable, 'visible_landing': raw.get('visible_landing') is True,
            'note': f'{label}（{value}×）— {hint}'}


def look_at_footing(pid=None, *, landing=False):
    from capture_pause import file_lock
    try:
        with open_running_bridge() as bridge:
            version, owner = struct.unpack_from('<ii', bridge, 244)
            if version != FOOTING_VERSION:
                return footing_reading({'status':'ok','footing':{'state':'older'}})
            if pid is not None and owner != pid:
                return footing_reading({})
            with file_lock(ROOT/'checkpoints'/'known-bodies.lock', 0.5):
                if struct.unpack_from('<ii', bridge, 244) != (version, owner):
                    return footing_reading({})
                reply = request(bridge, 'footing', 'landing' if landing else '', timeout=0.8)
                result = footing_reading(reply)
                air = reply.get('air') or {}
                if air.get('state') == 'surface':
                    from eva import motion_report
                    result['air_motion'] = motion_report(air)
                if reply.get('status') != 'ok':
                    return result
                if 'movement' in reply:
                    result['movement'] = movement_reading(reply['movement'])
                elif air.get('state') == 'surface':
                    # Legacy air acceleration is relative to a moving surface. Never
                    # use it as proof of a standing load or permission to cross a lip.
                    accel = math.hypot(*(float(air['freeAcceleration'][k]) for k in 'xyz')) / 12
                    if math.isfinite(accel):
                        result['air_motion']['相对表面加速度'] = f'约 {accel:.2f}×（空中估算）'
                elif result['state'] in ('surface', 'unsettled'):
                    result['movement'] = movement_reading({'grounded': True})
                else:
                    hud = request(bridge, 'hud', timeout=0.35)
                    if hud.get('status') == 'ok' and all(type(hud.get(k)) is bool
                                                         for k in ('grounded','inside_ship','in_water')):
                        on_foot = hud['grounded'] and not (hud['inside_ship'] or hud['in_water'])
                        result['movement'] = movement_reading({'grounded': on_foot})
                return result
    except (OSError, RuntimeError, ValueError, TypeError, KeyError, AttributeError, struct.error):
        return footing_reading({})


def request(bridge, action, name='', timeout=3):
    payload=name.strip().encode('utf-8')
    if len(payload)>192:
        raise ValueError('Body label too long.')
    command=(time.time_ns()//2)*2
    struct.pack_into('<qii',bridge,0,command-1,ACTIONS[action],len(payload))
    bridge[16:16+len(payload)]=payload
    struct.pack_into('<q',bridge,0,command)
    deadline=time.monotonic()+timeout
    while time.monotonic()<deadline:
        sequence,length=struct.unpack_from('<qi',bridge,REPLY_OFFSET)
        if sequence==command and 0<length<=3800:
            begin=REPLY_OFFSET+16
            data=bridge[begin:begin+length]
            if struct.unpack_from('<q',bridge,REPLY_OFFSET)[0]==sequence:
                return json.loads(data)
        time.sleep(0.015)
    raise RuntimeError('No reply from the game. Check that it is still running.')

def main():
    parser=argparse.ArgumentParser()
    commands=parser.add_subparsers(dest='action',required=True)
    commands.add_parser('known')
    commands.add_parser('hud')
    commands.add_parser('shore')
    commands.add_parser('footing')
    for action in ('position','lock','learn'):
        command=commands.add_parser(action)
        command.add_argument('name')
    commands.add_parser('staged')
    args=parser.parse_args()
    if args.action == 'footing':
        print(json.dumps(look_at_footing(), ensure_ascii=False))
        return 0
    if args.action == 'shore':
        print(json.dumps(look_at_shore(), ensure_ascii=False))
        return 0
    if args.action=='staged':
        file=ROOT/'catalog-next'/'known-astro.txt'
        print(json.dumps({'status':'staged','known':file.read_text(encoding='utf-8-sig').splitlines()},ensure_ascii=False))
        return 0
    from capture_pause import file_lock
    with file_lock(ROOT/'checkpoints'/'known-bodies.lock', 3), open_running_bridge() as bridge:
        reply=request(bridge,args.action,getattr(args,'name',''))
    if args.action == 'hud':
        reply = enrich_hud_reply(reply)
        from visited_space import compass, compass_lines
        surface = compass() if reply.get("status") == "ok" else {}
        if surface:
            reply = {"方位": " ｜ ".join(compass_lines(surface)), **reply, "compass": surface}
    else:
        reply = {key: value for key, value in reply.items() if key not in HUD_FIELDS and key not in ('shore','footing','air')}
    print(json.dumps(reply,ensure_ascii=False))
    return 0 if reply['status'] in ('ok','learned') else 1

if __name__=='__main__':
    try:
        sys.exit(main())
    except (OSError,RuntimeError,ValueError) as error:
        print(error,file=sys.stderr)
        sys.exit(1)
