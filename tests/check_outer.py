"""Check whether pixels *outside* the dock capsule show the desktop (transparent) or a flat grey slab.

Usage: python check_outer.py <png> --dock-css x,y,w,h --dpr 1.75 --screenshot-xy sx,sy
( dock-css is in CSS px of the window client; screenshot-xy is the physical screen position of the PNG's (0,0) )
"""
import argparse
import sys

import numpy as np
from PIL import Image


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('png')
    ap.add_argument('--dock-css', required=True, help='x,y,w,h in CSS px')
    ap.add_argument('--dpr', type=float, required=True)
    ap.add_argument('--screenshot-xy', required=True, help='physical screen x,y of PNG origin')
    ap.add_argument('--win-xy', required=True, help='physical screen x,y of Dock window origin')
    args = ap.parse_args()

    dx, dy, dw, dh = [float(v) for v in args.dock_css.split(',')]
    sx, sy = [float(v) for v in args.screenshot_xy.split(',')]
    wx, wy = [float(v) for v in args.win_xy.split(',')]

    arr = np.asarray(Image.open(args.png).convert('RGB')).astype(float)
    H, W = arr.shape[:2]

    # Dock capsule rect in PNG coordinates
    left = wx + dx * args.dpr - sx
    top = wy + dy * args.dpr - sy
    right = left + dw * args.dpr
    bottom = top + dh * args.dpr

    print(f'png {W}x{H}; capsule-in-png = ({left:.0f},{top:.0f})-({right:.0f},{bottom:.0f})')

    # mask of pixels well outside the capsule (margin 14 CSS px)
    m = 14 * args.dpr
    ys, xs = np.mgrid[0:H, 0:W]
    outside = (xs < left - m) | (xs > right + m) | (ys < top - m) | (ys > bottom + m)
    inner = (xs >= left + 8) & (xs <= right - 8) & (ys >= top + 8) & (ys <= bottom - 8)
    if not outside.any():
        print('no outside pixels'); return 2

    op = arr[outside]
    mean = op.mean(axis=0)
    std = op.std(axis=0)
    print(f'outside pixels: n={op.shape[0]}  mean RGB=({mean[0]:.1f},{mean[1]:.1f},{mean[2]:.1f})  std=({std[0]:.1f},{std[1]:.1f},{std[2]:.1f})')
    # grey-slab detector: uniform & low-saturation & dark
    sat = op.max(axis=1) - op.min(axis=1)
    lum = op.mean(axis=1)
    greyish = (sat < 22) & (lum > 18) & (lum < 90)
    print(f'grey-slab-like pixels: {greyish.mean()*100:.1f}%  (uniform-ish std mean={std.mean():.1f})')

    # edge strips left and right of window, at capsule mid-height
    midy = int((top + bottom) / 2)
    for name, x in (('left-of-capsule', int(left - 40)), ('right-of-capsule', int(right + 40)), ('far-left-screen', 40), ('far-right-screen', W - 40)):
        if 0 <= x < W:
            px = arr[max(0, midy - 6):midy + 6, max(0, x - 6):x + 6].reshape(-1, 3).mean(axis=0)
            print(f'{name} @ x={x}: RGB=({px[0]:.0f},{px[1]:.0f},{px[2]:.0f})')

    # a ring just outside the capsule rounded corners (2..10 px outside the rect)
    ring = ((xs >= left - 10) & (xs < left)) | ((xs > right) & (xs <= right + 10))
    ring &= (ys >= top) & (ys <= bottom)
    if ring.any():
        rp = arr[ring].mean(axis=0)
        print(f'10px ring beside capsule: mean RGB=({rp[0]:.1f},{rp[1]:.1f},{rp[2]:.1f}) std={arr[ring].std(axis=0).mean():.1f}')

    # capsule interior for contrast
    ip = arr[inner]
    print(f'inside capsule: mean RGB=({ip.mean(axis=0)[0]:.1f},{ip.mean(axis=0)[1]:.1f},{ip.mean(axis=0)[2]:.1f}) std={ip.std(axis=0).mean():.1f}')
    return 0


if __name__ == '__main__':
    sys.exit(main())
