"""从角色委托表和详情卡立绘索引生成强化委托配置。依赖 openpyxl、Pillow、numpy、opencv-python。"""
import argparse
import base64
import json
import re
from pathlib import Path

import cv2
import numpy as np
from openpyxl import load_workbook
from PIL import Image


# 这两个局部已用详情卡回放核对。坐标对应原生 Sprite，保留能在卡片里看到的衣领和面部。
VISIBLE_PATCHES = {
    "cc_g0800c02700_02_01": (1095, 506),
    "cc_g1750c03401_02_01": (264, 191),
}


def portrait_patch(path):
    # 在上半身内取前景不透明、边缘清晰的局部，避开透明背景和详情卡底边。
    rgba = np.asarray(Image.open(path).convert("RGBA"))
    gray = cv2.cvtColor(rgba, cv2.COLOR_RGBA2GRAY)
    if path.stem in VISIBLE_PATCHES:
        x, y = VISIBLE_PATCHES[path.stem]
        alpha = rgba[y:y+128, x:x+128, 3]
        if alpha.shape != (128, 128) or alpha.min() < 250:
            raise ValueError(f"需重新核对详情卡立绘取样区域: {path.name}")
        patch = gray[y:y+128, x:x+128]
    else:
        patch = strongest_patch(rgba, gray, path)
    small = cv2.resize(patch, (48, 48), interpolation=cv2.INTER_AREA)
    return base64.b64encode(cv2.imencode(".png", small)[1]).decode("ascii")


def strongest_patch(rgba, gray, path):
    best = None
    for y in range(0, min(len(gray) // 2, len(gray) - 128), 16):
        for x in range(0, gray.shape[1] - 128, 16):
            if rgba[y:y+128, x:x+128, 3].min() < 250:
                continue
            patch = gray[y:y+128, x:x+128]
            gx = cv2.Sobel(patch, cv2.CV_32F, 1, 0)
            gy = cv2.Sobel(patch, cv2.CV_32F, 0, 1)
            quality = np.mean(np.abs(gx)) * np.mean(np.abs(gy))
            if best is None or quality > best[0]:
                best = (quality, patch)
    if best is None:
        raise ValueError(f"缺少足够大的立绘前景: {path.name}")
    return best[1]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for arg in ("workbook", "image_index", "output"):
        parser.add_argument(arg, type=Path)
    args = parser.parse_args()
    index_path = args.image_index
    if index_path.suffix.lower() == ".csv":
        # 兼容旧调用参数，实际立绘始终采用委托索引。
        index_path = args.output.with_name("character_request_index.json")
        if not index_path.is_file():
            index_path = Path(__file__).resolve().parents[1] / "resources/common/data/character_request_index.json"
    common = index_path.parent.parent
    index = json.loads(index_path.read_text(encoding="utf8"))
    portraits = {role_id: common / role["Portrait"].removeprefix("resources/")
                 for role_id, role in index["Roles"].items()}
    book = load_workbook(args.workbook, read_only=True, data_only=True)
    roles = {}
    for row in book["角色委托"].iter_rows(min_row=5, values_only=True):
        name, _, title, _, kind, amount = row[:6]
        match = re.fullmatch(r"强化部队([0-9]+)", str(title))
        if not match or kind != "强化指定系列单位":
            continue
        role_id = str(row[12])
        if role_id not in roles:
            roles[role_id] = dict(Id=role_id, Name=name, Portrait=portrait_patch(portraits[role_id]), Requests={})
        offers = roles[role_id]["Requests"]
        number = match[1]
        if number in offers or not 1 <= amount <= 5:
            raise ValueError(f"委托数据有歧义: {name} {title}")
        offers[number] = dict(Id=str(row[11]), Series=row[9], Amount=amount)
    book.close()
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(list(roles.values()), ensure_ascii=False, indent=2) + "\n", encoding="utf8")


if __name__ == "__main__":
    main()
