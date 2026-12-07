"""比较 study 更新批次，按入口日程生成限时活动与强敌来袭配置。

在 ggea-octo-export 的 Python 环境运行：
  python tools/sync-study-events.py --study H:/Code/GGEA-STUDY
  python tools/sync-study-events.py --study H:/Code/GGEA-STUDY --apply
默认预览最新原始批次，日期取批次日期（JST），只处理该日已开放的期次。
--date 可回放其他日期。两份已解析快照也可用 --old 和 --new 指定。
"""
import argparse
from contextlib import ExitStack
from datetime import date, datetime, time, timedelta, timezone
from functools import lru_cache
import json
import os
from pathlib import Path
import re
import runpy
import shutil
import tempfile

from PIL import Image

TOOLS = Path(__file__).resolve().parent
IMPORT = runpy.run_path(str(TOOLS / "import-fierce-enemy.py"))
story_entry = runpy.run_path(str(TOOLS / "export-missing-link-event.py"))["generate_entry"]
JST = timezone(timedelta(hours=9))
STORY, INVASION = 2, 3


def read_json(path):
    return json.loads(path.read_bytes())


class Snapshot:
    """从新到旧叠加增量目录，未变化的整表继承上次快照。"""
    def __init__(self, layers, decoder):
        self.layers = layers
        self.decoder = decoder

    @lru_cache(maxsize=None)
    def rows(self, name):
        for layer in self.layers:
            for directory in (layer / "业务表", layer):
                path = directory / (name + ".json")
                if path.is_file():
                    return read_json(path)
            folder = layer / "tables" / name
            if folder.is_dir():
                files = list(folder.glob("*.bytes"))
                if len(files) != 1:
                    raise ValueError(f"无法确定当前表版本：{folder}")
                return self.decoder()("业务表", files[0])
        raise ValueError(f"快照缺少 {name}：{self.layers}")

    @lru_cache(maxsize=None)
    def index(self, name):
        rows = self.rows(name)
        result = {row[0]: row for row in rows}
        if len(result) != len(rows):
            raise ValueError(f"{name} 有重复编号")
        return result

    def window(self, schedule):
        row = self.index("m_schedule")[schedule]
        if row[1] > row[2]:
            raise ValueError(f"日程 {schedule} 起止时间无效")
        return tuple(datetime.fromtimestamp(ms / 1000, JST) for ms in row[1:3])


def snapshots(args):
    @lru_cache(maxsize=1)
    def decoder():
        import sys
        sys.path.insert(0, str(args.skill / "scripts"))
        from offer_snapshot import master_decoder
        return master_decoder(args.metadata)

    if args.old or args.new:
        if not (args.old and args.new and args.date):
            raise ValueError("指定快照时请提供 --old、--new 和 --date")
        return Snapshot([args.old], decoder), Snapshot([args.new, args.old], decoder), args.date
    jobs = {}
    for path in (args.study / "更新内容").glob("*/*原始文件/任务.json"):
        job = read_json(path)
        jobs[job["目录"]] = (job, path.parent)
    if not jobs:
        raise ValueError("没有带任务清单的原始更新批次")
    def timestamp(name):
        return re.search(r"(\d{8}-\d{6}-\d+)", name)[1]
    current = max(jobs, key=timestamp)
    day = datetime.strptime(timestamp(current)[:8], "%Y%m%d").date()
    layers = []
    cursor = current
    seen = set()
    while cursor in jobs:
        if cursor in seen:
            raise ValueError("批次来源循环")
        seen.add(cursor)
        job, directory = jobs[cursor]
        layers.append(directory / "主数据")
        cursor = job["上次正式目录"]
    if not cursor.endswith("基线"):
        raise ValueError(f"缺少上次增量批次 {cursor}，可用 --old、--new 指定快照")
    base = args.study / ("分类导出-" + cursor.removesuffix("基线")) / "已解析主数据"
    layers.append(base)
    return Snapshot(layers[1:], decoder), Snapshot(layers, decoder), args.date or day


def groups_at(snapshot, start):
    return [r for r in snapshot.rows("m_invasion_event_stage_group")
            if snapshot.window(r[3])[0] == start]


def detect(old, new, day):
    previous = old.index("m_event")
    prior_units = {r[2] for r in old.rows("m_invasion_event_stage_group")}
    midnight = datetime.combine(day, time(), JST)
    found = []
    for e in new.rows("m_event"):
        if e[1] not in (STORY, INVASION):
            continue
        start, end = new.window(e[4])
        if start >= midnight + timedelta(days=1) or end < midnight:
            continue
        prev = previous.get(e[0])
        prior = old.window(prev[4]) if prev else None
        # 未改动的预载入口仍会在开放日被识别；延期或更换等值日程键不构成复开。
        if prior and prior[0] == start and start.date() != day:
            continue
        if prior and prior[0] != start and start <= prior[1]:
            continue
        result = dict(event=e[0], schedule=e[4], start=start.isoformat(), end=end.isoformat())
        if e[1] == STORY:
            series = new.index("m_story_event")[e[5]][2]
            older = any(r[1] == STORY and r[0] != e[0] and old.window(r[4])[1] < start
                        and old.index("m_story_event")[r[5]][2] == series for r in previous.values())
            reopened = bool(prior and prior[1] < start) or older
            result.update(kind="限时活动", series=series)
        else:
            # 组表没有入口外键。同一时刻有多个入口时不能凭共同的开放时间分配机体。
            peers = [row[0] for row in new.rows("m_event")
                     if row[1] == INVASION and new.window(row[4])[0] == start]
            if len(peers) != 1:
                raise ValueError(f"强敌入口 {peers} 同时开放，无法唯一关联关卡组")
            groups = groups_at(new, start)
            if not groups and prior and prior[1] < start:
                groups = groups_at(old, prior[0])
            reopened = bool(prior and prior[1] < start)
            result.update(kind="强敌来袭", units=[r[2] for r in groups], groups=[r[0] for r in groups])
            if groups and not prev and all(r[2] in prior_units for r in groups):
                reopened = True
        found.append(dict(result, status="复开" if reopened else "新开"))
    return sorted(found, key=lambda r: (r["start"], r["event"]))


def copy_logo(args, resources, series):
    name = f"logo_l_series_{series:04d}.png"
    dest = resources / "templates/logo" / name
    if dest.exists():
        candidates = [dest]
    else:
        candidates = sorted(args.study.glob(f"分类导出-*/OCTO美术/Logo/作品系列LOGO/**/{name}"))
        candidates += sorted(args.study.glob(f"更新内容/*/*开放内容/下载素材/**/Sprite/**/{name}"))
    valid = {}
    for path in candidates:
        with Image.open(path) as im:
            if im.mode == "RGBA" and im.width * 1.01 <= 660 and im.height * 1.01 <= 410:
                valid[(im.size, im.tobytes())] = path
    if len(valid) != 1:
        raise ValueError(f"未确定唯一适合识别区域的大 Logo：{name}")
    if not dest.exists():
        shutil.copyfile(next(iter(valid.values())), dest)


def optional_names(path):
    return read_json(path) if path.is_file() else {}


def prepare(args, stage, new, changes, day):
    limited = stage / "limited_time_event.json"
    prior = read_json(limited)["event"]
    known = {r["screenshot"]: r for r in prior}
    next_id = max((r["id"] for r in prior), default=0) + 1
    if any(c["kind"] == "限时活动" for c in changes):
        entries = []
        # 替换过期作品时仍保留同日并行开放的其他入口。
        effective = max([datetime.combine(day, time(), JST)] +
                        [datetime.fromisoformat(c["start"]) for c in changes])
        for e in sorted((r for r in new.rows("m_event") if r[1] == STORY),
                        key=lambda r: (new.window(r[4])[0], r[0])):
            start, end = new.window(e[4])
            if not start <= effective <= end:
                continue
            series = new.index("m_story_event")[e[5]][2]
            # 分期活动沿用独立横幅和共用海报，按事件入口恢复已核对的识别配置。
            phase = known.get(f"{e[2]}_sc")
            if phase and phase.get("posterLogo"):
                # 同一作品的关卡汇总无法区分前后半，保留逐期核对的数量。
                if phase.get("phase"):
                    entries.append(phase)
                else:
                    entry = story_entry(new.rows("m_scenario_stage"), series, phase["id"], phase["work"])
                    entries.append({**phase, **entry, "screenshot": phase["screenshot"]})
                continue
            key = f"logo_l_series_{series:04d}"
            if any(r["screenshot"] == key for r in entries):
                raise ValueError(f"多个入口使用同一作品 Logo：{key}")
            old = known.get(key)
            names = optional_names(args.skill / "scripts/series_logo_names.json")
            name = args.series_names.get(str(series)) or (old and old["work"]) or names.get(str(series), [None])[0]
            if not name:
                raise ValueError(f"缺少作品英文名，请用 --series-name {series}=英文名")
            entry = story_entry(new.rows("m_scenario_stage"), series, old["id"] if old else next_id, name)
            if old and "specialHardStages" in old:
                if any(entry[k] != old[k] for k in ("hardCount", "specialHardCount")):
                    raise ValueError(f"作品 {series} 的 HARD 数量变化，请复核不可略过的关卡编号")
                entry["specialHardStages"] = old["specialHardStages"]
            next_id += int(old is None)
            copy_logo(args, stage, series)
            entries.append(entry)
        if entries != prior:
            limited.write_text(json.dumps({"event": entries}, ensure_ascii=False, indent=4) + "\n", encoding="utf8")
    units = read_json(stage / "fierce_enemy_assault.json")["fierce_enemy"]
    existing = {r["screenshot"]: r["name_en"] for r in units}
    for change in changes:
        if change["kind"] != "强敌来袭":
            continue
        if not change["units"]:
            raise ValueError(f"入口 {change['event']} 未找到同期开启或可追溯的旧关卡组")
        for unit in change["units"]:
            key = new.index("m_unit")[unit][3]
            filename = f"ub_{key}.webp"
            if filename in existing and (stage / "templates/unit" / filename).is_file():
                continue
            batches = [args.batch] if args.batch else sorted(args.study.glob("更新内容/*/*开放内容"), reverse=True)
            batch = next((p for p in batches if list((p / "机体").glob(f"{unit} */详情.json"))), None)
            if batch is None:
                raise ValueError(f"缺少机体 {unit} 的开放内容，可用 --batch 指定素材批次")
            name = args.unit_names.get(str(unit)) or existing.get(filename) or optional_names(
                args.skill / "scripts/unit_english_names.json").get(str(unit))
            IMPORT["import_unit"](batch, str(unit), name, stage)


def sync(args):
    old, new, day = snapshots(args)
    changes = detect(old, new, day)
    print(json.dumps(changes, ensure_ascii=False, indent=2))
    if not changes:
        return
    resources = args.resources
    catalogs = ["limited_time_event.json", "fierce_enemy_assault.json"]
    with tempfile.TemporaryDirectory() as folder, ExitStack() as locks:
        stage = Path(folder)
        if args.apply:
            for name in catalogs:
                locks.enter_context(IMPORT["catalog_lock"](resources / name))
        for name in catalogs:
            shutil.copyfile(resources / name, stage / name)
        for directory in ("templates/logo", "templates/unit"):
            shutil.copytree(resources / directory, stage / directory)
        prepare(args, stage, new, changes, day)
        # 先完成所有转换和配置验证，再安装素材，最后原子替换各目录文件。中断后可重跑。
        for p in [*sorted((stage / "templates").rglob("*")), *(stage / name for name in catalogs)]:
            if p.is_file():
                dest = resources / p.relative_to(stage)
                content = p.read_bytes()
                if not dest.exists() or dest.read_bytes() != content:
                    print(("写入 " if args.apply else "待写入 ") + str(dest))
                    if args.apply:
                        IMPORT["atomic_write"](dest, content)


def names(values):
    pairs = {}
    for value in values:
        key, sep, name = value.partition("=")
        if not sep or not key.isdecimal() or not name.strip():
            raise ValueError(f"名称格式应为 数字ID=英文名：{value}")
        pairs[key] = name.strip()
    return pairs


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--study", type=Path, default=Path("H:/Code/GGEA-STUDY"))
    parser.add_argument("--old", type=Path)
    parser.add_argument("--new", type=Path)
    parser.add_argument("--date", type=date.fromisoformat, help="JST 开放日 YYYY-MM-DD")
    parser.add_argument("--batch", type=Path, help="指定强敌立绘所在开放内容目录")
    parser.add_argument("--skill", type=Path, default=Path.home() / ".codex/skills/ggea-octo-export")
    parser.add_argument("--metadata", type=Path, default=Path(os.getenv("LOCALAPPDATA", ".")) / "GGEA-STUDY/metadata.local.dat")
    parser.add_argument("--resources", type=Path, default=TOOLS.parent / "resources/common")
    parser.add_argument("--unit-name", action="append", default=[], help="机体ID=英文名")
    parser.add_argument("--series-name", action="append", default=[], help="作品ID=英文名")
    parser.add_argument("--apply", action="store_true", help="将验证好的配置和素材写入资源目录")
    args = parser.parse_args()
    try:
        args.unit_names, args.series_names = names(args.unit_name), names(args.series_name)
        sync(args)
    except (OSError, ValueError, KeyError, ImportError, IndexError) as exc:
        parser.exit(1, f"同步失败：{exc}\n")
