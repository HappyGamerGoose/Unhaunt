"""Puts pictures from .tools/pictures on one sheet. Usage: python tools/sheet.py <sheet name> <columns> <scale> <picture name>..."""
import sys
from pathlib import Path
from PIL import Image

folder = Path(__file__).parent.parent / ".tools" / "pictures"
out, columns, scale, names = sys.argv[1], int(sys.argv[2]), float(sys.argv[3]), sys.argv[4:]
pictures = [Image.open(folder / f"{n}.png").convert("RGB") for n in names]
w, h = (int(max(p.size[i] for p in pictures) * scale) for i in (0, 1))
sheet = Image.new("RGB", ((w + 10) * columns, (h + 10) * -(-len(pictures) // columns)), "orange")
for i, p in enumerate(pictures):
    sheet.paste(p.resize((int(p.width * scale), int(p.height * scale)), Image.LANCZOS), (i % columns * (w + 10), i // columns * (h + 10)))
sheet.save(folder / f"{out}.png")
