"""从已解析的业务表生成「失落的连接」配置条目，输出到标准输出。

用法：python tools/export-missing-link-event.py 已解析业务表目录
来源：2026-11-30 雷电 2.8.1 快照。故事活动 200020 对应作品 0290。
活动选择页使用原生大 Logo 的 532×294 Sprite。独立 BOSS 表不参与关卡计数。
"""
import argparse
import json
from collections import Counter
from pathlib import Path


def generate(directory):
    def table(name):
        return json.loads((directory / f"{name}.json").read_text(encoding="utf-8-sig"))

    events = [row for row in table("m_story_event") if row[0] == 200020]
    if len(events) != 1 or events[0][2] != 290:
        raise ValueError("未找到本期活动与作品 0290 的唯一对应记录。")

    return generate_entry(table("m_scenario_stage"), 290, 2, "Mobile Suit Gundam Side Story: Missing Link")


def generate_entry(stage_rows, series, config_id, work):
    counts = Counter()
    groups = {(1, 0): "normalCount", (7, 0): "sideStories",
              (2, 0): "hardCount", (2, 1): "specialHardCount"}
    stages = [row for row in stage_rows if row[1] == series]
    if len({row[0] for row in stages}) != len(stages):
        raise ValueError("作品关卡编号重复。")
    for row in stages:
        # 2.8.1 的第 4 列区分难度，第 15 列区分特殊关。
        category = groups.get((row[3], row[14]))
        if category is None:
            raise ValueError(f"关卡 {row[0]} 的类型需要核对。")
        counts[category] += 1
    if not counts["normalCount"] or not counts["hardCount"]:
        raise ValueError("本期普通或困难关卡缺失。")
    return {"id": config_id, "work": work,
            **{field: counts[field] for field in groups.values()},
            "screenshot": f"logo_l_series_{series:04d}"}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path, help="含 m_story_event.json 和 m_scenario_stage.json 的目录")
    print(json.dumps(generate(parser.parse_args().directory), ensure_ascii=False, indent=4))
