import ctypes
from ctypes import wintypes
import json
import math
import mmap
import struct
import subprocess
import sys
import time

from pathlib import Path

ROOT = Path(__file__).resolve().parent
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

def log(event, **fields):
    entry = dict(ms=round(time.time()*1000),event=event,**fields)
    encoded = json.dumps(entry, ensure_ascii=False)
    print(encoded,flush=True)
    with Path(__file__).with_name('point-events.jsonl').open('a',encoding='utf-8') as file:
        file.write(encoded+'\n')

def look_motion_note(survival):
    if survival.get("groundSurface") is None and (survival.get("lateralSpeed") or 0) >= 3:
        return "这一步只转了视角，身体还在横漂。要减速用 eva brake，保持地标入镜看下一拍的速度。"
    return None


def jump_event(action, phase, fallback):
    if phase == 8 and action == "jump":
        return "跳跃中途验画"
    if action in ("jump","assess") and phase == 3:
        return "测量完成" if action == "assess" else "跳跃短步结束"
    return fallback


def jump_reading(channel, phase=None):
    distance, rise, charge, flags, issue, approach = struct.unpack_from('<fffiif',channel,56)
    if issue == 1:
        return {'提示':'所选位置没有确认到能站的落点。'}
    if issue == 6:
        return {'提示':'已朝所选方向尝试跳跃。', '曾离地':bool(flags & 1), '当前着地':bool(flags & 4)}
    if issue == 3:
        return {'提示':'先确认已站稳、能控制角色，再在画面内选落点。'}
    data = {'距所选落点_水平米':round(distance,2),'落点比脚下高_米':round(rise,2),
            '曾离地':bool(flags & 1),'助推曾点火':bool(flags & 2),'当前着地':bool(flags & 4),
            '剩余充能':round(charge,2)}
    data['起跳前沿目标方向连续落脚_米' if approach<0 else '起跳前距落脚中断_米'] = round(abs(approach),2)
    if flags & 1 and not flags & 4:
        data['提示'] = '还在空中，按眼前落点接下一小步推进，再看距离和高度差。'
    if issue == 2:
        data['提示'] = '当前背包无法助推，先看装备、燃料和充能。'
    if issue == 4:
        data['提示'] = '这次跳跃已入水。'
    elif issue == 5:
        data['提示'] = '已交回操作，看这一帧再选下一步。'
    elif phase == 8 and flags & 8:
        data['提示'] = '同一次跳跃已暂停验画。'
    return data

def try_directional_jump(action, phase, channel, x, pid):
    # Older modules can aim a measured leap, but refuse to launch without a
    # landing fix. Only fall back after that specific grounded selection.
    if action != "jump" or phase != 5 or struct.unpack_from("<i", channel, 72)[0] not in (1, 2):
        return None
    import capture_pause
    if capture_pause.current_process()[0] != pid:
        raise RuntimeError("跳跃现场已改变。")
    # Smoothly face the selected part of the view. The older module does
    # not supply a world-space ray for an unmeasured destination.
    yaw = math.degrees(math.atan((2*x-1)*math.tan(math.radians(50))))
    keys = [str(ROOT/"input.exe"), "--await-resume", str(pid)]
    if abs(yaw) > 1:
        keys += ["aim", "-", str(max(180, round(abs(yaw)*9))), str(round(yaw/.097)), "0"]
    keys += ["move", "W+SP", "220", "0", "0", "move", "W+SHIFT", "850", "0", "0"]
    driver = subprocess.run(keys, input="GO\n", text=True, encoding="utf-8", errors="replace",
                            capture_output=True, timeout=5, creationflags=subprocess.CREATE_NO_WINDOW)
    output = driver.stdout.splitlines()
    if driver.returncode or output != ["READY"]:
        raise RuntimeError(driver.stderr.strip() or "按键中断，请核对当前画面。")
    return {"提示":"按所选的大致方向发出了起跳和推进，落点看画面确认。"}

def require_jump_support():
    import capture_pause
    if capture_pause.recording_protocol() < 5:
        raise ValueError('当前进程尚未加载选点跳跃辅助。')

def require_approach_support():
    import capture_pause
    if capture_pause.recording_protocol() < 14:
        raise ValueError("当前游戏还没有加载靠近可见目标的控制。")

APPROACH_ACTIONS = {"reach":8,"again":9,"land":10}
# The controller limits the maneuver in simulated time. Allow a slow capture
# machine to finish those frames before declaring the game unresponsive.
APPROACH_WATCHDOG_SEC = 90.

def action_timeout(action):
    return APPROACH_WATCHDOG_SEC if action in APPROACH_ACTIONS else 19.

def check_view_change(channel, yaw, pitch):
    # Query the current eye angle while the recording is still frozen.
    seq=(time.time_ns()//2)*2
    struct.pack_into("<qi4f",channel,0,seq-1,18,0.,0.,0.,0.)
    struct.pack_into("<q",channel,0,seq)
    end=time.monotonic()+2.
    while struct.unpack_from("<q",channel,48)[0]!=seq:
        if time.monotonic()>=end:
            raise RuntimeError("没有收到当前视角。")
        time.sleep(.008)
    current=struct.unpack_from("<f",channel,56)[0]
    if abs(yaw)<.8 and (pitch==100. or abs(pitch-current)<1.5):
        raise ValueError("已经朝向这个角度，本次不用转头。要向右看请给正的 --yaw。")

def pin_selection(channel, x, y, look_x=0., look_y=0.):
    # Resolve the pixel before the recorder releases the frame. A fast sideways
    # drift can put a completely different rock beneath that pixel a frame later.
    seq=(time.time_ns()//2)*2
    struct.pack_into('<qi4f',channel,0,seq-1,11,x,y,look_x,look_y)
    struct.pack_into('<q',channel,0,seq)
    end=time.monotonic()+4.
    while time.monotonic()<end:
        if struct.unpack_from('<q',channel,48)[0]==seq:
            return seq+2
        time.sleep(.008)
    raise RuntimeError('游戏没有确认画面里的选点。')

def finish_landing_picture(channel, phase):
    # ExitLandingView animates back to the console over .50 seconds of game time.
    # Keep this part of the action in the recording before the actor freezes it.
    mode, why = struct.unpack_from("<ii", channel, 68)
    if phase != 3 or mode != 5 or why not in (0,12):
        return
    import capture_pause
    if capture_pause.recording_protocol()<16:
        return
    pid=capture_pause.current_process()[0]
    first=capture_pause.request("status",pid)
    end=first["game_time"]+.52
    wall=time.monotonic()+2.
    current=first
    while current["game_time"]<end and current["time_scale"]>0 and time.monotonic()<wall:
        time.sleep(min(.12,end-current["game_time"]))
        current=capture_pause.request("status",pid)

def approach_reading(channel, phase, action=None):
    distance,speed,initial,mode,why=struct.unpack_from("<fffii",channel,56)
    if phase==5 and action=="land":
        mode=5  # Earlier modules could refuse before publishing the requested mode.
    notes={1:"请在能操控角色时选点。",2:"这条视线没有选中实体。",4:"前面受阻，换侧面或另选落脚点。",
           5:"本拍走完，可继续靠近同一点。",6:"操作已交回。",8:"所选处放不下船，已在旁边悬停。",
           9:"船已接地，请看当前停在哪里。",11:"从这侧没有找到能走或短跳上去的路线。可换一侧或另选站位。",
           13:"飞船已靠近，起落架还没有全部落稳。可另选一块空地。",
           14:"这一点落在边沿后方或下方的远景，已拦住移动。请点靠里、看得清的落脚处。",
           15:"背包前面和两侧受阻，上方也没有通路，已减速停稳并交回操作。若眼前是凸出的岩檐，先看身后落脚，退到开阔处再从檐外起跳。",
           18:"脚下路线已中断。看清新图后，沿空隙走或自行跳过。",
           19:"飞船持续推不动，已交回操纵。换一块空地或手动挪开。",
           16:"前方受阻，背包已制动，角色仍在移动。请接手并查看当前速度。"}
    if mode==5:
        arrived="已在选点旁的平地接地" if why==12 else "已接地"
    elif why==17:
        arrived="已进入船舱，请看舱内画面。"
    else:
        arrived="已到落脚点，当前站位看不清所选部位，先看画面再换观察位置。" if why==10 else ("已到目标旁，可以接步。" if speed>=.72 else "已到目标旁并稳住")
    modes={1:"步行",2:"背包",3:"失重接近",4:"飞船接近",5:"飞船着陆",6:"水中接近",7:"冰面控速"}
    used=struct.unpack_from('<i',channel,76)[0]
    reading={"结果":arrived if phase==3 else notes.get(why,"正在靠近"),
            "起始距离_米":round(initial,2),"离停车点_米":round(distance,2),"相对速度_米每秒":round(speed,2),
            "移动方式":modes.get(mode,"观察"),"用过的移动方式":[name for i,name in modes.items() if used & (1<<i)]}
    if mode==5:
        # Bit 256 means both endpoints refer to the original, body-fixed mark
        # within THIS request. Older modules put the parking error at offset 56.
        measured = phase != 5 and why != 2
        same_mark = measured and bool(used & 256)
        pads = bool(used & 512) if same_mark else None
        parking = struct.unpack_from("<f",channel,44)[0] if same_mark else distance
        gain = initial-distance if same_mark else None
        reading.update({
            "导航状态": {3:"结束",5:"拒绝",6:"停止",7:"受阻"}.get(phase,"执行中"),
            "控制器原因码": why,
            "起始距离_米": round(initial,2) if measured else None,
            "离所选点_米": round(distance,2) if same_mark else None,
            "离停车点_米": round(parking,2) if measured else None,
            "本次靠近_米": round(gain,2) if same_mark else None,
            "相对速度_米每秒": round(speed,2) if measured else None,
            "起落架已落稳": pads,
            "着陆结果": "未知" if pads is None else ("接地点未确认" if pads else "未接地"),
            "阻塞原因": "未知" if phase==7 else None,
        })
        if phase==5:
            reading["用过的移动方式"]=[]
        if phase==3 and why in (0,12) and pads:
            reading["着陆结果"]="已着陆"
        elif phase==3 or why==9:
            reading["结果"]="起落架已接地，未确认在目标处完成着陆。" if pads else "本拍已结束，未确认起落架接地。"
        elif why==5:
            if gain is None:
                reading["结果"]="本拍到时，缺少到同一选点的起终读数。"
            else:
                reading["结果"]="本拍到时，已靠近所选点。" if gain>=3 else "本拍到时，未能明显靠近所选点。可换点或手动挪开。"
        elif why==4:
            reading["结果"]="起飞后起落架仍接地，已交回操纵。"
        elif why==13:
            reading["结果"]="起落架没有全部落稳，可另选一块空地。"
        elif phase==7 and why not in notes:
            reading["结果"]="进场受阻，原因未知。"
        return reading
    if mode==4 and used & 256:
        reading["离所选点_米"]=round(distance,2)
        reading["离停车点_米"]=round(struct.unpack_from("<f",channel,44)[0],2)
        reading["本次靠近_米"]=round(initial-distance,2)
        reading["起落架已落稳"]=bool(used & 512)
        if phase!=3 and why==5:
            reading["结果"]="本拍到时，已靠近所选点。" if initial-distance>=3 else "本拍到时，未能明显靠近所选点。可换点或手动挪开。"
    return reading

def boarding_reading(channel,phase):
    distance,side,outward,word=struct.unpack_from("<fffi",channel,56)
    if word >> 16 != 0x4244:
        return {"结果":"请先到能看清舱底入口的近处。"} if phase==5 else {}
    stage=word & 255
    labels={1:"仍在靠近入口",2:"已对准入口",3:"正在光束中",4:"已进舱",5:"已远离入口，交回操纵"}
    result=labels.get(stage,"登船中")
    if phase==7 and stage!=5:
        result+="，这次未进舱"
        if stage==2 and word & 1024 and not word & 512:
            result+="，船底光束当前未开启"
    return {"结果":result,"距舱门_米":round(distance,2),"偏离光束轴_米":round(side,2),
            "远离舱门速度_米每秒":round(outward,2),"进过光束":bool(word & 256)}

CABIN_ACTIONS = {"exit-ship":12,"board-ship":13,"suit":15,"lift":16,"wake":17}

def cabin_input(channel, previous):
    request = struct.unpack_from("<i", channel, 72)[0]
    if request == 3 and previous != request:
        # Compatibility with older installed DLLs. Current navigation supplies
        # both movement axes from the measured clearance and never requests 3.
        subprocess.run([str(ROOT/"input.exe"), "move", "D", "165", "0", "0",
                        "move", "W", "245", "0", "0"], check=True)
        struct.pack_into("<i",channel,76,1)
    if request in (1, 2, 4) and request != previous:
        key = "Q" if request == 1 else "E"
        subprocess.run([str(ROOT/"input.exe"), "move", key, "100", "0", "0"], check=True)
    return request

def main():
    if len(sys.argv) < 2 or sys.argv[1] in ("-h", "--help"):
        print("point.py reach|land x y [look_x look_y]  向可见落脚点连续移动或降落。地表按环境走或喷气跃进；驾驶时按照当前降落画面选最近的空地。")
        print("point.py ground|person|jump|assess x y   选择地面、人物或跳跃位置。")
        print("point.py exit-ship|board-ship            停稳后出舱，或从舱底光束登船。")
        print("point.py again|stop                     继续靠近上个选点，或交回操作。")
        print("录制中使用 act.py cabin --take <take> exit 或 board。大拐角先转身，直路上绕小障碍只需选一次目的地。")
        return 0
    action = sys.argv[1]
    if action == "reach" and "--land" in sys.argv[2:]:
        sys.argv.remove("--land")
        action = "land"
    if action == "look":
        from act import parse_inprocess_action, resolve_command
        runner = parse_inprocess_action(resolve_command(["point.py", *sys.argv[1:]]))
        runner.prepare()
        try:
            return runner.run()[0]
        finally:
            runner.close()
    kind = {'stop':0,'ground':1,'person':2,'jump':6,'assess':7,**APPROACH_ACTIONS,**CABIN_ACTIONS}[action]
    if action in ("jump","assess"): require_jump_support()
    if action in APPROACH_ACTIONS: require_approach_support()
    x,y = (0.5,0.5) if action in ('stop','again',*CABIN_ACTIONS) else map(float, sys.argv[2:4])
    if not all(math.isfinite(a) and 0<a<1 for a in (x,y)):
        raise ValueError('Point coordinates must be in the viewport')
    fx,fy = map(float,sys.argv[4:6]) if len(sys.argv)==6 else (0.0,0.0)
    import capture_pause
    pid = capture_pause.current_process()[0] if action == "jump" else None
    with mmap.mmap(-1,80,tagname=r'Local\CodexOuterWildsPoint') as channel:
        seq=(time.time_ns()//2)*2
        if action in ('reach','land'):
            seq=pin_selection(channel,x,y,fx,fy)
            fx=-1.
        log('selected',kind=action,x=x,y=y)
        struct.pack_into('<qi4f',channel,0,seq-1,kind,x,y,fx,fy)
        struct.pack_into('<q',channel,0,seq)
        start=time.monotonic()
        previous=None
        last_key=0
        while time.monotonic()-start<action_timeout(action):
            ack=struct.unpack_from('<q',channel,48)[0]
            if ack==seq:
                if action in CABIN_ACTIONS: last_key=cabin_input(channel,last_key)
                _,phase,detour,ms,waypoints=struct.unpack_from('<5i',channel,24)
                status=(phase,detour,ms,waypoints)
                directional = try_directional_jump(action, phase, channel, x, pid)
                if directional:
                    log("方向跳跃", **directional)
                    return 0
                if status!=previous:
                    labels={2:'walking',3:'arrived',4:'talk_visible',5:'refused',6:'stopped',7:'blocked'}
                    log(jump_event(action,phase,labels.get(phase,'waiting')),detour=bool(detour),plan_ms=ms,waypoints=waypoints,
                        **(jump_reading(channel, phase) if action in ('jump','assess') and phase>=3 else
                           approach_reading(channel,phase,action) if action in APPROACH_ACTIONS and phase>=3 else
                           boarding_reading(channel,phase) if action=="board-ship" and phase>=3 else {}))
                    previous=status
                if phase>=3:
                    if action in APPROACH_ACTIONS:
                        finish_landing_picture(channel,phase)
                    return 0 if action in APPROACH_ACTIONS or phase in (3,4,6) else 1
            elif time.monotonic()-start>2:
                raise RuntimeError('Waiting for a live point-navigation mod')
            time.sleep(0.02)
        raise RuntimeError('Route status timed out')

if __name__=='__main__':
    try:
        sys.exit(main())
    except (KeyError,ValueError,RuntimeError,PermissionError) as err:
        print(err,file=sys.stderr)
        sys.exit(1)

