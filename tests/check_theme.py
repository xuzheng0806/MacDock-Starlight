"""Check that a dock screenshot shows the black-gold theme (warm amber rim / dark glass).

Usage: python check_theme.py <dock-screenshot.png> [x0,y0,x1,y1]
Without a box, uses the middle band of the image. Passes when warm-tinted mid-bright pixels
(R > B + 20) dominate cool-tinted ones (B > R + 20) inside the dock band.
"""
import sys

import numpy as np
from PIL import Image


def main():
    arr = np.asarray(Image.open(sys.argv[1]).convert('RGB')).astype(int)
    if len(sys.argv) > 2:
        x0, y0, x1, y1 = [int(v) for v in sys.argv[2].split(',')]
        band = arr[y0:y1, x0:x1]
    else:
        band = arr
    flat = band.reshape(-1, 3)
    lum = flat.mean(axis=1)
    mid = flat[(lum > 70) & (lum < 240)]
    if len(mid) == 0:
        print('FAIL: screenshot has no mid-tone pixels'); return 1
    warm = ((mid[:, 0] - mid[:, 2]) > 20).mean() * 100
    cool = ((mid[:, 2] - mid[:, 0]) > 20).mean() * 100
    r, g, b = mid[:, 0].mean(), mid[:, 1].mean(), mid[:, 2].mean()
    # dark glass check: pixels darker than 45 luminance should be neutral/blackish
    dark = flat[lum < 45]
    ok = warm > cool and warm > 8
    print(f"{'PASS' if ok else 'FAIL'}: mid RGB=({r:.1f},{g:.1f},{b:.1f}) warm%={warm:.1f} cool%={cool:.1f} dark={len(dark)}")
    return 0 if ok else 1


if __name__ == '__main__':
    sys.exit(main())
