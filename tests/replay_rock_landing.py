"""Print measured EP06 landing attempts from the published recordings (JSONL)."""
import json
from pathlib import Path


def attempts(case):
    for log in ("steps.jsonl", "after/blocked-steps.jsonl", "after/steps.jsonl"):
        for line in (case / log).read_text(encoding="utf-8").splitlines():
            row = json.loads(line)
            receipt = row.get("receipt") or {}
            approach = receipt.get("靠近目标") or {}
            if approach.get("移动方式") != "飞船着陆":
                continue
            start = approach["起始距离_米"]
            end = approach.get("离所选点_米")
            pause = row["pause"]
            if isinstance(pause, list):
                elapsed = sum(interval["game_duration_s"] for interval in pause)
            else:
                elapsed = pause["after"]["game_time"] - pause["before"]["game_time"]
            events = row.get("point_events") or []
            yield {
                "日志": log, "命令": row["command_id"], "退出码": row["exit_code"],
                "工具执行成功": receipt["ok"], "导航事件": events[-1]["event"] if events else None,
                "原回执": approach["结果"], "起落架已落稳": approach.get("起落架已落稳"),
                "所选点起距_米": start, "所选点终距_米": end,
                "本次靠近_米": round(start-end, 2) if end is not None else None,
                "停车点终距_米": approach["离停车点_米"], "相对速度_米每秒": approach["相对速度_米每秒"],
                "阻塞物": None, "碰撞记录": None,
                "游戏内秒": round(elapsed, 4), "原声秒": receipt["dsp_dur"],
            }


if __name__ == "__main__":
    case = Path(__file__).resolve().parents[1] / "cases/ep06-rock-landing"
    for attempt in attempts(case):
        print(json.dumps(attempt, ensure_ascii=False))
