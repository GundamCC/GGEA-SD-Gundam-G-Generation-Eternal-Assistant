"""从 study 的一期「开放内容」目录导入强敌机体。依赖 Python 3 和 Pillow。

示例（将路径换成本期目录）：
  python tools/import-fierce-enemy.py "本期开放内容" 1340000200 --name-en "Destiny Impulse Gundam R"
机体可以用 ID 或完整中文名选择。优先使用详情里的英文名，缺失时用 --name-en。
"""
import argparse
from contextlib import contextmanager
from io import BytesIO
import json
import os
from pathlib import Path
import re
import tempfile
from urllib.parse import urlsplit
from urllib.request import url2pathname

from PIL import Image


def find_unit(batch, selector):
    matches = []
    for path in (batch / "机体").glob("*/详情.json"):
        data = json.loads(path.read_bytes())
        if selector in (str(data["ID"]), data["名称"]):
            matches.append(data)
    if len(matches) != 1:
        raise ValueError(f"本期机体匹配到 {len(matches)} 条，请核对批次和机体 ID。")
    return matches[0]


def portrait_path(batch, unit):
    key = unit["资源键"]
    if not re.fullmatch(r"g[0-9]+u[0-9]+", key):
        raise ValueError(f"机体资源键无效：{key}")
    filename = f"ub_{key}.png"
    sprites = (batch / "下载素材/机体/Sprite").resolve()
    # 美术记录指向具体缓存包；批次搬家后按相同包名查找。
    reference = urlsplit(unit.get("美术", {}).get("动作立绘") or "")
    if reference.scheme == "file":
        recorded = Path(url2pathname(reference.path))
        if recorded.name == filename and recorded.parent.parent.name == "Sprite":
            candidate = sprites / recorded.parent.name / filename
            if candidate.is_file():
                return candidate
    candidates = sorted(sprites.rglob(filename))
    if not candidates:
        raise ValueError(f"本期 Sprite 目录缺少 {filename}")
    original = candidates[0].read_bytes()
    if any(path.read_bytes() != original for path in candidates[1:]):
        raise ValueError(f"{filename} 有多个不同的 Sprite，请核对详情中的动作立绘记录。")
    return candidates[0]


def pixels_match(image, source):
    return image.size == source.size and image.convert("RGBA").tobytes() == source.tobytes()


def atomic_write(path, content):
    with tempfile.NamedTemporaryFile(dir=path.parent, delete=False) as temp:
        staged = Path(temp.name)
        try:
            temp.write(content)
            temp.close()
            os.replace(staged, path)
        finally:
            staged.unlink(missing_ok=True)


@contextmanager
def catalog_lock(path):
    # 同一目录一次只分配一个新编号。Windows 进程异常退出也会释放锁文件。
    lock = path.with_suffix(".lock")
    flags = os.O_CREAT | os.O_EXCL | os.O_WRONLY | getattr(os, "O_TEMPORARY", 0)
    fd = os.open(lock, flags)
    try:
        yield
    finally:
        os.close(fd)
        if not hasattr(os, "O_TEMPORARY"):
            lock.unlink()


def import_unit(batch, selector, name_en, resources):
    unit = find_unit(batch, selector)
    source = portrait_path(batch, unit)
    name = (name_en or unit.get("英文名") or "").strip()
    if not name:
        raise ValueError("机体详情缺少英文名，请通过 --name-en 提供配置显示名。")
    target = resources / "templates/unit" / source.with_suffix(".webp").name
    catalog = resources / "fierce_enemy_assault.json"
    with catalog_lock(catalog):
        raw = catalog.read_bytes()
        entries = json.loads(raw)["fierce_enemy"]
        ids = [entry["id"] for entry in entries]
        if len(set(ids)) != len(ids):
            raise ValueError("现有强敌目录编号重复。")
        existing = [e for e in entries if e["screenshot"] == target.name or e["name_en"] == name]
        if existing and (len(existing) != 1 or existing[0]["screenshot"] != target.name
                         or existing[0]["name_en"] != name):
            raise ValueError("机体名称或立绘已属于另一配置，请先核对。")
        entry = existing[0] if existing else dict(id=max(ids, default=0) + 1, name_en=name, screenshot=target.name)
        if not existing:
            # 在数组末尾插入一条，保留原目录缩进、换行和既有条目。
            end = raw.rindex(b"]")
            prefix = raw[:end].rstrip()
            padding = b" " * 23
            if entries:
                padding = re.match(rb"[ \t]*", prefix.splitlines()[-1]).group()
            newline = b"\r\n" if b"\r\n" in raw else b"\n"
            block = json.dumps(entry, ensure_ascii=False, indent=4, separators=(",", ":  ")).encode()
            updated = prefix + (b"," if entries else b"") + newline
            updated += newline.join(padding + line for line in block.splitlines()) + raw[len(prefix):]
            if json.loads(updated)["fierce_enemy"] != entries + [entry]:
                raise ValueError("无法保留原目录结构。")
        with Image.open(source) as png:
            rgba = png.convert("RGBA")
        if target.exists():
            with Image.open(target) as image:
                if image.format != "WEBP" or not pixels_match(image, rgba):
                    raise ValueError(f"现有立绘与源图不一致：{target}")
        else:
            encoded = BytesIO()
            rgba.save(encoded, format="WEBP", lossless=True, exact=True)
            encoded.seek(0)
            with Image.open(encoded) as image:
                if not pixels_match(image, rgba):
                    raise ValueError("无损 WebP 像素回验失败。")
            atomic_write(target, encoded.getvalue())
        # 先落盘素材，重试时可复用；成功写入目录后所有引用都已存在。
        if not existing:
            atomic_write(catalog, updated)
        return entry


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("batch", type=Path, help="study 本期开放内容目录")
    parser.add_argument("unit", help="机体 ID 或完整中文名")
    parser.add_argument("--name-en", help="强敌目录显示的英文名")
    parser.add_argument("--resources", type=Path, default=Path(__file__).resolve().parents[1] / "resources/common",
                        help="目标 resources/common 目录，默认使用本仓库")
    args = parser.parse_args()
    try:
        print(json.dumps(import_unit(args.batch, args.unit, args.name_en, args.resources), ensure_ascii=False))
    except (ValueError, KeyError, OSError) as error:
        parser.exit(1, f"导入失败：{error}\n")
