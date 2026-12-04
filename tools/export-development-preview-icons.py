"""从同版 OCTO 快照提取开发预览左上角的单位头像，供角色委托和开发版预览验证共用。"""
import argparse
import json
from pathlib import Path

from PIL import Image


def export(snapshot: Path, root: Path):
    data = root / "resources/common/data"
    bases = json.loads((data / "series_development_bases.json").read_bytes())
    units = json.loads((data / "character_request_index.json").read_bytes())["Units"]
    output = root / "src/GGEA.Core/Diagnostics/DevelopmentPreviewIcons"
    output.mkdir(parents=True, exist_ok=True)
    for entry in bases.values():
        unit_id = entry["UnitId"]
        stem = Path(units[unit_id]["Roadmap"]).stem.removeprefix("ogk_")
        source = snapshot / "OCTO美术/头像/机体" / f"thum_{stem}.png"
        # Sprite 有时裁掉透明边缘，取同名完整纹理，保留其在游戏头像中的原始坐标。
        with Image.open(source) as sprite:
            trimmed = sprite.size != (128, 128)
        if trimmed:
            full = []
            for candidate in sorted((source.parent / "同名对象").glob("*/" + source.name)):
                with Image.open(candidate) as variant:
                    if variant.size == (128, 128):
                        full.append(candidate)
            if len(full) != 1:
                raise ValueError(f"找不到唯一的完整头像 {source}")
            source = full[0]
        with Image.open(source) as image:
            if image.size != (128, 128):
                raise ValueError(f"须重新核对预览头像尺寸 {source}")
            # 预览按 1.25 倍显示，中央避开左上属性、底部 LV 和边框。
            image.convert("RGBA").crop((32, 28, 108, 88)).save(output / f"{unit_id}.png")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("snapshot", type=Path)
    export(parser.parse_args().snapshot, Path(__file__).resolve().parents[1])
