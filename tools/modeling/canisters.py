"""コーヒー豆と砂糖のキャニスター。生成りの陶器とオークのふた、計量スプーン。"""
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import kit
import palette

kit.reset()
glaze = kit.material("Glaze", "#e9e3d6", "#8d8474", rough=0.28, pattern="speckle", scale=420)
band = kit.material("Band", "#66738a", "#56627a", rough=0.32, pattern="noise", scale=60)
rust = kit.material("Rust", "#a9694a", "#96593c", rough=0.4, pattern="noise", scale=60)
wood = palette.oak("x")
for x, y, radius, height, accent in ((-0.055, 0, 0.046, 0.118, band), (0.050, 0.008, 0.040, 0.088, rust)):
    at = (x, y, 0)
    kit.lathe("Jar", [(0, 0), (radius - 0.004, 0), (radius, 0.004), (radius, height), (radius - 0.003, height + 0.003), (0, height + 0.003)], glaze, 40, at=at)
    kit.lathe("Stripe", [(radius + 0.0002, height * 0.62), (radius + 0.0008, height * 0.63), (radius + 0.0008, height * 0.78), (radius + 0.0002, height * 0.79)], accent, 40, at=at)
    kit.lathe("Lid", [(0, height + 0.002), (radius + 0.002, height + 0.002), (radius + 0.003, height + 0.005), (radius + 0.003, height + 0.013), (radius, height + 0.016), (0, height + 0.016)], wood, 40, at=at)
    kit.lathe("Knob", [(0.006, height + 0.015), (0.009, height + 0.024), (0.006, height + 0.030), (0, height + 0.031)], wood, 24, at=at)
kit.export("Canisters", sys.argv[-1], 512)
