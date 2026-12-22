"""マグカップ。生成りの釉薬と、寝室のベッドと同じスレートブルーの帯、素焼きの底。"""
import math
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import kit

kit.reset()
glaze = kit.material("Glaze", "#e9e3d6", "#8d8474", rough=0.28, pattern="speckle", scale=420)
band = kit.material("Band", "#66738a", "#56627a", rough=0.32, pattern="noise", scale=60)
clay = kit.material("Clay", "#b99f82", "#a68b6e", rough=0.85, pattern="noise", scale=160, bump=0.4)
coffee = kit.material("Coffee", "#3a2113", rough=0.12)
kit.lathe("Foot", [(0, 0.0015), (0.026, 0.0015), (0.027, 0), (0.030, 0), (0.0335, 0.003), (0.0385, 0.009), (0.0405, 0.014)], clay, 40)
kit.lathe("Lower", [(0.0405, 0.014), (0.0415, 0.021), (0.042, 0.032)], band, 40)
kit.lathe("Body", [(0.042, 0.032), (0.042, 0.082), (0.0418, 0.0855), (0.0408, 0.0868), (0.0395, 0.0855), (0.0390, 0.082), (0.0385, 0.068)], glaze, 40)
kit.lathe("Inner", [(0.0385, 0.068), (0.0383, 0.0665)], glaze, 40)
kit.lathe("Coffee", [(0.0385, 0.0668), (0, 0.0668)], coffee, 40)
handle = [(0.0405 + 0.030 * math.sin(math.pi * t) ** 0.8, 0, 0.074 - 0.048 * t) for t in [i / 14 for i in range(15)]]
kit.tube("Handle", handle, [0.0072 - 0.0016 * math.sin(math.pi * i / 14) for i in range(15)], glaze, sides=12, flat=0.62)
kit.export("Mug", sys.argv[-1], 512)
