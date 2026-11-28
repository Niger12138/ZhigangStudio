# -*- coding: utf-8 -*-
"""「织纲」图标 v3：高对比简洁版
暖橙渐变底 + 米白书本 + 上方深色经纬网格（织纲），小尺寸也清晰"""
from PIL import Image, ImageDraw

S = 512
img = Image.new("RGBA", (S, S), (0, 0, 0, 0))

def lerp(a, b, t):
    return tuple(int(a[i] + (b[i] - a[i]) * t) for i in range(3))

top_c = (255, 158, 82)
bot_c = (247, 82, 44)
radius = 112

mask = Image.new("L", (S, S), 0)
ImageDraw.Draw(mask).rounded_rectangle([0, 0, S, S], radius=radius, fill=255)
grad = Image.new("RGBA", (S, S), (0, 0, 0, 0))
gd = ImageDraw.Draw(grad)
for y in range(S):
    c = lerp(top_c, bot_c, y / S)
    gd.line([(0, y), (S, y)], fill=(c[0], c[1], c[2], 255))
grad.putalpha(mask)
img.alpha_composite(grad)

d = ImageDraw.Draw(img)
cx = S // 2

# ---------- 上方：深色经纬网格（高对比，象征"织纲"） ----------
# 深橙棕，与浅橙背景形成强对比
grid = (124, 52, 28, 255)          # 深棕橙
grid_light = (255, 240, 210, 255)  # 亮米白点缀
gt, gb = 84, 200
# 三根经线（竖）
d.line([(cx - 64, gt), (cx - 64, gb)], fill=grid, width=18)
d.line([(cx,       gt - 18), (cx,       gb)], fill=grid, width=22)
d.line([(cx + 64, gt), (cx + 64, gb)], fill=grid, width=18)
# 两根纬线（横）
d.line([(cx - 88, gt + 32), (cx + 88, gt + 32)], fill=grid, width=18)
d.line([(cx - 88, gb - 32), (cx + 88, gb - 32)], fill=grid, width=18)

# ---------- 打开的书（米白，主体） ----------
bt, bb = 224, 434
left_page = [(cx - 10, bt), (cx - 176, bt + 26), (cx - 176, bb - 24), (cx - 10, bb)]
right_page = [(cx + 10, bt), (cx + 176, bt + 26), (cx + 176, bb - 24), (cx + 10, bb)]
paper = (255, 251, 242, 255)
d.polygon(left_page, fill=paper)
d.polygon(right_page, fill=paper)

# 书脊
d.line([(cx - 5, bt + 10), (cx - 5, bb - 10)], fill=(236, 222, 200, 255), width=7)

# 文字线（深棕，清晰）
ink = (146, 88, 48, 255)
for i in range(5):
    ly = bt + 44 + i * 34
    d.line([(cx - 152, ly), (cx - 30, ly)], fill=ink, width=9)
    d.line([(cx + 30, ly), (cx + 152, ly)], fill=ink, width=9)

# 外层细描边
d.rounded_rectangle([2, 2, S - 2, S - 2], radius=radius, outline=(255, 255, 255, 110), width=6)

img.save("app_icon.png")
sizes = [(16, 16), (24, 24), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)]
img.save("app_icon.ico", sizes=sizes)
print("已生成 app_icon.png 和 app_icon.ico")
