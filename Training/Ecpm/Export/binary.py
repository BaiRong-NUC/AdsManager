"""小端二进制树模型, 外层使用 GZip, Unity 可用 GZipStream 和 BinaryReader 依次读取."""

import gzip
import math
import struct
import zlib
from io import BytesIO
from pathlib import Path
from typing import Any

from Training.Ecpm.Train.targets import TARGETS

MAGIC = b"ECPM"
VERSION = 1
HEADER = struct.Struct("<4sBBIdd")  # 标识、格式版本、特征数、树数、缩放和偏置.
NODE = struct.Struct("<BB")  # 输入位置和判断方式, 0/1 表示缺失走左/右, 2 表示类别相等.
BORDER = struct.Struct("<f")  # CatBoost 按单精度比较特征与阈值.
EQUALS = 2
MAX_DEPTH = 16  # CatBoost 对称树最大深度, 反读时在计算叶值数量前检查.


def _write_text(output: BytesIO, value: str) -> None:
    """向输出流写入一个字节的 UTF-8 长度和原文, 供跨端按字节数读取."""
    encoded = value.encode("utf-8")
    if not 1 <= len(encoded) <= 255:
        raise ValueError("模型文本长度须为 1 到 255 个 UTF-8 字节.")
    output.write(bytes([len(encoded)]))
    output.write(encoded)


def write_model(path: Path, package: dict[str, Any], model_version: str) -> None:
    """将已转换的模型及运行版本写入目标文件, 输入顺序和目标还原方式随模型交付."""
    features = package["features"]
    trees = package["trees"]
    output = BytesIO()
    output.write(HEADER.pack(MAGIC, VERSION, len(features), len(trees), package["scale"], package["bias"]))
    _write_text(output, model_version)
    _write_text(output, package["target"])
    for name in features:
        _write_text(output, name)

    # 依次写入树深和各层判断. 第一层对应叶下标的最低位, 保留原始树序和双精度叶值.
    for tree in trees:
        depth = len(tree["splits"])
        if depth > MAX_DEPTH or len(tree["leaves"]) != 1 << depth:
            raise ValueError("模型树深度或叶值数量不合法.")
        output.write(bytes([depth]))
        for node in tree["splits"]:
            if node["kind"] == "greater":
                output.write(NODE.pack(node["index"], int(node["missing_right"])))
                output.write(BORDER.pack(node["border"]))
            elif node["kind"] == "equals":
                output.write(NODE.pack(node["index"], EQUALS))
                _write_text(output, node["category"])
            else:
                raise ValueError("不支持的树分裂类型.")
        output.write(struct.pack(f"<{1 << depth}d", *tree["leaves"]))

    # 固定压缩时间, 避免相同模型因导出时间不同产生不同摘要.
    path.write_bytes(gzip.compress(output.getvalue(), compresslevel=9, mtime=0))


def _read_text(source: gzip.GzipFile) -> str:
    """读取带字节长度的 UTF-8 字段, 缺失或截断时拒绝继续解析后续字段."""
    (length,) = struct.unpack("<B", source.read(1))
    text = source.read(length)
    if not length or len(text) != length:
        raise ValueError("模型文本为空或被截断.")
    return text.decode("utf-8")


def _read_tree(source: gzip.GzipFile, feature_count: int) -> dict[str, Any]:
    """按特征数量检查解压流中的一棵树, 返回按原始位序排列的分裂条件与叶值."""
    (depth,) = struct.unpack("<B", source.read(1))
    if depth > MAX_DEPTH:
        raise ValueError("模型树深度超出范围.")
    nodes = []
    for _ in range(depth):
        index, kind = NODE.unpack(source.read(NODE.size))
        if index >= feature_count:
            raise ValueError("分裂条件引用了不存在的特征.")
        if kind == EQUALS:
            nodes.append({"kind": "equals", "index": index, "category": _read_text(source)})
        elif kind in (0, 1):
            (border,) = BORDER.unpack(source.read(BORDER.size))
            if not math.isfinite(border):
                raise ValueError("分裂阈值无效.")
            nodes.append({"kind": "greater", "index": index, "missing_right": bool(kind), "border": border})
        else:
            raise ValueError("未知的二进制分裂条件.")

    # 对称树深度已确定叶值数量, 无需为每个叶子重复存放下标.
    leaves = struct.Struct(f"<{1 << depth}d")
    values = leaves.unpack(source.read(leaves.size))
    if not all(map(math.isfinite, values)):
        raise ValueError("模型叶值无效.")
    return {"splits": nodes, "leaves": list(values)}


def read_model(path: Path) -> dict[str, Any]:
    """从磁盘反读完整模型, 核对文件头、分裂布局和压缩校验和后返回推理所需字段."""
    try:
        with gzip.open(path, "rb") as source:
            magic, version, count, tree_count, scale, bias = HEADER.unpack(source.read(HEADER.size))
            if magic != MAGIC or version != VERSION or not count or not tree_count:
                raise ValueError("模型文件头或版本无效.")
            if not math.isfinite(scale) or not math.isfinite(bias):
                raise ValueError("模型缩放或偏置无效.")
            model_version = _read_text(source)
            target = _read_text(source)
            features = [_read_text(source) for _ in range(count)]
            if target not in TARGETS or len(set(features)) != count:
                raise ValueError("模型目标或输入顺序无效.")

            # 读到流末尾会触发 GZip 的 CRC 校验, 同时检查多余的模型内容.
            trees = [_read_tree(source, count) for _ in range(tree_count)]
            if source.read(1):
                raise ValueError("模型尾部存在未识别数据.")
    except (gzip.BadGzipFile, EOFError, struct.error, zlib.error) as exc:
        raise ValueError("二进制模型不完整或校验失败.") from exc
    return {
        "version": version,
        "model_version": model_version,
        "features": features,
        "target": target,
        "scale": scale,
        "bias": bias,
        "trees": trees,
    }
