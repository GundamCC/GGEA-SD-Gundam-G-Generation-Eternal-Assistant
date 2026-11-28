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


# 1920×1080 基准下，详情前卡中心来自 InquiryModeAnchor_1 (-404, 24)。
CARD_SCALE = 0.85
SCALE = CARD_SCALE * 0.7
MASK_CENTER = (960 - 404, 540 - 24 - 80 * CARD_SCALE)
MASK_SIZE = ((1132 - 116) * CARD_SCALE, (870 - 160 - 112) * CARD_SCALE)
# 九宫格 UI_Mybase_CharaRequest_List_BG_Mask 四边各有 2 个透明像素（原生 UI 单位）。
MASK_INSET = 2 * CARD_SCALE
PATCH_SIZE = 76


def portrait_patch(path, origin):
    rgba = np.asarray(Image.open(path).convert("RGBA"))
    # 先恢复 Sprite 在中心枢轴画布上的位置，再把角色挂点投影到详情卡。
    tx = MASK_CENTER[0] - 160 * CARD_SCALE + (origin[0] - 1024) * SCALE
    ty = MASK_CENTER[1] + (256 - 80) * CARD_SCALE + (origin[1] - 1024) * SCALE
    # 只取九宫格遮罩完全不透明的内部，避开边界的线性过滤。
    x0, y0 = (int(np.ceil(c - size / 2 + MASK_INSET)) for c, size in zip(MASK_CENTER, MASK_SIZE))
    x1, y1 = (int(np.floor(c + size / 2 - MASK_INSET)) for c, size in zip(MASK_CENTER, MASK_SIZE))
    transform = np.float64([[SCALE, 0, tx - x0], [0, SCALE, ty - y0]])
    visible = cv2.warpAffine(rgba, transform, (x1 - x0, y1 - y0), flags=cv2.INTER_LINEAR)
    gray = cv2.cvtColor(visible, cv2.COLOR_RGBA2GRAY)
    if path.stem in VISIBLE_PATCHES:
        px, py = VISIBLE_PATCHES[path.stem]
        x, y = round(px * SCALE + tx) - x0, round(py * SCALE + ty) - y0
    else:
        x, y = strongest_patch(gray, visible[:, :, 3], path)
    alpha = visible[y:y+PATCH_SIZE, x:x+PATCH_SIZE, 3]
    if min(x, y) < 0 or alpha.shape != (PATCH_SIZE, PATCH_SIZE) or alpha.min() < 250:
        raise ValueError(f"需重新核对详情卡立绘取样区域: {path.name}")
    patch = gray[y:y+PATCH_SIZE, x:x+PATCH_SIZE]
    return dict(Portrait=base64.b64encode(cv2.imencode(".png", patch)[1]).decode("ascii"),
                PortraitX=x0+x, PortraitY=y0+y)


def strongest_patch(gray, alpha, path):
    # 在真实显示尺度上评价纹理。积分图可一次计算所有候选窗口的透明度和边缘强度。
    def sums(values):
        integral = cv2.integral(values, sdepth=cv2.CV_64F)
        n = PATCH_SIZE
        return integral[n:, n:] - integral[n:, :-n] - integral[:-n, n:] + integral[:-n, :-n]

    valid = sums(np.uint8(alpha < 250)) == 0
    if not valid.any():
        raise ValueError(f"遮罩内缺少足够大的立绘前景: {path.name}")
    dx = np.abs(cv2.Sobel(gray, cv2.CV_32F, 1, 0))
    dy = np.abs(cv2.Sobel(gray, cv2.CV_32F, 0, 1))
    y, x = np.unravel_index(np.argmax(np.where(valid, sums(dx) * sums(dy), -1)), valid.shape)
    return int(x), int(y)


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
    book = load_workbook(args.workbook, read_only=True, data_only=True)
    roles = {}
    for row in book["角色委托"].iter_rows(min_row=5, values_only=True):
        name, _, title, _, kind, amount = row[:6]
        match = re.fullmatch(r"强化部队([0-9]+)", str(title))
        if not match or kind != "强化指定系列单位":
            continue
        role_id = str(row[12])
        if role_id not in roles:
            role = index["Roles"][role_id]
            path = common / role["Portrait"].removeprefix("resources/")
            roles[role_id] = dict(Id=role_id, Name=name, **portrait_patch(path, role["PortraitOrigin"]), Requests={})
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
