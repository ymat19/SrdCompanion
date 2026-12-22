"""寝室（FurnishedCabin）のテクスチャから読んだ色と、それに合わせた材質。"""
import kit


def oak(axis="x"):
    """ベッドサイドテーブルのオーク。axis は木目の向き。"""
    stretch = {"x": (0.6, 14, 14), "y": (14, 0.6, 14), "z": (14, 14, 0.6)}[axis]
    return kit.material(f"Oak_{axis}", "#bd9f7a", "#9a7c5a", rough=0.62, pattern="wood", scale=9, stretch=stretch, bump=0.12)


def walnut(axis="x"):
    stretch = {"x": (0.6, 14, 14), "y": (14, 0.6, 14), "z": (14, 14, 0.6)}[axis]
    return kit.material(f"Walnut_{axis}", "#6d4630", "#432a1c", rough=0.55, pattern="wood", scale=9, stretch=stretch, bump=0.12)


def white_wood():
    """引き出しの前板の白。"""
    return kit.material("WhiteWood", "#e2e1df", "#cfcecb", rough=0.6, pattern="wood", scale=8, stretch=(0.8, 12, 12))


def slate_linen():
    """ベッドの掛け布団のスレートブルー。"""
    return kit.material("SlateLinen", "#6b7a90", "#59687e", rough=0.92, pattern="weave", scale=900, bump=0.35)


def cream_linen():
    """カーテンの生成り。"""
    return kit.material("CreamLinen", "#ece5d3", "#d8cfba", rough=0.92, pattern="weave", scale=900, bump=0.35)


def iron():
    """引き出しの取っ手とベッドの枠の、黒に近い紺。"""
    return kit.material("Iron", "#2a2c33", rough=0.5, metal=0.3)


def brass():
    return kit.material("Brass", "#a98a55", rough=0.38, metal=0.8)
