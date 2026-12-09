"""Draw only measured footprints and the player's own markers."""
import base64
import json
import math
import os
from pathlib import Path
import re
import tempfile

from PIL import Image, ImageDraw, ImageFont
from capture_pause import file_lock


def pins_for(folder, data, operation, name=""):
    if not re.fullmatch(r"[0-9A-F]{64}", data["planet"]):
        raise ValueError("无法确认图钉所属的星球。")
    folder.mkdir(parents=True, exist_ok=True)
    path = folder / (data["planet"] + ".json")
    with file_lock(path.with_suffix(".lock"), 3):
        pins = json.loads(path.read_text(encoding="utf-8")) if path.exists() else {}
        if operation == "list":
            return pins
        name = name.strip()
        if not 1 <= len(name) <= 32 or not name.isprintable():
            raise ValueError("图钉名称须为 1 至 32 个可显示字符。")
        if operation == "add":
            if name in pins:
                raise ValueError("这个名字已有图钉。")
            pins[name] = data["player"]
        elif operation == "remove" and name in pins:
            del pins[name]
        else:
            raise ValueError("没有找到这个图钉。")
        tmp = path.with_suffix(".tmp")
        tmp.write_text(json.dumps(pins, ensure_ascii=False), encoding="utf-8")
        os.replace(tmp, path)
        return pins


def render(data, pins, output, sample=False, memories=None):
    raw = base64.b64decode(data["footprint"], validate=True)
    if len(raw) != 8100:
        raise ValueError("足迹图大小有误。")
    image = Image.new("RGB", (1060, 658), "#101a21")
    draw = ImageDraw.Draw(image)
    def font(size):
        return ImageFont.truetype("msyh.ttc", size)
    title, body, label = font(30), font(17), font(15)
    left, top, w, h = 70, 115, 936, 468
    def xy(lat, lon):
        return left + ((lon+180) % 360)*w/360, top + (90-lat)*h/180
    draw.text((left, 17), "星球足迹" + ("  ·  合成样图" if sample else ""), fill="#f2f6ee", font=title)
    lat, lon = data["player"]
    yaw = data.get("yaw")
    heading = "朝向未定" if yaw is None else f"朝向 {('N','NE','E','SE','S','SW','W','NW')[int((yaw+22.5)//45)%8]} {yaw%360:.0f}°"
    draw.text((left, 67), f"{abs(lat):.1f}°{'N' if lat>=0 else 'S'}    {abs(lon):.1f}°{'E' if lon>=0 else 'W'}    {heading}", font=body, fill="#b7cbd1")
    draw.rectangle((left,top,left+w,top+h), fill="#172831")
    for deg in range(-180,181,30):
        x = left+(deg+180)*w/360
        draw.line((x,top,x,top+h), fill="#354951")
        if deg%60 == 0:
            draw.text((x,top-22), f"{abs(deg)}°"+("W" if deg<0 else "E" if deg>0 else ""),font=label,anchor="mt",fill="#b7cbd1")
    for deg in range(-90,91,30):
        y = top+(90-deg)*h/180
        draw.line((left,y,left+w,y), fill="#47616b" if deg == 0 else "#354951")
        draw.text((left-9,y), f"{abs(deg)}°"+("S" if deg<0 else "N" if deg>0 else ""),font=label,anchor="rm",fill="#b7cbd1")
    for i, byte in enumerate(raw):
        if not byte:
            continue
        for b in range(8):
            if byte & (1<<b):
                row,col = divmod(i*8+b,360)
                x,y = left+col*w/360,top+row*h/180
                draw.rectangle((x,y,x+w/360,y+h/180), fill="#62ca91")
    markers = [(name, ll, "#e8abed") for name, ll in pins.items()]
    for name, ll in (memories or {}).items():
        markers = [mark for mark in markers if not (mark[0] == name and tuple(mark[1]) == tuple(ll))]
        markers.append((name, ll, "#ffd38c"))
    for name, ll, color in markers:
        x,y = xy(*ll)
        draw.polygon([(x,y+5),(x-5,y),(x,y-5),(x+5,y)], fill=color)
        right = x < left+w/2
        draw.text((x+(9 if right else -9), min(top+h-12,max(top+12,y))), name, anchor="lm" if right else "rm",font=label,
                  fill=color,stroke_width=2,stroke_fill="#172831")
    if data.get("ship") is not None:
        x,y = xy(*data["ship"])
        draw.rectangle((x-6,y-6,x+6,y+6),outline="#8dd8ff",width=3)
    x,y = xy(lat,lon)
    if yaw is None:
        draw.ellipse((x-5,y-5,x+5,y+5), fill="#ffd37a")
    else:
        a=math.radians(yaw)
        points=[(x+f*math.sin(a)+r*math.cos(a),y-f*math.cos(a)+r*math.sin(a)) for f,r in [(12,0),(-7,7),(-4,0),(-7,-7)]]
        draw.polygon(points,fill="#ffd37a",outline="#463726")
    for x,color,name in [(70,"#62ca91","已走过"),(225,"#ffd37a","我的朝向"),(400,"#8dd8ff","飞船"),(535,"#e8abed","个人图钉")]:
        if name == "飞船":
            draw.rectangle((x,616,x+12,628),outline=color,width=3)
        elif name == "我的朝向":
            draw.polygon([(x+13,614),(x+9,629),(x+6,623),(x,620)],fill=color)
        elif name == "个人图钉":
            draw.polygon([(x+6,615),(x+13,622),(x+6,629),(x,622)],fill=color)
        else:
            draw.rectangle((x,616,x+12,628),fill=color)
        draw.text((x+20,609),name,font=body,fill="#e7efec")
    if memories:
        draw.text((678,610),"◆ 地点见闻",font=label,fill="#ffd38c")
    draw.text((1006,610),"暗色区域尚无足迹",anchor="rt",font=label,fill="#b7cbd1")
    output=Path(output)
    output.parent.mkdir(parents=True,exist_ok=True)
    with tempfile.NamedTemporaryFile(dir=output.parent,suffix=".png",delete=False) as f:
        tmp=Path(f.name)
    try:
        image.save(tmp)
        os.replace(tmp,output)
    finally:
        tmp.unlink(missing_ok=True)
