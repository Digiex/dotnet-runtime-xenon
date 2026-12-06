# Writes the box fronts AvaloniaBench's tiles scene decodes: 24 JPEGs of 219 by 300, the Marketplace's boxartlg.jpg
# size, with gradients, shapes and grain so that they compress and decode like cover art rather than flat colour.
# Usage: python make_covers.py <folder> (staged as game:\covers).
import random
import sys
from pathlib import Path

from PIL import Image, ImageDraw, ImageFilter

WIDTH, HEIGHT, COUNT = 219, 300, 24


def cover(index: int) -> Image.Image:
    rng = random.Random(index)
    top = tuple(rng.randrange(256) for _ in range(3))
    bottom = tuple(rng.randrange(256) for _ in range(3))
    image = Image.new("RGB", (WIDTH, HEIGHT))
    draw = ImageDraw.Draw(image)
    for y in range(HEIGHT):
        t = y / (HEIGHT - 1)
        draw.line([(0, y), (WIDTH, y)], fill=tuple(int(a + (b - a) * t) for a, b in zip(top, bottom)))
    for _ in range(12):
        x, y = rng.randrange(WIDTH), rng.randrange(HEIGHT)
        r = rng.randrange(10, 70)
        colour = tuple(rng.randrange(256) for _ in range(3))
        if rng.random() < 0.5:
            draw.ellipse([x - r, y - r, x + r, y + r], fill=colour)
        else:
            draw.polygon([(x, y - r), (x + r, y + r), (x - r, y + r)], fill=colour)
    image = image.filter(ImageFilter.GaussianBlur(1.5))
    grain = Image.effect_noise((WIDTH, HEIGHT), 24).convert("RGB")
    image = Image.blend(image, grain, 0.12)
    draw = ImageDraw.Draw(image)
    draw.rectangle([0, 0, WIDTH, 34], fill=(16, 124, 16))
    draw.text((10, 10), f"GAME {index + 1}", fill=(255, 255, 255))
    return image


def main() -> None:
    folder = Path(sys.argv[1] if len(sys.argv) > 1 else "covers")
    folder.mkdir(parents=True, exist_ok=True)
    for i in range(COUNT):
        cover(i).save(folder / f"cover{i:02}.jpg", quality=85)


if __name__ == "__main__":
    main()
