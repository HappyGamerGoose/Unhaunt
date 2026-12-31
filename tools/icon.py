"""Draws the app icon: a plain ghost on a flat tile, wearing a check mark. Run from the project folder."""
from PIL import Image, ImageDraw
S = 1024
im = Image.new("RGBA", (S, S), (0, 0, 0, 0))
d = ImageDraw.Draw(im)
blue, white = (24, 95, 180, 255), (255, 255, 255, 255)
d.rounded_rectangle((32, 32, S - 32, S - 32), 200, fill=blue)
l, r, t, b = 262, 762, 190, 800
d.pieslice((l, t, r, t + (r - l)), 180, 360, fill=white)
d.rectangle((l, t + (r - l) // 2, r, b), fill=white)
w = (r - l) / 3
for i in range(3):  # the hem
    x = l + i * w
    d.pieslice((x, b - w / 2, x + w, b + w / 2), 0, 180, fill=white)
for i in (1, 2):
    x = l + i * w
    d.polygon([(x - 26, b + 1), (x + 26, b + 1), (x, b - 46)], fill=blue)
d.line([(382, 520), (478, 616), (650, 420)], fill=blue, width=74, joint="curve")
for x, y in ((382, 520), (650, 420)):
    d.ellipse((x - 37, y - 37, x + 37, y + 37), fill=blue)
im.resize((256, 256), Image.LANCZOS).save("src/Cleaner.App/Assets/unhaunt.png")
im.resize((256, 256), Image.LANCZOS).save("src/Cleaner.App/Assets/unhaunt.ico", sizes=[(n, n) for n in (16, 20, 24, 32, 40, 48, 64, 128, 256)])
