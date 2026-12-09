"""Short, actor-authored notes tied to a frozen recording instant."""

import json
import math
import os
from pathlib import Path
import re
import tempfile

import capture_pause
import master_audio


def take_group(take):
    if not re.fullmatch(r'[A-Za-z0-9][A-Za-z0-9-]{0,63}', take):
        raise ValueError('原料名无效。')
    return re.sub(r'-(?:r\d+|cont\d*|resume|c\d+)$', '', take)


def read_object(path):
    return json.loads(path.read_text(encoding='utf-8-sig'))


def read_notes(path):
    rows = read_object(path) if path.exists() else []
    if not isinstance(rows, list) or not all(isinstance(n, dict) and
            {'take','take_sec','text'} <= n.keys() for n in rows):
        raise ValueError('现场随记格式有误，已保留原文件。')
    return rows


def read_steps(log_path):
    if log_path.exists():
        with log_path.open(encoding='utf-8-sig') as file:
            for line in file:
                if line.strip():
                    yield json.loads(line)


def active_seconds(events):
    total = 0.0
    start = None
    for event in events:
        if event.get('action') == 'resume':
            start = float(event['dsp_time'])
        elif event.get('action') == 'freeze' and start is not None:
            total += max(0.0, float(event['dsp_time']) - start)
            start = None
    return round(total, 3)


def take_info(root, take, log_path):
    meta_path = root / (take + '-native.json')
    meta = read_object(meta_path)
    if meta['take'] != take:
        raise ValueError('原料名与录制记录不符。')
    steps = list(read_steps(log_path))
    if any(e.get('pid') != meta['game_pid'] for e in steps):
        raise ValueError('操作回执与原料的游戏进程不符。')
    first = next((e for e in steps if e['action'] == 'resume'), None)
    last = steps[-1] if steps else {}
    closed = (root / (take+'-picture') / 'control' / 'closed').exists()
    stopping = (root / (take+'-native.stop')).exists()
    return dict(take=take, pid=meta['game_pid'], audio_path=meta['audio_path'],
                take_sec=active_seconds(steps), first=first, last=last,
                order=first['ms'] if first else meta_path.stat().st_mtime*1000,
                stopped=closed or stopping, pending=(root / (take+'-picture') / 'pending').exists())


def store_note(path, rows):
    file = tempfile.NamedTemporaryFile(mode='w', encoding='utf-8', dir=path.parent, delete=False)
    temp = Path(file.name)
    try:
        with file:
            json.dump(rows, file, ensure_ascii=False, indent=2)
            file.write('\n')
            file.flush()
            os.fsync(file.fileno())
        temp.replace(path)
    finally:
        temp.unlink(missing_ok=True)


def add_note(root, take, text, log_path):
    path = root / (take_group(take)+'-现场随记.json')
    if not text.strip():
        raise ValueError('请写下当时想留的那句话。')
    with capture_pause.file_lock(root/'checkpoints'/'action.lock', 5):
        rows = read_notes(path)
        default_log = root/(take+'-pause.jsonl')
        if log_path.resolve() == default_log.resolve():
            log_path = next((Path(n['log_path']) for n in reversed(rows) if n['take'] == take and 'log_path' in n), log_path)
        piece = take_info(root, take, log_path)
        end = piece['last']
        if piece['stopped'] or end and (end['action'] != 'freeze' or end['pid'] != piece['pid']
                                        or not end['capture_paused'] or not end['audio_paused']):
            raise ValueError('当前原料已经收录，或这一步还没有冻结回执。不能补记为现场原话。')
        if not end and ((root/(take+'-picture')/'control'/'last-step').exists() or piece['pending']
                        or (log_path.resolve() != default_log.resolve() and default_log.exists())):
            raise ValueError('本条原料已经有过操作，请核对暂停日志。')
        audio = master_audio.request('status', piece['pid'])
        if not audio['recording'] or not audio['path'] or Path(audio['path']) != Path(piece['audio_path']):
            raise ValueError('现在录的不是这份原料。请核对 take。')
        live = capture_pause.request('status', piece['pid'])
        if (live['pid'] != piece['pid'] or not live['capture_paused'] or not live['audio_paused'] or live['time_scale'] != 0
                or not math.isfinite(live['dsp_time'])
                or end and round(live['dsp_time']*48000) != round(end['dsp_time']*48000)):
            raise ValueError('实机与这份原料的冻结时刻对不上。已保留现场。')
        note = dict(take=take, take_sec=piece['take_sec'], dsp_time=live['dsp_time'],
                    picture_id=end.get('picture_id'), text=text)
        if log_path.resolve() != default_log.resolve():
            note['log_path'] = str(log_path.resolve())
        if note not in rows:
            store_note(path, [*rows, note])
        return {'已记下': note}


def recall(root, take, log_path):
    group = take_group(take)
    note_path = root / (group+'-现场随记.json')
    with capture_pause.file_lock(root/'checkpoints'/'action.lock', 5):
        notes = read_notes(note_path)
        pieces = []
        saved_logs = {n['take']:Path(n['log_path']) for n in notes if 'log_path' in n}
        for meta in root.glob(group+'*-native.json'):
            name = meta.name[:-len('-native.json')]
            if not re.fullmatch(r'[A-Za-z0-9][A-Za-z0-9-]{0,63}', name) or take_group(name) != group:
                continue
            log = saved_logs.get(name, root / (name+'-pause.jsonl'))
            if name == take and log_path.resolve() != (root/(name+'-pause.jsonl')).resolve():
                log = log_path
            pieces.append(take_info(root, name, log))
    pieces.sort(key=lambda p: p['order'])
    offsets = {}
    elapsed = 0.
    previous = None
    for piece in pieces:
        first = piece['first']
        if previous is None:
            linked = piece['take'] == group
        else:
            end = previous['last']
            linked = (previous['take'] in offsets and first and end.get('action') == 'freeze'
                      and previous['pid'] == piece['pid'] and round(end['dsp_time']*48000) == round(first['dsp_time']*48000))
        if linked:
            offsets[piece['take']] = elapsed
        elapsed += piece['take_sec']
        previous = piece
    for note in notes:
        if note['take'] in offsets:
            note['segment_sec'] = round(offsets[note['take']]+note['take_sec'], 3)
    progress = []
    for p in pieces:
        last = p['last']
        item = dict(take=p['take'], take_sec=p['take_sec'], 最后回执=last.get('action','尚无动作'),
                    已请求或完成收录=p['stopped'], 有待验画=p['pending'])
        if last:
            item.update(pid=p['pid'], dsp_time=last['dsp_time'], picture_id=last.get('picture_id'))
        if p['take'] in offsets:
            item['segment_sec'] = round(offsets[p['take']]+p['take_sec'], 3)
        progress.append(item)
    report = {'原料进度':progress, '现场随记':notes}
    match = re.fullmatch(r'ep(\d+)-v\d+-([a-z])', group)
    if match:
        prefix = root.parent.parent/'outputs'/f'星际拓荒-EP{match[1]}-{match[2]}'
        report['同名输出已存在'] = [suffix for suffix in ('-台词.jsonl','.ass','.mp4')
                                      if prefix.with_name(prefix.name+suffix).is_file()]
    return report
