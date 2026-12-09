"""Actor-only, single-image turns. The recorder owns footage and diagnostic evidence."""

import json
import os
from pathlib import Path
import re
import subprocess
import tempfile
import uuid

import capture_pause
import recording_notes
import place_memory
from actor_feedback import VIEWS, current_views, feedback, short, view_image
import shutil


RECENT = 5
PERSONA = Path(os.environ.get("OW_ACTOR_PERSONA", str(Path(__file__).with_name("persona.txt"))))
LIMITS = {"seen": 700, "next": 180, "memory": 320, "subject": 40, "learned": 240, "at_place": 1,
          "features": 60}
SCHEMA = {
    "type": "object", "additionalProperties": False, "required": list(LIMITS),
    "properties": {name: {"type": "string"} for name in LIMITS},
}
INSTRUCTIONS = """你是正在亲自盲玩的演员。这是同一段游玩的下一眼。只凭本次画面、自己的回忆和现场反馈判断。
seen 用第一人称讲这次实际看到什么、刚才的尝试有没有奏效。看不清就直说，画面上的新正文按问题准确读。需要点选时，指出眼前目标在画面上的相对坐标。
next 写自己接下来想做的一件具体的事及理由。purpose 是之前的打算，did 才是实际操作；两者对不上时，以这次操作与画面为准。准备发动作时再对一次：看向地标用 look，制止空中横漂用 eva brake，沿地面走就不要夹带起跳和上喷。已经看见想进的开口时，先认准门槛的落脚面。
想近看一个东西，在 next 标出它自身轮廓接触地面的位置，再标出你想看的部位，写成“靠近(x,y)，看(x,y)”。两点可重合。横纵比例从左上角算。前景空地看起来挨着东西，实际可能还隔着一段路。只想走到某处才单报落脚点。目的地由你选。
memory 是写给几步以后的自己的一小段话。接住还没解决的目标、有效或失败的办法、猜想和情绪；
保留仍有用的旧事，新证据推翻了就明确改正，分清亲眼看到和猜测。最近五步已有单独记录，按键流水和用过的读数无需逐条再抄；会影响以后决定的细节才写进 memory。
随记里明确标为说过的话才当作台词，自己的猜想仍是猜想。无需每一步都说台词。不要查资料、开工具或凭游戏知识预告。
有值得下次再用的新见闻才填写 subject、learned，否则都留空。subject 用自己认识的地点、人或话题名，尽量沿用旧名。learned 只记这拍亲见、亲耳听到或读到的具体信息，注明谁说的，猜想写明是谁的猜想。纠正旧判断时写清之前怎么想、这回见到了什么。普通赶路、重复提醒和旧卡不重复抄。
at_place 只在亲自站到并凭实景认准 subject 所指地点时填“是”。此时 features 可从 seen 原文选两三个能远辨的外观特征，用顿号分开。远望、读日志、听人讲别处、人物或可移动物件都把这两栏留空。旧地点提醒只说明自己从前有过这段经历，眼前的物件还要自己认。
用简短自然的中文。seen 最多 700 字，next 最多 180 字，memory 最多 320 字。"""


class FrameTimeout(RuntimeError):
    pass


def service_busy(stdout, stderr):
    diagnostic = (stdout or b"") + (stderr or b"")
    return bool(re.search(rb"\b429\b|rate.limit.exceeded|usage.limit.reached|too many requests",
                          diagnostic, re.I))


BUSY = "Codex 看图暂时被限流。现场和刚才的动作已记好，稍后只用 see 重看。"


def state_path(root, take):
    recording_notes.take_group(take)  # validate before constructing a file name
    return root / (take + "-单帧接点.json")


def load_state(path):
    if path.exists():
        data = recording_notes.read_object(path)
        if data.get("version") != 1 or not isinstance(data.get("recent"), list):
            raise ValueError("演员接点无法读取，请保留文件并检查。")
        return data
    return {"version": 1, "step": 0, "goal": "", "memory": "", "recent": [], "pending": None}


def cue_card(root):
    text = (root / "本局推理笔记.md").read_text("utf-8-sig")
    section = re.search(r"^## 零、[^\n]*\n(.*?)(?=^## |\Z)", text, re.M | re.S)
    return section.group(1).strip()[:1500] if section else ""


def action_name(args):
    if args.subcommand == "run":
        return short(" ".join(args.cmd).removeprefix("-- "), 150)
    if args.subcommand == "dwell":
        return f"留镜 {args.sec} 秒" if args.sec is not None else f"阅读 {args.chars} 字"
    if args.subcommand == "scout-sweep":
        return f"放出侦察兵，尝试拍 {args.steps} 张"
    return short(" ".join((args.subcommand, getattr(args, "action", ""),
                           str(getattr(args, "seconds", "") or ""))).strip(), 150)


def remember_step(state, row):
    state["recent"] = ([old for old in state["recent"] if old["step"] != row["step"]] + [row])[-RECENT:]


def queue(path, state, *, stamp, did, result, focus="", goal=None, observe=False, view="现场", location=None):
    """Called under the action lock. A retry at the same instant is not a second action."""
    pending = state["pending"]
    if pending and not observe:
        raise ValueError("上一拍的看图还没完成，先用 see 核对同一冻结时刻。")
    if pending and pending["stamp"] is None:
        pending = dict(pending, stamp=stamp)
    if pending and pending["stamp"] != stamp:
        old = {k: pending[k] for k in ("step", "stamp", "purpose", "did", "result")}
        remember_step(state, dict(old, outcome="这一拍未看完，当时的结果尚未核实。", next="核对现在的现场"))
        pending = None
    if goal is not None:
        state["goal"] = short(goal, 400)
    if pending:
        pending = dict(pending)
    else:
        last = state["recent"][-1] if state["recent"] else {}
        revisit = observe and last.get("stamp") == stamp
        if not revisit:
            state["step"] += 1
        pending = dict(step=state["step"], stamp=stamp, did=last["did"] if revisit else did,
                       purpose=last.get("purpose" if revisit else "next", "") or state["goal"],
                       result=last["result"] if revisit else result, focus="")
    if focus:
        pending["focus"] = short(focus, 380)
    pending["view"] = view
    pending["location"] = location
    pending["request"] = uuid.uuid4().hex
    state["pending"] = pending
    recording_notes.store_note(path, state)
    return pending


def movement_text(state, pending):
    location = pending.get("location")
    previous = next((r for r in reversed(state["recent"]) if r["stamp"] != pending["stamp"]), {})
    origin = previous.get("location")
    if not location or not origin or location["planet"] != origin["planet"]:
        return ""
    start, end = origin["point"][0], location["point"][0]
    if abs(start-end) < .5:
        return ""
    def latitude(value):
        return ("北纬" if value >= 0 else "南纬") + f"{abs(value):.1f}°"
    return f"{latitude(start)} → {latitude(end)}，往{'北' if end > start else '南'}走了"


def make_prompt(state, persona, card, notes, recalled=()):
    pending = state["pending"]
    context = {"本段目标": state["goal"], "接档": card, "我的未完事项和经验": state["memory"],
               "最近几步": [{k: row[k] for k in ("purpose", "did", "outcome", "next")}
                           for row in state["recent"][-RECENT:]],
               "我的现场随记": [short(n["text"], 180) for n in notes[-3:]],
               "这一拍": {k: pending[k] for k in ("step","purpose","did","result","focus","view")}}
    for recent, row in zip(context["最近几步"], state["recent"][-RECENT:]):
        if "信号镜" in row.get("result", {}):
            recent["信号镜"] = row["result"]["信号镜"]
    if recalled:
        context["我的旧见闻，认地点还要对实景"] = list(recalled)
    movement = movement_text(state, pending)
    if movement:
        context["实际移动"] = movement
    return INSTRUCTIONS + "\n我的人设：\n" + persona + "\n" + json.dumps(context, ensure_ascii=False)


def infer(image, prompt, model=None):
    # Each invocation gets a new empty cwd and precisely one private snapshot.
    # No resume, global memories, persona from other projects, or enabled connectors.
    with tempfile.TemporaryDirectory(prefix="ow-frame-") as folder:
        tmp = Path(folder)
        filename = "frame.png" if image.startswith(b"\x89PNG") else "frame.jpg"
        (tmp / filename).write_bytes(image)
        (tmp / "response.json").write_text(json.dumps(SCHEMA), "utf-8")
        cmd = [(shutil.which("codex") or "codex"), "exec", "--ephemeral", "--ignore-user-config",
               "--skip-git-repo-check", "--disable", "memories", "--disable", "shell_tool",
               "--disable", "apps", "--disable", "plugins", "-s", "read-only",
               "-c", "project_doc_max_bytes=0", "-c", 'web_search="disabled"',
               "--output-schema", "response.json", "-o", "answer.json", "--json"]
        if model:
            cmd.extend(["-m", model])
        cmd.extend(["-i", filename, "-"])
        try:
            proc = subprocess.run(cmd, cwd=tmp, input=prompt.encode("utf-8"), capture_output=True,
                                  timeout=150, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        except subprocess.TimeoutExpired as exc:
            if service_busy(exc.stdout, exc.stderr):
                raise RuntimeError(BUSY) from exc
            raise FrameTimeout("看图超时。可以在冻结现场用 see 重看，别重复刚才的动作。") from exc
        if proc.returncode:
            if service_busy(proc.stdout, proc.stderr):
                raise RuntimeError(BUSY)
            raise RuntimeError(f"Codex 看图未完成（退出码 {proc.returncode}）。保持冻结，用 see 重看；持续失败再核对登录状态和连接。")
        thread = None
        usage = None
        for line in proc.stdout.splitlines():
            event = json.loads(line)
            if event.get("type") == "thread.started":
                thread = event["thread_id"]
            if event.get("type") == "turn.completed":
                usage = event.get("usage", {})
            item = event.get("item", {})
            if item and item.get("type") not in ("reasoning", "agent_message"):
                raise RuntimeError("本次看图出现额外工具活动，已丢弃答复。")
        if not thread or usage is None:
            raise RuntimeError("没有收到完整的独立看图回执。")
        value = json.loads((tmp / "answer.json").read_text("utf-8-sig"))
        if (not isinstance(value, dict) or set(value) != set(LIMITS)
                or not all(isinstance(v, str) for v in value.values()) or not value["seen"].strip()):
            raise ValueError("本次看图答复无效，请用 see 重看。")
        return {key: short(value[key], limit) for key, limit in LIMITS.items()}, thread, usage


def commit(path, request, answer):
    state = load_state(path)
    p = state["pending"]
    if not p or p["request"] != request:
        raise ValueError("现场已有更新，只采用最近一次看图的结果。")
    row = {k: p[k] for k in ("step", "stamp", "purpose", "did", "result")}
    location = p.get("location")
    row["location"] = location
    real_view = p.get("view") == "现场"
    source = [path.stem, p["stamp"], p.get("view")]
    root = path.parent
    rows = place_memory.read(root)
    announced = state.get("announced", {})
    if not isinstance(announced, dict):
        announced = {}
    if location:
        if state.get("last_planet") != location["planet"]:
            announced = {}
        state["last_planet"] = location["planet"]
        # Re-arm after moving away from the closest approach on this visit.
        for name, closest in list(announced.items()):
            distance = place_memory.angle(location["point"], closest["point"])
            if distance > closest["distance"] + 12:
                del announced[name]
            else:
                closest["distance"] = min(distance, closest["distance"])
    candidates = place_memory.nearby(rows, location, answer["seen"] if real_view else "")
    fresh = [r for r in candidates if r["name"] not in announced][:1]
    if fresh:
        row["old_place"] = place_memory.excerpt(fresh[0])
        point = fresh[0]["point"]
        announced[fresh[0]["name"]] = dict(point=point, distance=place_memory.angle(location["point"], point))
    state["announced"] = announced
    if not fresh and real_view:
        recent_names = {r.get("old_place", {}).get("地点或主题") for r in state["recent"]}
        topic = next((r for r in rows if len(r["name"]) >= 2 and r["name"] in answer["seen"]
                      and r["name"] not in recent_names and r["name"] not in announced), None)
        if topic:
            row["old_place"] = place_memory.excerpt(topic)
        else:
            import field_guide
            entries = field_guide.load_entries(root/"field-guide"/"entries.json")
            named = [e for e in entries if len(e["name"]) >= 2 and e["name"] in answer["seen"]
                     and e["name"] not in recent_names and e["name"] not in announced and e.get("cue")]
            if named:
                card = max(named, key=lambda entry: len(entry["name"]))
                row["old_place"] = {"地点或主题": card["name"], "我记得": [card["cue"]]}
    if "old_place" not in row and state["recent"] and state["recent"][-1]["stamp"] == p["stamp"]:
        if "old_place" in state["recent"][-1]:
            row["old_place"] = state["recent"][-1]["old_place"]
    if real_view:
        cues = [word.strip() for word in answer.get("features", "").split("、")
                if len(word.strip()) >= 2 and word.strip() in answer["seen"]]
        place_memory.record(root, source, answer.get("subject", "").strip(), answer.get("learned", "").strip(),
                            location if answer.get("at_place") == "是" else None, cues)
    row.update(outcome=short(answer["seen"], 180), next=answer["next"])
    movement = movement_text(state, p)
    remember_step(state, row)
    if answer["memory"]:
        state["memory"] = answer["memory"]
    state["pending"] = None
    recording_notes.store_note(path, state)
    report = {"ok": True, "步": row["step"], "刚才做了": row["did"], "现场": answer["seen"],
              "我的打算": row["next"], "反馈": row["result"]}
    if row.get("old_place"):
        report["想起的旧见闻，位置还要对实景"] = row["old_place"]
    if movement:
        report["实际移动"] = movement
    for key in ("total_dsp_sec", "picture_verified"):
        if key in row["result"]:
            report[key] = row["result"][key]
    if state.get("views"):
        report["本拍可细看"] = list(state["views"])
    return report


def finish(root, take, state, image):
    if not image:
        raise ValueError("没有取得这一拍的新图。游戏动作不要重做，用 see 重新看冻结画面。")
    group = recording_notes.take_group(take)
    notes = recording_notes.read_notes(root / (group + "-现场随记.json"))
    pending = state["pending"]
    previous = state["recent"][-1] if state["recent"] else {}
    recalled = [previous["old_place"]] if previous.get("old_place") else []
    rows = place_memory.read(root)
    for row in place_memory.nearby(rows, pending.get("location"))[:1]:
        if row["name"] not in state.get("announced", {}):
            recalled.append(place_memory.excerpt(row))
    if pending["focus"]:
        matched = place_memory.search(rows, pending["focus"].split())
        for row in matched[:2]:
            item = place_memory.excerpt(row)
            if item not in recalled:
                recalled.append(item)
    prompt = make_prompt(state, PERSONA.read_text("utf-8-sig"), cue_card(root), notes, recalled)
    model = os.environ.get("OW_ACTOR_MODEL")
    try:
        answer, _, _ = infer(image, prompt, model)
    except FrameTimeout:
        # Retry only this observation. A newer look may have superseded it meanwhile.
        current = load_state(state_path(root, take)).get("pending")
        if not current or current["request"] != state["pending"]["request"]:
            raise ValueError("已有更新的看图请求。")
        answer, _, _ = infer(image, prompt, model)
    with capture_pause.file_lock(root / "checkpoints" / "action.lock", 5):
        return commit(state_path(root, take), state["pending"]["request"], answer)
