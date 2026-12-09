"""Short, explicitly requested suit maneuvers, relative to the actor's chosen view."""
import math
import json
import os
from pathlib import Path

import capture_pause
import known_bodies


KEYS = dict(left="A", right="D", back="S", forward="W", up="SHIFT", down="CTRL")
ACTIONS = ("watch", "brake", "match", *KEYS)
AXES = (("left", "right"), ("down", "up"), ("back", "forward"))
LABELS = {"left":"左", "right":"右", "down":"下", "up":"上", "back":"后", "forward":"前"}


def vector(reading, field):
    values = [float(reading[field][axis]) for axis in "xyz"]
    if not all(map(math.isfinite, values)):
        raise ValueError("这次运动读数无效。")
    return values


def direction(axis, value):
    return AXES[axis][int(value > 0)]


def motion_report(reading):
    velocity = vector(reading, "velocity")
    accel = vector(reading, "freeAcceleration")
    axis = max(range(3),key=lambda i:abs(accel[i]))
    closing = reading["approach"]
    report = {"参照":"准星下的表面", "身体相对速度_米每秒":"，".join(
        LABELS[direction(i,v)]+f" {abs(v):.1f}" for i,v in enumerate(velocity) if abs(v)>=.25) or "基本静止",
        "沿表面滑动_米每秒": round(math.sqrt(max(0, sum(v*v for v in velocity)-closing**2)),1),
        "朝表面逼近_米每秒": round(closing,1),
        "松开推进的瞬时趋势": (f"相对这块地形，速度变化最大的一项是向{LABELS[direction(axis,accel[axis])]}，"
                         f"每秒约变 {abs(accel[axis]):.1f} 米/秒。" if abs(accel[axis])>=.3 else "已有的漂移会大致延续。")}
    if closing > .5:
        report["照此速度到表面约_秒"] = round(reading["clearance"]/closing, 1)
    return report


def brake_pulse(reading):
    velocity = vector(reading, "velocity")
    accel = vector(reading, "freeAcceleration")
    normal = vector(reading, "normal")
    thrust = reading["thrust"]
    closing = reading["approach"]
    if not math.isfinite(thrust) or thrust <= 0:
        return None, 0, "背包现在不能提供普通推力。"
    # Protect the normal component first on a collision course. A tangential pass
    # can be fast without closing on the surface.
    normal_accel = sum(a*n for a,n in zip(accel,normal))
    net_out = thrust + normal_accel
    margin = max(0, reading["clearance"]-.9)
    urgent = closing>.5 and (margin/closing < 1.4 or net_out <= 0 or
                              closing**2 > 1.4*net_out*margin)
    if urgent:
        axis = max(range(3), key=lambda i:abs(normal[i]))
        sign = math.copysign(1, normal[axis])
        authority = thrust*abs(normal[axis])+normal_accel
        seconds = .32 if authority<=0 else min(.32, closing/authority)
        note = "先减向表面冲去的速度。"
        if authority<=0 or closing**2 > 2*authority*margin:
            note += "按眼前距离和普通推力，可能来不及刹住；看旁边有没有开阔出口。"
    else:
        if max(map(abs,velocity))<.5:
            return None, 0, "相对漂移已经很小，先选下一处落脚点。"
        axis = max(range(3), key=lambda i:abs(velocity[i]))
        sign = -math.copysign(1, velocity[axis])
        if sign*accel[axis]>0 and abs(velocity[axis])/(sign*accel[axis])<.25:
            return None, 0, "当前受力已经在刹住这股漂移。保持视角，用 watch 看一小步。"
        authority = thrust+sign*accel[axis]
        seconds = .32 if authority<=0 else min(.32, abs(velocity[axis])/authority)
        note = "先抵消漂得最快的方向，再看剩下的速度。"
    return direction(axis, sign), max(50, round(1000*seconds)), note


def inspect(pid):
    with capture_pause.file_lock(known_bodies.ROOT/"checkpoints"/"known-bodies.lock", 1), known_bodies.open_running_bridge() as box:
        import struct
        if struct.unpack_from("<i",box,248)[0] != pid:
            raise RuntimeError("游戏进程已改变。")
        hud = known_bodies.request(box, "hud")
        if (hud.get("status") != "ok" or hud.get("grounded") is not False or
                hud.get("inside_ship") is not False or hud.get("in_water") is not False):
            return {"state":"inactive"}
        sample = known_bodies.request(box, "air")
        air = sample.get("air") or {}
        state = "visual" if sample.get("status")=="bad_request" else air.get("state") or "inactive"
        return {**air, "state":state, "can_match": bool(hud.get("in_zero_g") and any(
            item.get("locked") for item in hud.get("hud_targets") or []))}


def view_motion(before, after, seconds):
    """Measure only central image features. Object motion and head rotation are not suit velocity."""
    import cv2
    import numpy as np
    def gray(image):
        return np.asarray(image.convert("L").resize((480,270)))
    a,b=gray(before),gray(after)
    mask=np.zeros_like(a)
    mask[65:195,130:350]=255
    mask[126:144,228:252]=0
    unclear={"提示":"中央纹理没能可靠对上。换一块清楚的岩面作参照。"}
    def fit(src,dst):
        if len(src)<8:
            return None
        matrix,accepted=cv2.estimateAffinePartial2D(src,dst,ransacReprojThreshold=1.6)
        if matrix is None or accepted.mean()<.65 or accepted.sum()<8:
            return None
        if min(np.ptp(src[accepted.ravel().astype(bool)],axis=0))<22:
            return None
        return matrix
    pts=cv2.goodFeaturesToTrack(a,64,.02,6,mask=mask)
    transform=None
    if pts is not None and len(pts)>=8:
        end,ok,_=cv2.calcOpticalFlowPyrLK(a,b,pts,None)
        back,valid,_=cv2.calcOpticalFlowPyrLK(b,a,end,None)
        keep=ok.ravel().astype(bool) & valid.ravel().astype(bool) & (np.linalg.norm((back-pts)[:,0],axis=1)<1.)
        transform=fit(pts[keep,0],end[keep,0])
    if transform is None:
        # Faster passes can move a marking outside the optical-flow window.
        detector=cv2.SIFT_create(nfeatures=1000,contrastThreshold=.012)
        ka,da=detector.detectAndCompute(a,mask)
        kb,db=detector.detectAndCompute(b,None)
        if da is not None and db is not None and len(db)>=2:
            pairs=[m for m,n in cv2.BFMatcher().knnMatch(da,db,k=2) if m.distance<.74*n.distance]
            transform=fit(np.float32([ka[m.queryIdx].pt for m in pairs]),np.float32([kb[m.trainIdx].pt for m in pairs]))
    if transform is None or seconds<=0:
        return unclear
    rot=abs(math.degrees(math.atan2(transform[1,0],transform[0,0])))
    if rot>2.5:
        return {"提示":"这一眼画面在转，重新认准同一块岩面再比。"}
    pos=np.array([240.,135.])
    shift=transform[:,:2]@pos+transform[:,2]-pos
    zoom=math.hypot(transform[0,0],transform[1,0])-1
    report={"中央纹理位移_像素":[round(float(v),1) for v in shift],"中央纹理缩放_百分比":round(zoom*100,1)}
    if abs(shift[0])>=2 and abs(shift[0])>1.5*abs(shift[1]) and abs(zoom)<.04:
        side="左" if shift[0]<0 else "右"
        report["提示"]=f"中央纹理向{side}移。若盯住的是同一块岩壁、身体也没转，试向{side}轻推一次，看横滑是否减慢。"
        if rot<1.0 and abs(zoom)<.018 and abs(shift[0])>=3:
            report["横向试刹"]="left" if shift[0]<0 else "right"
    elif zoom>.025:
        report["提示"]="中央纹理在变大，留意是否在逼近；先看有没有横向出口。"
    else:
        report["提示"]="对照同一块纹理的大小和位置，再决定下一推。"
    return report


def maneuver(action, record, save_pair, options):
    from PIL import Image
    pid=capture_pause.current_process()[0]
    hold=capture_pause.request("status",pid)
    if not hold.get("capture_paused") or hold.get("checkpoint_locked"):
        raise ValueError("请先核对当前录制冻结帧。")
    state=inspect(pid)
    cache=options["log_path"].with_suffix(".eva.json")
    if state["state"]=="inactive":
        raise ValueError("当前没有确认处在可操作的舱外空中。")
    key,ms="-",125
    if action=="brake":
        if state["state"]=="surface":
            side,ms,note=brake_pulse(state)
            if side is None:
                return 0, {"ok":True,"pid":pid,"capture_paused":True,"eva":{"提示":note,"动前":motion_report(state)}}
        else:
            saved={}
            if cache.is_file():
                try:
                    saved=json.loads(cache.read_text(encoding="utf-8"))
                except (ValueError,OSError):
                    pass
            if (not isinstance(saved,dict) or saved.get("pid")!=pid or saved.get("side") not in ("left","right") or
                    round(hold["dsp_time"],3)!=saved.get("dsp")):
                raise ValueError("这一帧还没有可用的横漂读数。保持冻结；有余地时对准岩面用 watch，岩壁已在逼近就按眼前出口选方向短推。")
            side,ms,note=saved["side"],150,"按上一眼同一块纹理的移动，短推试刹横漂。"
        key=KEYS[side]
    elif action=="match":
        if not state["can_match"]:
            raise ValueError("原生匹配速度需要失重且已锁定你要跟随的参照。当前帧已保留。")
        key,ms,note="SP",250,"短按匹配速度，核对和所选参照的相对运动。"
    elif action in KEYS:
        key,ms,note=KEYS[action],180,"一次短推后看同一块地形。"
    else:
        note="保持镜头方向，观察中央纹理。"
    before=capture_pause.legacy_game_picture(pid)
    try:
        command=[str(Path(__file__).with_name("input.exe")),"eva",str(pid),"move",key,str(ms),"0","0"]
        rc,result=record(**{**options,"resolved_cmd":command})
        summary={"提示":note,"按键":key,"时长_毫秒":ms}
        result["eva"]=summary
        if rc or not result.get("capture_paused") or result.get("transition_ms"):
            return rc,result
        shot=result.get("shot")
        if before is not None and shot and not result.get("shot_error"):
            try:
                summary["对照图"]=str(save_pair(before,Path(shot),"eva"))
                with Image.open(shot) as after:
                    summary["画面对照"]=view_motion(before,after,result["dsp_dur"])
            except (ValueError,OSError) as exc:
                summary["验看提示"]=f"这一步留有录制回执；前后图暂时无法比较。{exc}"
        else:
            summary["验看提示"]="未取得两张清晰的现场画面，先以动后冻结帧为准。"
        try:
            after=inspect(pid)
        except (OSError,RuntimeError):
            summary["提示"]="动后读数暂未取得，请看冻结帧。"
            return rc,result
        track=summary.get("画面对照",{})
        if (after["state"] in ("visual","no_surface") and action=="watch" and
                track.get("横向试刹") and not (result.get("observation") or {}).get("signals")):
            memo={"pid":pid,"dsp":result["dsp_end"],"side":track["横向试刹"],
                  "slide":abs(track["中央纹理位移_像素"][0])/result["dsp_dur"]}
            temp=cache.with_suffix(".tmp")
            temp.write_text(json.dumps(memo),encoding="utf-8")
            os.replace(temp,cache)
        if action=="brake" and state["state"]!="surface" and "中央纹理位移_像素" in track:
            slide=track["中央纹理位移_像素"][0]/result["dsp_dur"]
            summary["中央横滑_像素每秒_动前动后"]=[round(saved["slide"],1),round(abs(slide),1)]
            if (slide<0)!=(side=="left") or abs(slide)>=saved["slide"]:
                summary["提示"]="横滑已换向或没有减慢，先松手看这一帧。"
        if state["state"]=="surface":
            summary["动前"]=motion_report(state)
        if after["state"]=="surface":
            summary["动后"]=motion_report(after)
            if state["state"]=="surface" and state["frame"]==after["frame"]:
                delta=math.dist(vector(after,"velocity"),[0]*3)-math.dist(vector(state,"velocity"),[0]*3)
                summary["相对速率变化_米每秒"]=round(delta,1)
                if delta>=-.1 and action=="brake":
                    summary["提示"]="这一推没测到明显减速。先看逼近和横滑分别怎样变，再决定换轴还是找出口。"
            elif state["state"]=="surface":
                summary["提示"]="准星下的参照已经换了，用新的动后读数重新判断。"
        elif state["state"]=="surface":
            summary["提示"]="原来的表面已离开准星，或已经离开空中操控状态。先看当前帧。"
        return rc,result
    finally:
        if before is not None:
            before.close()
