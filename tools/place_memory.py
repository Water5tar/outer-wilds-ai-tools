"""Actor-authored discoveries and the confirmed places where the actor stood."""
import math
import re
import recording_notes


def ledger_path(root):
    return root / "field-guide" / "地点见闻.json"


def read(root):
    path = ledger_path(root)
    return recording_notes.read_object(path) if path.exists() else []


def angle(a, b):
    lat, lon = map(math.radians, a)
    other, meridian = map(math.radians, b)
    half = math.sin((lat-other)/2)**2 + math.cos(lat)*math.cos(other)*math.sin((lon-meridian)/2)**2
    return math.degrees(2*math.asin(math.sqrt(min(1, max(0, half)))))


def marks(rows, planet):
    points = {}
    for row in rows:
        if row.get("planet") == planet and row.get("point"):
            label = row["name"]
            if label in points:
                lat, lon = row["point"]
                label += f" ({lat:.1f}°, {lon:.1f}°)"
            points[label] = row["point"]
    return points


def nearby(rows, location, seen=""):
    if not location:
        return []
    hits = []
    for row in rows:
        if row.get("planet") != location["planet"] or not row.get("point"):
            continue
        distance = angle(location["point"], row["point"])
        clauses = [part for part in re.split(r"[。！？；，、]", seen)
                   if not re.search(r"没看[清见到]|没[有见]|不见|看不[清见到]|听不[清见到]|没听[见清到]", part)]
        cues = [word for word in row.get("cues", []) if any(word in part for part in clauses)]
        if distance <= 7 or (len(cues) >= 2 and distance < 90):
            hits.append((distance, row))
    return [row for _, row in sorted(hits, key=lambda hit: hit[0])]


def excerpt(row):
    facts = row["facts"]
    return {"地点或主题": row["name"], "我记得": list(dict.fromkeys([facts[0], *facts[-2:]]))}


def search(rows, words):
    terms = [w.strip() for w in words if w.strip()]
    matches = []
    for row in rows:
        detail = " ".join([row["name"], *row.get("cues", []), *row["facts"]])
        hits = [w for w in terms if w in detail or row["name"] in w or
                any(len(cue) >= 2 and cue in w for cue in row.get("cues", []))]
        if hits:
            matches.append((sum(row["name"] in w or w in row["name"] for w in hits), len(hits), row))
    return [row for _, _, row in sorted(matches, key=lambda hit: hit[:2], reverse=True)]


def record(root, source, name, fact, location, cues=()):
    # The caller holds the recording action lock. A retry of one observation is idempotent.
    if not name or not fact:
        return
    rows = read(root)
    for row in rows:
        if source in row.get("sources", []):
            return
    planet = location["planet"] if location else None
    candidates = [r for r in rows if r["name"] == name]
    row = next((r for r in candidates if r.get("planet") == planet and
                (not location or angle(location["point"], r["point"]) <= 7)), None)
    if row is None and len(candidates) == 1 and (not planet or not candidates[0].get("planet")):
        row = candidates[0]
    if row is None:
        row = {"name": name, "facts": []}
        rows.append(row)
    if location and not row.get("point"):
        row.update(location)
    if fact not in row["facts"]:
        row["facts"].append(fact)
    if location and cues:
        row["cues"] = list(dict.fromkeys([*row.get("cues", []), *cues]))
    row.setdefault("sources", []).append(source)
    path = ledger_path(root)
    path.parent.mkdir(parents=True, exist_ok=True)
    recording_notes.store_note(path, rows)
