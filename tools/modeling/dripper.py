"""マグカップに載せたドリッパー。中に、紙のフィルターとコーヒーの粉がある。マグカップは mug.py と同じ釉薬。"""
import math
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import kit

kit.reset()
glaze = kit.material("Glaze", "#e9e3d6", "#8d8474", rough=0.28, pattern="speckle", scale=420)
band = kit.material("Band", "#66738a", "#56627a", rough=0.32, pattern="noise", scale=60)
paper = kit.material("Paper", "#d9c7a5", "#cdb993", rough=0.9, pattern="noise", scale=200)
grounds = kit.material("Grounds", "#3a2416", "#25160d", rough=0.75, pattern="noise", scale=260, bump=0.5)
kit.lathe("Mug", [(0, 0.001), (0.030, 0), (0.0385, 0.009), (0.0415, 0.021), (0.042, 0.082), (0.0408, 0.0868), (0.0385, 0.083)], glaze, 40)
kit.lathe("MugBand", [(0.0419, 0.018), (0.0425, 0.021), (0.0425, 0.034), (0.0419, 0.036)], band, 40)
handle = [(0, 0.0405 + 0.030 * math.sin(math.pi * t) ** 0.8, 0.074 - 0.048 * t) for t in [i / 14 for i in range(15)]]
kit.tube("MugHandle", handle, [0.0072 - 0.0016 * math.sin(math.pi * i / 14) for i in range(15)], glaze, sides=12, flat=0.62)
kit.lathe("Saucer", [(0, 0.087), (0.050, 0.087), (0.0525, 0.089), (0.0525, 0.092), (0.024, 0.093)], glaze, 40)
kit.lathe("Cone", [(0.020, 0.092), (0.023, 0.100), (0.050, 0.142), (0.052, 0.145), (0.0505, 0.146), (0.047, 0.142), (0.040, 0.132)], glaze, 40)
kit.lathe("ConeBand", [(0.0478, 0.137), (0.0512, 0.1415), (0.0522, 0.1435)], band, 40)
kit.lathe("Filter", [(0.036, 0.126), (0.0475, 0.143), (0.0515, 0.151), (0.0505, 0.151), (0.044, 0.140), (0.036, 0.128)], paper, 28)
kit.lathe("Grounds", [(0.041, 0.1355), (0.030, 0.1335), (0.016, 0.131), (0, 0.130)], grounds, 32)
kit.tube("Tab", [(0, 0.050 + 0.022 * math.sin(math.pi * t), 0.138 - 0.036 * t) for t in [i / 10 for i in range(11)]], 0.0052, glaze, sides=10, flat=0.7)
kit.export("Dripper", sys.argv[-1], 512)
