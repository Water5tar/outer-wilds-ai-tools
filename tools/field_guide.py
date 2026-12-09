"""Visual field guide builder for Outer Wilds people, items, devices, and landmarks."""

from __future__ import annotations

import argparse
import json
import math
from pathlib import Path
import re
import subprocess
import sys
from typing import Any

from PIL import Image, ImageDraw, ImageFont, ImageOps

ROOT = Path(__file__).resolve().parent
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))
GUIDE_DIR = ROOT / "field-guide"
ENTRIES_PATH = GUIDE_DIR / "entries.json"
IMAGES_DIR = GUIDE_DIR / "images"
DEFAULT_OUT = ROOT / "visual-field-guide.jpg"
DEFAULT_FONT = r"C:\Windows\Fonts\msyh.ttc"
RESAMPLE = getattr(Image, "Resampling", Image).LANCZOS
DEFAULT_FFMPEG = "ffmpeg"

CARD_W = 384
IMG_H = 216
INFO_H = 104
CARD_H = IMG_H + INFO_H
COLS = 3
MAX_PER_PAGE = 12
GAP = 16
MARGIN = 20
HEADER_H = 52


def badge_style(kind: str, status: str) -> tuple[str, str]:
    """Return (label_text, hex_fill_color) for category + status badge."""
    k = kind.strip()
    s = status.strip()
    if k == "人物":
        if "已聊" in s or "完成" in s or "已排除" in s:
            return f"人物·{s}" if s else "人物·已聊完", "#c93b3b"
        if "进行" in s or "待" in s:
            return f"人物·{s}" if s else "人物·进行中", "#d97724"
        return f"人物·{s}" if s else "人物", "#b58922"
    if k in ("物品", "装置"):
        return f"{k}·{s}" if s else k, "#1f9ea3"
    if k == "地标":
        return f"地标·{s}" if s else "地标", "#2f6ec9"
    return f"{k}·{s}" if s else k, "#5a6578"


def load_font(size: int) -> ImageFont.ImageFont:
    for candidate in (DEFAULT_FONT, r"C:\Windows\Fonts\simhei.ttf"):
        if Path(candidate).exists():
            try:
                return ImageFont.truetype(candidate, size=size)
            except OSError:
                pass
    return ImageFont.load_default()


def text_width(draw: ImageDraw.ImageDraw, text: str, font: ImageFont.ImageFont) -> int:
    if hasattr(draw, "textbbox"):
        box = draw.textbbox((0, 0), text, font=font)
        return int(box[2] - box[0])
    w, _ = draw.textsize(text, font=font)
    return int(w)


def wrap_lines(
    draw: ImageDraw.ImageDraw, text: str, font: ImageFont.ImageFont, max_width: int, max_lines: int = 2
) -> list[str]:
    clean = " ".join(text.split())
    if not clean:
        return []
    lines: list[str] = []
    cur = ""
    for idx, ch in enumerate(clean):
        trial = cur + ch
        if text_width(draw, trial, font) <= max_width:
            cur = trial
            continue
        lines.append(cur)
        cur = ch
        if len(lines) == max_lines - 1:
            rem = clean[idx:]
            while rem and text_width(draw, rem + "…", font) > max_width:
                rem = rem[:-1]
            if len(rem) < len(clean[idx:]):
                rem = rem + "…"
            lines.append(rem)
            cur = ""
            break
    if cur and len(lines) < max_lines:
        lines.append(cur)
    return lines


def safe_slug(name: str) -> str:
    cleaned = re.sub(r'[\\/:*?"<>|\s]+', "_", name.strip()).strip("_")
    return cleaned or "entry"


def load_entries(path=None) -> list[dict[str, Any]]:
    path = ENTRIES_PATH if path is None else path
    if not path.exists():
        return []
    data = json.loads(path.read_text(encoding="utf-8-sig"))
    return data if isinstance(data, list) else []


def recall_cards(words: list[str], entries: list[dict[str, Any]]) -> list[dict[str, Any]]:
    terms = list(dict.fromkeys(word.strip().casefold() for word in words if word.strip()))
    matches = []
    for index, entry in enumerate(entries):
        name = entry["name"].casefold()
        earlier = entry.get("earlier_cues", [])
        details = " ".join((name, entry.get("cue", ""), entry.get("status", ""), *earlier)).casefold()
        hits = [word for word in terms if word in details]
        if hits:
            score = (len(hits), sum(word in name for word in hits), name in hits)
            card = {key: entry.get(key, "") for key in ("name", "status", "cue")}
            card.update(page=index // MAX_PER_PAGE + 1, image=str(GUIDE_DIR / entry["image"]), matched=hits)
            if earlier:
                notes = sorted(reversed(earlier), key=lambda note: sum(word in note.casefold() for word in terms), reverse=True)
                card["earlier_cues"] = notes[:2]
            matches.append((score, card))
    matches.sort(key=lambda match: match[0], reverse=True)
    return [card for _, card in matches[:3]]


def save_entries(entries: list[dict[str, Any]]) -> None:
    GUIDE_DIR.mkdir(parents=True, exist_ok=True)
    ENTRIES_PATH.write_text(json.dumps(entries, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


def page_path(base_out: Path, page_idx: int) -> Path:
    if page_idx == 0:
        return base_out
    return base_out.with_name(f"{base_out.stem}-p{page_idx + 1}{base_out.suffix}")


def render_collage(entries: list[dict[str, Any]], output_path: Path) -> list[Path]:
    if not entries:
        raise ValueError("Field guide has no entries to render.")

    font_header = load_font(24)
    font_title = load_font(22)
    font_cue = load_font(16)
    font_badge = load_font(15)

    total_pages = max(1, math.ceil(len(entries) / MAX_PER_PAGE))
    written: list[Path] = []

    for page_idx in range(total_pages):
        chunk = entries[page_idx * MAX_PER_PAGE : (page_idx + 1) * MAX_PER_PAGE]
        rows = math.ceil(len(chunk) / COLS)
        canvas_w = MARGIN * 2 + COLS * CARD_W + (COLS - 1) * GAP
        canvas_h = MARGIN + HEADER_H + rows * CARD_H + max(0, rows - 1) * GAP + MARGIN

        canvas = Image.new("RGB", (canvas_w, canvas_h), "#10141c")
        draw = ImageDraw.Draw(canvas)

        header_text = (
            f"星际拓荒 视觉图鉴（共 {len(entries)} 项"
            + (f"，第 {page_idx + 1}/{total_pages} 页" if total_pages > 1 else "")
            + " | 红=已聊完  橙=进行中  青=物品装置  蓝=地标）"
        )
        draw.text((MARGIN, MARGIN + 4), header_text, fill="#eef3fa", font=font_header)

        for idx, item in enumerate(chunk):
            r = idx // COLS
            c = idx % COLS
            x0 = MARGIN + c * (CARD_W + GAP)
            y0 = MARGIN + HEADER_H + r * (CARD_H + GAP)

            draw.rounded_rectangle(
                (x0, y0, x0 + CARD_W, y0 + CARD_H),
                radius=10,
                fill="#19202c",
                outline="#2e394d",
                width=2,
            )

            img_rel = item.get("image", "")
            img_file = GUIDE_DIR / img_rel if img_rel else None
            if img_file and img_file.exists():
                with Image.open(img_file) as im:
                    thumb = ImageOps.fit(im.convert("RGB"), (CARD_W, IMG_H), method=RESAMPLE)
                canvas.paste(thumb, (x0, y0))
            else:
                draw.rectangle((x0, y0, x0 + CARD_W, y0 + IMG_H), fill="#242b38")

            badge_text, badge_color = badge_style(
                str(item.get("kind", "地标")), str(item.get("status", ""))
            )
            bw = text_width(draw, badge_text, font_badge) + 18
            draw.rounded_rectangle(
                (x0 + 8, y0 + 8, x0 + 8 + bw, y0 + 34),
                radius=6,
                fill=badge_color,
            )
            draw.text((x0 + 17, y0 + 11), badge_text, fill="#ffffff", font=font_badge)

            name_text = str(item.get("name", ""))
            cue_text = str(item.get("cue", ""))
            draw.text((x0 + 12, y0 + IMG_H + 10), name_text, fill="#ffffff", font=font_title)
            cue_lines = wrap_lines(draw, cue_text, font_cue, CARD_W - 24, max_lines=2)
            for li, line in enumerate(cue_lines):
                draw.text(
                    (x0 + 12, y0 + IMG_H + 44 + li * 23),
                    line,
                    fill="#c3cfdf",
                    font=font_cue,
                )

        out = page_path(output_path, page_idx)
        out.parent.mkdir(parents=True, exist_ok=True)
        canvas.save(out, quality=92)
        written.append(out)

    return written


def add_entry(
    image_path: Path,
    name: str,
    kind: str,
    status: str,
    cue: str,
    output_path: Path,
) -> dict[str, Any]:
    if not image_path.exists():
        raise FileNotFoundError(f"Source image not found: {image_path}")

    IMAGES_DIR.mkdir(parents=True, exist_ok=True)
    entries = load_entries()
    slug = safe_slug(name)
    dest_rel = Path("images") / f"{slug}.jpg"
    dest_abs = GUIDE_DIR / dest_rel

    with Image.open(image_path) as im:
        thumb = ImageOps.fit(im.convert("RGB"), (CARD_W, IMG_H), method=RESAMPLE)
        thumb.save(dest_abs, quality=92)

    record = {
        "name": name.strip(),
        "kind": kind.strip(),
        "status": status.strip(),
        "cue": cue.strip(),
        "image": dest_rel.as_posix(),
    }

    replaced = False
    for i, existing in enumerate(entries):
        if existing.get("name") == record["name"]:
            previous = dict.fromkeys([*existing.get("earlier_cues", []), existing.get("cue", "")])
            history = [note for note in previous if note and note != record["cue"]]
            if history:
                record["earlier_cues"] = history
            entries[i] = record
            replaced = True
            break
    if not replaced:
        entries.append(record)

    save_entries(entries)
    pages = render_collage(entries, output_path)
    return {
        "action": "updated" if replaced else "added",
        "name": record["name"],
        "total_entries": len(entries),
        "pages": [str(p) for p in pages],
    }


def extract_video_frame(video_path: Path, sec: float, ffmpeg: str, out_jpg: Path) -> None:
    if not video_path.exists():
        raise FileNotFoundError(f"Video not found: {video_path}")
    cmd = [
        ffmpeg,
        "-nostdin",
        "-y",
        "-v",
        "error",
        "-ss",
        f"{max(0.0, sec):.3f}",
        "-i",
        str(video_path),
        "-frames:v",
        "1",
        "-q:v",
        "2",
        str(out_jpg),
    ]
    subprocess.run(cmd, check=True, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))


def main() -> int:
    for stream in (sys.stdout, sys.stderr):
        if hasattr(stream, "reconfigure"):
            try:
                stream.reconfigure(encoding="utf-8", errors="replace")
            except Exception:
                pass

    parser = argparse.ArgumentParser(description="Manage and render visual field guide cards.")
    sub = parser.add_subparsers(dest="command", required=True)

    p_add = sub.add_parser("add", help="Add or update an entry from an image file.")
    p_add.add_argument("--image", type=Path, required=True)
    p_add.add_argument("--name", required=True)
    p_add.add_argument("--kind", required=True, choices=("人物", "物品", "装置", "地标"))
    p_add.add_argument("--status", default="")
    p_add.add_argument("--cue", required=True)
    p_add.add_argument("--output", type=Path, default=DEFAULT_OUT)

    p_frame = sub.add_parser("add-frame", help="Extract a frame from a video and add/update entry.")
    p_frame.add_argument("--video", type=Path, required=True)
    p_frame.add_argument("--sec", type=float, required=True)
    p_frame.add_argument("--name", required=True)
    p_frame.add_argument("--kind", required=True, choices=("人物", "物品", "装置", "地标"))
    p_frame.add_argument("--status", default="")
    p_frame.add_argument("--cue", required=True)
    p_frame.add_argument("--ffmpeg", default=DEFAULT_FFMPEG)
    p_frame.add_argument("--output", type=Path, default=DEFAULT_OUT)

    p_list = sub.add_parser("list", help="List all entries as JSON.")
    p_list.add_argument("--output", type=Path, default=DEFAULT_OUT)
    sub.add_parser("places", help="翻自己的地点见闻：到过哪里、在那里记下了什么，以及其他已收集的信息。")

    p_recall = sub.add_parser("recall", help="Find earlier observations by a visible detail or a remembered name.")
    p_recall.add_argument("words", nargs="+")

    p_render = sub.add_parser("render", help="Re-render visual field guide collage.")
    p_render.add_argument("--output", type=Path, default=DEFAULT_OUT)

    args = parser.parse_args()
    if args.command == "add":
        res = add_entry(args.image, args.name, args.kind, args.status, args.cue, args.output)
        print(json.dumps(res, ensure_ascii=False))
        return 0
    if args.command == "add-frame":
        IMAGES_DIR.mkdir(parents=True, exist_ok=True)
        tmp_jpg = IMAGES_DIR / f"_tmp_{safe_slug(args.name)}.jpg"
        try:
            extract_video_frame(args.video, args.sec, args.ffmpeg, tmp_jpg)
            res = add_entry(tmp_jpg, args.name, args.kind, args.status, args.cue, args.output)
        finally:
            if tmp_jpg.exists():
                tmp_jpg.unlink()
        print(json.dumps(res, ensure_ascii=False))
        return 0
    if args.command == "list":
        print(json.dumps(load_entries(), ensure_ascii=False, indent=2))
        return 0
    if args.command == "places":
        import place_memory
        rows = place_memory.read(ROOT)
        print(json.dumps({
            "有落脚坐标的旧地点": [{"地点": r["name"], "经纬读数（纬度、经度）": r["point"], "见闻": r["facts"]}
                              for r in rows if r.get("point")],
            "其他已记下的信息": [{"主题": r["name"], "见闻": r["facts"]} for r in rows if not r.get("point")],
            "我的图鉴": [{"名字": e["name"], "进展": e.get("status", ""), "记录": e.get("cue", "")}
                      for e in load_entries()],
        }, ensure_ascii=False, indent=2))
        return 0
    if args.command == "recall":
        import place_memory
        records = place_memory.search(place_memory.read(ROOT), args.words)
        print(json.dumps({"candidates": recall_cards(args.words, load_entries()),
                          "地点见闻": [{"地点或主题": row["name"], "我记得": row["facts"]} for row in records],
                          "check": "用旧卡照片和实景核对。有歧义或没命中时，再按可见特征查分集实录。"},
                         ensure_ascii=False, indent=2))
        return 0
    if args.command == "render":
        pages = render_collage(load_entries(), args.output)
        print(json.dumps({"pages": [str(p) for p in pages]}, ensure_ascii=False))
        return 0
    return 1


if __name__ == "__main__":
    raise SystemExit(main())
