"""Convert a fresh LandingBench log to shareable JSONL and report game-time results."""
import argparse
from collections import defaultdict
import json
from pathlib import Path
import re
from statistics import median


def vector(text):
    return [float(value) for value in text.strip("()").split(",")]


def field(line, name):
    match = re.search(rf"(?:^| ){name}=(\([^)]*\)|\S+)", line)
    if not match:
        raise ValueError(f"Missing benchmark field {name}")
    return match[1]


def read_trials(path):
    attempts = {}
    for line in path.read_text(encoding="utf-8-sig").splitlines():
        match = re.match(r"^[\d.]+ (aim|engaged|tick|end) ([ABC]) (\d+) (.+)$", line)
        if not match:
            continue
        event, variant, number, details = match.groups()
        key = variant, int(number)
        if event == "aim":
            if key in attempts:
                raise ValueError(f"Duplicate {key}. Use one fresh log per variant.")
            attempts[key] = {
                "variant": variant, "trial": key[1], "level_time_s": float(field(details, "levelTime")),
                "start_m": vector(field(details, "start")), "samples": [],
            }
            continue
        item = attempts[key]
        if event == "engaged":
            item["start_integrity"] = float(field(details, "integrity"))
            item["started_damaged"] = field(details, "damaged") == "True"
            item["selected_m"] = vector(field(details, "target"))
        elif event == "tick":
            tick = re.fullmatch(r"([\d.]+) (\([^)]*\)) ([\d.]+) (\d+) (\d+)", details)
            if not tick:
                raise ValueError(f"Malformed flight sample in {key}")
            item["samples"].append([float(tick[1]), *vector(tick[2]), float(tick[3]), int(tick[4]), int(tick[5])])
        elif event == "end":
            item.update({
                "obstacle": bool(int(field(details, "obstacle"))), "game_s": float(field(details, "t")),
                "phase": int(field(details, "phase")), "reason": int(field(details, "reason")),
                "start_range_m": float(field(details, "initial")), "end_range_m": float(field(details, "mark")),
                "pads_landed": field(details, "pads") == "True", "nongear_contacts": int(field(details, "bad")),
                "gear_contacts": int(field(details, "gearContacts")), "end_integrity": float(field(details, "integrity")),
                "ended_damaged": field(details, "damaged") == "True",
                "planner_steps": int(field(details, "planSteps").split("/")[0]),
                "physics_steps": int(field(details, "planSteps").split("/")[1]),
            })
    if len(attempts) != 6 or len({k[0] for k in attempts}) != 1 or {k[1] for k in attempts} != set(range(1, 7)):
        raise ValueError("Expected three open and three obstacle trials from one game session")
    for item in attempts.values():
        if not item["samples"] or "game_s" not in item or "selected_m" not in item:
            raise ValueError(f"Incomplete evidence for {item['variant']} {item['trial']}")
        yield item


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("logs", nargs="+", type=Path)
    parser.add_argument("--jsonl", type=Path, help="Write sanitized samples to a new file")
    args = parser.parse_args()
    trials = [item for path in args.logs for item in read_trials(path)]
    if len({(item["variant"], item["trial"]) for item in trials}) != len(trials):
        parser.error("Duplicate variant across input logs")
    if args.jsonl:
        with args.jsonl.open("x", encoding="utf-8", newline="\n") as output:
            for item in trials:
                print(json.dumps(item, separators=(",", ":"), allow_nan=False), file=output)
    groups = defaultdict(list)
    for item in trials:
        groups[item["variant"], item["obstacle"]].append(item)
    for (variant, obstacle), group in sorted(groups.items()):
        successes = sum(t["pads_landed"] and t["phase"] == 3 and t["reason"] in (0, 12)
                        and t["gear_contacts"] > 0 and t["nongear_contacts"] == 0
                        and not t["ended_damaged"] for t in group)
        times = [t["game_s"] for t in group]
        print(f"{variant} {'obstacle' if obstacle else 'open'}: {successes}/{len(group)}, "
              f"game seconds {times}, median {median(times):.3f}")


if __name__ == "__main__":
    main()
