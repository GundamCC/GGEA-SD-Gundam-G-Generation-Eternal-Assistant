"""从同版 study 主数据和 OCTO 完整立绘导出开发目标单位信息左栏的辨识区域。"""
import argparse
import io
import json
from pathlib import Path
import zipfile

from PIL import Image


def export(snapshot, data):
    ids = {"1330001700", "1370001300", "1330001800", "1300002200",
           "1300003600", "1230001200", "1210001300", "1150000500"}
    units = json.loads((snapshot / "已解析主数据/业务表/m_unit.json").read_bytes())
    # m_unit 的单位美术键和路线图棋子键可不同，例如变形机体的棋子以 50 结尾。
    keys = {str(row[0]): "ub_" + row[3] for row in units if str(row[0]) in ids}
    if keys.keys() != ids:
        raise ValueError("核对机体缺少主数据")
    art = snapshot / "OCTO美术/机体/单位动作立绘"
    atlas = data / "development_detail_art.zip"
    with zipfile.ZipFile(atlas.with_suffix(".tmp"), "w") as output:
        for unit, key in sorted(keys.items()):
            for path in sorted(art.rglob(key + ".png")):
                with Image.open(path) as source:
                    if source.size != (1024, 1024):
                        continue
                    # 保留画布坐标，避开详情标题、底部文字和属性按钮。界面基准下以四分之一尺寸比较。
                    patch = source.convert("RGBA").crop((160, 280, 800, 552)).resize((172, 73), Image.Resampling.LANCZOS)
                    encoded = io.BytesIO()
                    patch.save(encoded, format="WEBP", quality=94, method=4)
                    output.writestr(zipfile.ZipInfo(unit + ".webp"), encoded.getvalue())
                    break
            else:
                raise ValueError(f"缺少完整立绘 {unit} {key}")
    atlas.with_suffix(".tmp").replace(atlas)
    print(f"{len(ids)} units, {atlas.stat().st_size:,} bytes")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("snapshot", type=Path)
    export(parser.parse_args().snapshot, Path(__file__).resolve().parents[1] / "resources/common/data")
