"""Native actor feedback and paths to verified auxiliary images."""

import hashlib
from pathlib import Path


VIEWS = {"地貌": "terrain_map", "运动": "motion_strip", "侧窗": "glance_view",
         "着陆": "landing_view", "岸边": "shore_view"}


def short(value, limit):
    return " ".join(str(value or "").split())[:limit]


def feedback(payload):
    """Only actor-facing results; never forward the complete recorder or audio report."""
    result = {}
    for key in ("error", "walking_stop", "方位", "来路", "身上速度", "移动模式", "picture_verified",
                "motion_note", "footing_note", "landing_reading", "jetpack_note", "terrain_note"):
        if payload.get(key) is not None:
            result[key] = short(payload[key], 160)
    for key in ("total_dsp_sec", "dsp_dur", "game_time", "dsp_end"):
        if isinstance(payload.get(key), (int, float)):
            result[key] = payload[key]
    if payload.get("shore", {}).get("note"):
        result["岸边"] = short(payload["shore"]["note"], 160)
    if payload.get("信号镜"):
        result["信号镜"] = payload["信号镜"]
    if payload.get("靠近目标"):
        result["靠近目标"] = payload["靠近目标"]
        if result["靠近目标"].get("移动方式") == "飞船着陆" and isinstance(payload.get("ok"), bool):
            result["工具执行成功"] = payload["ok"]
    if payload.get("登船"):
        result["登船"] = payload["登船"]
    if payload.get("自动驾驶"):
        result["自动驾驶"] = payload["自动驾驶"]
    revisit = payload.get("revisit_memory", {})
    if revisit.get("route_cards"):
        result["我的旧卡"] = [short(card.get("name", "") + " " + card.get("cue", ""), 100)
                           for card in revisit["route_cards"][:3]]
    rows = payload.get("scout", {}).get("沿途", [])
    if rows:
        result["侦察兵"] = {"张数": len(rows), "末张距离_米": rows[-1].get("距离_米"),
                         "见到危险标记": any(row.get("红三角危险") for row in rows)}
    observation = payload.get("observation") or {}
    if observation.get("signals"):
        result["提示"] = short(observation["signals"], 220)
    for name in ("route_note", "nearby_unseen", "air_motion"):
        if observation.get(name):
            result[name] = short(observation[name], 180)
    suit = payload.get("survival") or {}
    if suit.get("reason"):
        result["停步原因"] = short(suit["reason"], 120)
    ear = payload.get("audio_ear") or {}
    if isinstance(ear, dict) and ear.get("sound"):
        result["听到"] = short(ear["sound"], 300)
    elif isinstance(ear, dict) and ear.get("status") == "unavailable":
        result["听到"] = "这次没取得回听。"
    return result


def current_views(payload):
    views = {}
    available = {label: payload.get(key) for label, key in VIEWS.items()}
    available["足迹"] = (payload.get("visited") or {}).get("image")
    for row in (payload.get("scout") or {}).get("沿途", []):
        available[f"侦察{row['拍']}"] = row.get("截图")
    for label, filename in available.items():
        if filename and Path(filename).is_file():
            path = Path(filename).resolve()
            views[label] = [str(path), hashlib.sha256(path.read_bytes()).hexdigest()]
    return views


def view_image(views, label):
    if label not in views:
        raise ValueError("这一拍没有生成所选辅助图。可直接用 see 看当前现场。")
    path, digest = views[label]
    data = Path(path).read_bytes()
    if hashlib.sha256(data).hexdigest() != digest:
        raise ValueError("这张辅助图已被更新。可直接用 see 看当前现场。")
    return data
