"""Check that the island capsule is rendered and the pixels outside it are transparent (desktop shows through).

Usage: python check_island.py <screenshot.png>
Assumes screenshot is the top 420 physical px of primary screen 3840x2160 @1.75 dpr, island window at (1544,2) 752x360,
collapsed region (26,8)-(727,69) relative to island window.
Prints a one-line verdict; exit code 0 = pass.
"""
import sys

import numpy as np
from PIL import Image


def main():
    path = sys.argv[1]
    arr = np.asarray(Image.open(path).convert('RGB')).astype(int)
    h, w = arr.shape[:2]
    if w < 3000 or h < 300:
        print(f'FAIL: unexpected screenshot size {w}x{h}')
        return 1
    # island window (physical): x 1544..2296, y 2..362
    wx0, wy0 = 1544, 2
    # collapsed capsule region relative to island window: (26,8)-(727,69)
    cap = arr[wy0 + 10:wy0 + 67, wx0 + 26:wx0 + 727].reshape(-1, 3)
    cap_mean = cap.mean(axis=0)
    cap_std = cap.std(axis=0).mean()

    # corner areas of the island window that must be transparent:
    # top-left corner (0..22, 0..6), bottom-left (0..22, 150..350), bottom-right
    def region_mean(ys, xs):
        return arr[ys, xs].reshape(-1, 3).mean(axis=0)

    tl = region_mean(slice(wy0, wy0 + 6), slice(wx0, wx0 + 22))
    bl = region_mean(slice(wy0 + 150, wy0 + 350), slice(wx0, wx0 + 22))
    br = region_mean(slice(wy0 + 150, wy0 + 350), slice(wx0 + 730, wx0 + 750))
    # desktop just outside the island window on same rows
    out_l = region_mean(slice(wy0 + 150, wy0 + 350), slice(wx0 - 200, wx0 - 180))
    out_r = region_mean(slice(wy0 + 150, wy0 + 350), slice(wx0 + 760, wx0 + 780))

    # uniform grey-slab detector inside the island window but outside the capsule
    win = arr[wy0:wy0 + 360, wx0:wx0 + 752].reshape(-1, 3)
    sat = win.max(axis=1) - win.min(axis=1)
    lum = win.mean(axis=1)
    greyish = ((sat < 22) & (lum > 18) & (lum < 90)).mean() * 100

    # capsule appears "lit" (glass) vs corners which should be close to desktop (out_*)
    corner_vs_desktop = max(
        np.abs(tl - region_mean(slice(wy0, wy0 + 6), slice(wx0 - 220, wx0 - 200))).mean(),
        np.abs(bl - out_l).mean(),
        np.abs(br - out_r).mean(),
    )
    ok = (cap_std > 12) and (corner_vs_desktop < 45) and (greyish < 8)
    print(f"{'PASS' if ok else 'FAIL'}: capsule_std={cap_std:.1f} capsule_mean={cap_mean.round(0).tolist()} "
          f"corner_vs_desktop={corner_vs_desktop:.1f} greyish%={greyish:.1f}")
    return 0 if ok else 1


if __name__ == '__main__':
    sys.exit(main())
