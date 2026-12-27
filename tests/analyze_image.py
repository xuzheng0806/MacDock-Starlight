"""Pixel-level screenshot analysis for MacDock verification (no viewer needed).

Usage:
  python analyze_image.py <png> [--cols 110] [--rows 26] [--crop x,y,w,h]
Prints an ASCII luminance/hue map and basic region statistics.
"""
import argparse
import sys

import numpy as np
from PIL import Image


def to_ascii(arr: np.ndarray, cols: int, rows: int) -> str:
    """arr: HxWx3 uint8 -> ASCII map. Hue letters + brightness ramp."""
    h, w = arr.shape[:2]
    ys = np.linspace(0, h, rows + 1).astype(int)
    xs = np.linspace(0, w, cols + 1).astype(int)
    out = []
    for r in range(rows):
        line = []
        for c in range(cols):
            block = arr[ys[r]:max(ys[r] + 1, ys[r + 1]), xs[c]:max(xs[c] + 1, xs[c + 1])]
            rgb = block.reshape(-1, 3).mean(axis=0)
            rr, gg, bb = rgb / 255.0
            mx, mn = max(rr, gg, bb), min(rr, gg, bb)
            sat = 0 if mx == 0 else (mx - mn) / mx
            lum = 0.2126 * rr + 0.7152 * gg + 0.0722 * bb
            if sat < 0.10:
                ch = ' ' if lum < 0.08 else ('.' if lum < 0.22 else ('-' if lum < 0.45 else ('=' if lum < 0.7 else '#')))
            else:
                if rr >= gg and rr >= bb:
                    ch = 'R' if gg > bb * 1.15 else 'M'
                elif gg >= rr and gg >= bb:
                    ch = 'Y' if rr > bb * 1.15 else ('G' if gg > bb * 1.1 else 'C')
                else:
                    ch = 'B' if gg > rr * 1.05 else 'P'
                if lum < 0.3:
                    ch = ch.lower()
            line.append(ch)
        out.append(''.join(line).rstrip())
    return '\n'.join(out)


def stats(name: str, block: np.ndarray):
    flat = block.reshape(-1, 3).astype(float)
    print(f'{name}: mean=({flat[:, 0].mean():.1f},{flat[:, 1].mean():.1f},{flat[:, 2].mean():.1f}) '
          f'std=({flat[:, 0].std():.1f},{flat[:, 1].std():.1f},{flat[:, 2].std():.1f}) '
          f'min={flat.min():.0f} max={flat.max():.0f}')


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('png')
    ap.add_argument('--cols', type=int, default=110)
    ap.add_argument('--rows', type=int, default=26)
    ap.add_argument('--crop', default=None, help='x,y,w,h in image pixels')
    ap.add_argument('--rects', default=None, help='name=x,y,w,h;name2=... in image pixels')
    args = ap.parse_args()

    img = Image.open(args.png).convert('RGB')
    arr_full = np.asarray(img)
    print(f'image {args.png}: {img.width}x{img.height}')
    arr = arr_full
    if args.crop:
        x, y, w, h = [int(v) for v in args.crop.split(',')]
        arr = arr_full[y:y + h, x:x + w]
    if args.rects:
        for spec in args.rects.split(';'):
            name, box = spec.split('=')
            x, y, w, h = [int(v) for v in box.split(',')]
            stats(name, arr[y:y + h, x:x + w])
    print(to_ascii(arr, args.cols, args.rows))


if __name__ == '__main__':
    sys.exit(main())
