"""コーヒーに注ぐ、小さな牛乳瓶。胴を片手で握れる太さ（直径 4.2 cm）と、高さ 13 cm。白いガラスと、マグの帯と同じスレートブルーの紙のラベル。"""
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import kit

kit.reset()
milk = kit.material("Milk", "#f4f0e6", "#e9e3d5", rough=0.12, pattern="noise", scale=20)
glass = kit.material("Glass", "#cfd9d6", "#bcc9c6", rough=0.06, pattern="noise", scale=20)
label = kit.material("Label", "#66738a", "#56627a", rough=0.7, pattern="noise", scale=60)
kit.lathe("Foot", [(0, 0.0012), (0.016, 0.0012), (0.0175, 0), (0.0195, 0.001), (0.0208, 0.004)], glass, 40)
kit.lathe("Lower", [(0.0208, 0.004), (0.0210, 0.008), (0.0210, 0.022)], milk, 40)
kit.lathe("Label", [(0.0210, 0.022), (0.0212, 0.0221), (0.0212, 0.052), (0.0210, 0.0521)], label, 40)
kit.lathe("Upper", [(0.0210, 0.0521), (0.0210, 0.066), (0.0202, 0.076), (0.0182, 0.086), (0.0158, 0.095), (0.0143, 0.102)], milk, 40)
kit.lathe("Neck", [(0.0143, 0.102), (0.0136, 0.110), (0.0134, 0.119), (0.0150, 0.121), (0.0156, 0.124), (0.0154, 0.128), (0.0142, 0.130), (0.0124, 0.1292), (0.0118, 0.126), (0.0115, 0.106)], glass, 40)
kit.lathe("Surface", [(0.0115, 0.106), (0, 0.106)], milk, 32)
kit.export("MilkBottle", sys.argv[-1], 512)
