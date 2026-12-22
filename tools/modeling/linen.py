"""ビーズクッションに貼るリネン。寝室のベッドの掛け布団と同じ系統の青。"""
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import kit

kit.reset()
kit.tile("Linen", sys.argv[-1], "#74839a", "#4c5a71")
