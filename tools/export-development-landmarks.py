"""根据已导出的分图节点，打包普通开发分图中用于相机定位的原生棋子。"""
import argparse
import csv
import io
import json
import zipfile
from pathlib import Path

from PIL import Image


def export(snapshot, data):
    maps = json.loads((data / "series_development_bases.json").read_bytes())
    keys = {node["Sprite"] for work in maps.values() for diagram in work["Diagrams"]
            if not diagram["Ultimate"] for node in diagram["Nodes"]}
    art = snapshot / "OCTO美术"
    with (art / "assets.csv").open(encoding="utf-8-sig", newline="") as stream:
        sprites = {r["name"]: art / r["path"] for r in csv.DictReader(stream)
                   if r["type"] == "Sprite" and r["name"] in keys and r["path"].endswith(".png")}
    if missing := keys - sprites.keys():
        raise ValueError(f"缺少开发棋子 {sorted(missing)}")
    path = data / "development_landmarks.zip"
    with zipfile.ZipFile(path.with_suffix(".tmp"), "w") as atlas:
        for key in sorted(keys):
            # 保留原始裁切范围，识别出的棋子比例还用于换算主数据格距。透明区不参与外观核验。
            with Image.open(sprites[key]) as sprite:
                payload = io.BytesIO()
                sprite.convert("RGBA").save(payload, "WEBP", quality=92, method=4)
            atlas.writestr(zipfile.ZipInfo(key + ".webp"), payload.getvalue())
    path.with_suffix(".tmp").replace(path)
    print(f"{len(keys)} sprites, {path.stat().st_size:,} bytes")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("snapshot", type=Path)
    parser.add_argument("data", type=Path)
    args = parser.parse_args()
    export(args.snapshot, args.data)
