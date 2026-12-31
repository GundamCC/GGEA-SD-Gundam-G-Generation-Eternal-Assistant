"""从同版委托工作簿、已解析主数据及 OCTO 资源生成关系索引、开发起点和原生 PNG。"""
import argparse
import csv
import json
import re
from collections import defaultdict
from functools import lru_cache
from pathlib import Path
from shutil import copyfile

from openpyxl import load_workbook
from PIL import Image


# 这些作品的普通分图也供用户逐台选择开发，保留未被交付委托直接引用的机体图标。
FULL_DEVELOPMENT_SERIES = {"4200"}


def read_table(master, name, folder="业务表"):
    return json.loads((master / folder / (name + ".json")).read_bytes())


def store_json(path, data):
    path.write_text(json.dumps(data, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


def development_layouts(pieces, units):
    # 作品归属与棋子文件名都可能和机体 ID 不同。同一立绘也可能对应多个节点，逐节点保留。
    layouts = defaultdict(lambda: dict(Columns=0, Rows=0, Nodes=[]))
    for _, diagram, row, column, unit, *_ in pieces:
        layout = layouts[diagram]
        layout["Columns"] = max(layout["Columns"], column + 1)
        layout["Rows"] = max(layout["Rows"], row + 1)
        layout["Nodes"].append(dict(UnitId=str(unit), Sprite="ogk_" + units[unit][4], Column=column, Row=row))
    return layouts


def development_list_entry(work, events):
    entry = dict(ListOrder=work[5])
    if not work[4]:
        # 限时作品可能只在活动里提供开发横幅。保留普通列表顺序，运行时仍以当次列表卡片为准。
        ids = {e[0] for e in events if e[2] == work[0] and e[10] and e[11]}
        if len(ids) == 1:
            entry["StoryEventId"] = ids.pop()
    return entry


def collect_delivery_routes(offers, diagrams, pieces, units, memberships):
    # 全部开发预览从根节点开始制造，不扣已有前置机体。价格沿该节点的固定前置链累加。
    delivery_ids = {
        int(o["UnitId"]) for o in offers.values()
        if re.fullmatch(r"交付机体\d+", o["Title"]) or "MinimumLevel" in o
    }
    diagram_by_id = {g[0]: g for g in diagrams}
    node_by_id = {n[0]: n for n in pieces}
    delivery_routes = {}
    for node in pieces:
        unit = node[4]
        diagram = diagram_by_id[node[1]]
        if unit not in delivery_ids or diagram[7] or str(diagram[1]) not in memberships[units[unit][22]]:
            continue
        cost = 0
        seen = set()
        step = node
        while step:
            if step[0] in seen or step[1] != diagram[0]:
                raise ValueError(f"机体 {unit} 的前置节点异常")
            seen.add(step[0])
            cost += units[step[4]][31]
            step = node_by_id[step[7]] if step[7] else None
        route = dict(SeriesId=str(diagram[1]), DiagramId=str(diagram[0]), Tab=diagram[6],
                     TabCount=sum(g[1] == diagram[1] for g in diagrams), Level=node[6], Capital=cost)
        delivery_routes.setdefault(unit, []).append(route)
    return delivery_routes


def collect(workbook, snapshot, resources):
    master = snapshot / "已解析主数据"
    art = snapshot / "OCTO美术"
    book = load_workbook(workbook, read_only=True, data_only=True)
    try:
        rows = list(book["角色委托"].iter_rows(min_row=5, values_only=True))
        refs = {str(r[0]): r for r in book["引用明细"].iter_rows(min_row=5, values_only=True)}
    finally:
        book.close()
    names = {r["id"]: r["value"] for r in read_table(master, "m_series", "文本表")["data"]}
    works = {str(r[0]): names[r[2]] for r in read_table(master, "m_series")}
    memberships = defaultdict(list)
    for key, series, order in sorted(read_table(master, "m_series_set"), key=lambda r: r[2]):
        memberships[key].append(str(series))
    units = {r[0]: r for r in read_table(master, "m_unit")}
    characters = {r[0]: r for r in read_table(master, "m_character")}
    unit_names = {r["id"]: r["value"] for r in read_table(master, "m_unit", "文本表")["data"]}
    # Texture2D 可能是带边距的整张图集。路线识别需要相同资源键的原生 Sprite。
    # 实际执行读取角色要求详情中的半身立绘，绑定主数据角色键与姿态，不按姓名或列表胸像查找。
    sprites = {}
    portrait_bundles = {}
    with (art / "assets.csv").open(encoding="utf-8-sig", newline="") as stream:
        for r in csv.DictReader(stream):
            if r["type"] == "Sprite" and r["name"].startswith(("ogk_", "cc_", "logo_s_series_", "ui_developtree_tabbanner_")) and r["path"].endswith(".png"):
                sprites[r["name"]] = art / r["path"]
                if r["name"].startswith("cc_"):
                    md5 = r["md5"]
                    portrait_bundles[r["name"]] = art / "已解包" / md5[:2] / (md5 + ".bundle")

    @lru_cache(maxsize=None)
    def portrait_origin(key):
        # 导出的 PNG 已去透明边；从同一个 Sprite 读回其在原始画布的位置，纵轴转为自上而下。
        import UnityPy
        UnityPy.config.FALLBACK_UNITY_VERSION = "2022.3.61f1"
        env = UnityPy.load(str(portrait_bundles[key]))
        base = next((o.read() for o in env.objects if o.type.name == "GameObject" and o.peek_name() == "base"), None)
        if base is None:
            raise ValueError(f"缺少委托立绘的 base 图层: {key}")
        transform = base.m_Component[0].component.read()
        if ((transform.m_SizeDelta.x, transform.m_SizeDelta.y) != (2048, 2048)
                or (transform.m_AnchoredPosition.x, transform.m_AnchoredPosition.y) != (0, 0)
                or (transform.m_LocalScale.x, transform.m_LocalScale.y) != (1, 1)
                or (transform.m_Pivot.x, transform.m_Pivot.y) != (0.5, 0.5)):
            raise ValueError(f"需复核委托立绘 base 图层的位置和缩放: {key}")
        for component in base.m_Component:
            layer = component.component.read()
            if getattr(layer, "m_Sprite", None) and layer.m_Sprite.m_PathID:
                sprite = layer.m_Sprite.read()
                break
        else:
            raise ValueError(f"委托立绘 base 图层未绑定 Sprite: {key}")
        if sprite.m_Name != key:
            raise ValueError(f"委托立绘 base 图层绑定了 {sprite.m_Name}，预期为 {key}")
        rect = sprite.m_Rect
        if (rect.width, rect.height, sprite.m_Pivot.x, sprite.m_Pivot.y) != (2048, 2048, 0.5, 0.5):
            raise ValueError(f"需复核委托立绘的画布或枢轴: {key}")
        offset = sprite.m_RD.textureRectOffset
        with Image.open(sprites[key]) as image:
            if image.size != (round(sprite.m_RD.textureRect.width), round(sprite.m_RD.textureRect.height)):
                raise ValueError(f"导出 PNG 与 Sprite 裁边尺寸不一致: {key}")
            return [round(offset.x), round(rect.height - offset.y - image.height)]

    def copy_sprite(key, folder):
        filename = key + ".png"
        target = resources / "templates" / folder / filename
        source = sprites[key]
        with Image.open(source) as image:
            if image.mode != "RGBA":
                raise ValueError(f"素材缺少透明通道: {source}")
            image.verify()
        target.parent.mkdir(parents=True, exist_ok=True)
        if target.exists():
            with Image.open(target) as previous, Image.open(source) as current:
                if previous.size == current.size and previous.convert("RGBA").tobytes() == current.tobytes():
                    return "resources/templates/" + folder + "/" + filename
        copyfile(source, target)
        return "resources/templates/" + folder + "/" + filename

    roles = {}
    offers = {}
    unit_ids = set()
    first_deliveries = defaultdict(list)
    role_works = defaultdict(set)
    for r in rows:
        if str(r[2]).startswith("委托开发"):
            role_works[str(r[12])].add(str(refs[str(r[11])][15]))
    for name, _, title, _, kind, amount, _, unit, level, _, _, offer, role, *_ in rows:
        offer, role = str(offer), str(role)
        ref = refs[offer]
        if str(ref[1]) != role or ref[14] != unit or offer in offers:
            raise ValueError(f"委托 {offer} 的角色或机体引用不一致，或委托 ID 重复")
        if role not in roles:
            character = characters[int(role)]
            sprite = f"cc_{character[2]}_02_01"
            if sprite not in sprites:
                raise ValueError(f"委托角色 {role}（{name}）缺少详情姿态 {sprite}，请核对同季别原生 Sprite。")
            roles[role] = dict(Name=name, SeriesIds=memberships[character[15]],
                               Portrait=copy_sprite(sprite, "base/character_requests/portraits"),
                               PortraitOrigin=portrait_origin(sprite))
        link = dict(RoleId=role, Title=title, Kind=kind, Amount=amount)
        # 目标进度按源表保留。单机交付的依据是条件类型及唯一机体 ID，实际数量由交付窗口确认。
        if kind == "交付机体" and re.fullmatch(r"来自.+的特殊委托[0-9]+", title):
            if not unit or not isinstance(level, int) or level < 1:
                raise ValueError(f"无法核对特殊交付的机体或最低等级: {offer}")
            link["MinimumLevel"] = level
        if ref[15]:
            link["SeriesId"] = str(ref[15])
        if unit:
            unit_ids.add(int(unit))
            link["UnitId"] = str(unit)
            if title == "交付机体1":
                for series in role_works[role]:
                    first_deliveries[series].append(int(unit))
        offers[offer] = link

    diagrams = read_table(master, "m_unit_development_diagram")
    pieces = read_table(master, "m_unit_development_piece")
    layouts = development_layouts(pieces, units)
    materials = defaultdict(dict)
    for unit, item, count in read_table(master, "m_unit_development_material"):
        materials[unit][str(item)] = count
    bases = {}
    story_events = read_table(master, "m_story_event")
    for work in read_table(master, "m_unit_development_series"):
        series = str(work[0])
        # 挑战入口默认第一张普通路线图。按前置节点、额外材料和单位作品核对可直接生产的根。
        diagram = min((g for g in diagrams if g[1] == work[0] and not g[7]), key=lambda g: (g[6], g[0]))
        roots = [n for n in pieces if n[1] == diagram[0] and n[7] == 0]
        credited = [n for n in roots if series in memberships[units[n[4]][22]]]
        if credited:
            roots = credited
        preferred = first_deliveries[series]
        def cost(n):
            unit = n[4]
            return (sum(materials[unit].values()), units[unit][31], n[3], preferred.index(unit) if unit in preferred else len(preferred), n[2], unit)
        node = min(roots, key=cost)
        unit = node[4]
        unit_ids.add(unit)
        pages = sorted((g for g in diagrams if g[1] == work[0]), key=lambda g: g[6])
        if series in FULL_DEVELOPMENT_SERIES:
            unit_ids.update(int(n["UnitId"]) for g in pages if not g[7] for n in layouts[g[0]]["Nodes"])
        bases[series] = dict(Logo=copy_sprite("logo_s_" + work[3], "develop/series"),
                             Diagrams=[dict(Id=str(g[0]), Tab=g[6], Ultimate=g[7],
                                            Banner=copy_sprite(g[2], "develop/tabs"), **layouts[g[0]]) for g in pages],
                             SeriesName=works[series], UnitId=str(unit), UnitName=unit_names[units[unit][6]],
                             DiagramId=str(diagram[0]), NodeId=str(node[0]),
                             Column=node[3], Row=node[2], Capital=units[unit][31], Materials=materials[unit],
                             **development_list_entry(work, story_events))
    delivery_routes = collect_delivery_routes(offers, diagrams, pieces, units, memberships)
    catalog_units = {}
    for unit in sorted(unit_ids):
        row = units[unit]
        # 个别机体的棋子键与立绘键不同，例如高达 00150 和 00100。
        catalog_units[str(unit)] = dict(Name=unit_names[row[6]], SeriesIds=memberships[row[22]],
                                        Roadmap=copy_sprite("ogk_" + row[4], "develop/dev_unit"))
        if unit in delivery_routes:
            catalog_units[str(unit)]["DeliveryRoutes"] = sorted(delivery_routes[unit], key=lambda r: (r["Capital"], r["DiagramId"]))
    if set(offers) != set(refs):
        raise ValueError("两张工作表的委托 ID 集合不一致")
    for offer in offers.values():
        if re.fullmatch(r"委托开发\d+", offer["Title"]):
            series = offer["SeriesId"]
            base = bases[series]
            if base["Materials"] or base["Capital"] <= 0 or series not in catalog_units[base["UnitId"]]["SeriesIds"]:
                raise ValueError(f"委托作品 {series} 缺少仅需 CAPITAL 且能计入进度的起点")
    for entity in [*roles.values(), *catalog_units.values()]:
        if not entity["SeriesIds"] or any(s not in works for s in entity["SeriesIds"]):
            raise ValueError(f"未知作品: {entity}")
    store_json(resources / "data/character_request_index.json",
               dict(Series=works, Roles=roles, Units=catalog_units, Offers=offers))
    store_json(resources / "data/series_development_bases.json", bases)
    print(f"{len(roles)} 人物，{len(catalog_units)} 单位，{len(offers)} 委托，{len(bases)} 个作品起点")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("workbook", type=Path)
    parser.add_argument("snapshot", type=Path)
    parser.add_argument("resources", type=Path, help="GGEA 的 resources/common 目录")
    args = parser.parse_args()
    collect(args.workbook, args.snapshot, args.resources)
