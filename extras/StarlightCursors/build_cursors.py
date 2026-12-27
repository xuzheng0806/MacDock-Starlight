import io
import math
import os
import struct
from PIL import Image, ImageDraw, ImageFilter

OUT_DIR = r"F:\猫猫之家\StarlightCursors"
os.makedirs(OUT_DIR, exist_ok=True)

SIZE = 64       # Native 64x64 for crisp 4K 175% DPI
SS = 4          # 4x supersampling
CANVAS = SIZE * SS  # 256x256

# Starlight Crystal palette (matches MacDock Starlight Glass + Catgirl)
C_DEEP = (20, 26, 62, 242)        # Deep midnight indigo core
C_MID = (56, 74, 152, 232)        # Crystal blue-violet midtone
C_CYAN = (150, 238, 255, 255)     # Starlight cyan highlight
C_VIOLET = (196, 156, 255, 255)   # Catgirl lavender-violet
C_PINK = (255, 166, 232, 255)     # Soft sakura-star pink
C_WHITE = (248, 252, 255, 255)    # Specular crisp white
C_OUTER_DARK = (10, 14, 34, 210)  # Subtle dark halo so cursor pops on white/light apps too!
C_GOLD = (255, 218, 132, 255)     # Star glint accent
C_RED = (255, 108, 138, 255)      # Forbidden crimson-pink


def new_canvas():
    return Image.new("RGBA", (CANVAS, CANVAS), (0, 0, 0, 0))


def lerp_color(c1, c2, t):
    t = max(0.0, min(1.0, t))
    return tuple(int(c1[i] + (c2[i] - c1[i]) * t) for i in range(4))


def gradient_fill_polygon(base_img, pts, c_top, c_bot):
    mask = Image.new("L", (CANVAS, CANVAS), 0)
    ImageDraw.Draw(mask).polygon(pts, fill=255)
    xs = [p[0] for p in pts]
    ys = [p[1] for p in pts]
    y0, y1 = min(ys), max(ys)
    grad = Image.new("RGBA", (CANVAS, CANVAS), (0, 0, 0, 0))
    gdraw = ImageDraw.Draw(grad)
    span = max(1, y1 - y0)
    for y in range(int(y0), int(y1) + 1):
        col = lerp_color(c_top, c_bot, (y - y0) / span)
        gdraw.line([(int(min(xs)), y), (int(max(xs)), y)], fill=col)
    base_img.paste(grad, (0, 0), mask)


def draw_star4(draw, cx, cy, r_outer, r_inner, color):
    pts = []
    for i in range(8):
        ang = -math.pi / 2 + i * math.pi / 4
        r = r_outer if i % 2 == 0 else r_inner
        pts.append((cx + math.cos(ang) * r, cy + math.sin(ang) * r))
    draw.polygon(pts, fill=color)


def add_soft_shadow(img, radius=10, offset=(4, 6), alpha_scale=0.45):
    alpha = img.split()[3]
    shadow = Image.new("RGBA", img.size, (8, 12, 32, 0))
    sh_alpha = alpha.point(lambda a: int(a * alpha_scale))
    shadow.putalpha(sh_alpha)
    shadow = shadow.filter(ImageFilter.GaussianBlur(radius))
    out = Image.new("RGBA", img.size, (0, 0, 0, 0))
    out.alpha_composite(shadow, offset)
    out.alpha_composite(img)
    return out


def draw_starlight_arrow_shape(img, scale=1.0, offset=(0, 0)):
    ox, oy = offset
    # Sleek modern macOS/Starlight crystal arrow (tip at 16, 16 on 256 canvas -> 4, 4 on 64px)
    raw = [
        (16, 16),
        (16, 194),
        (60, 152),
        (92, 224),
        (118, 212),
        (86, 142),
        (144, 140),
    ]
    pts = [(ox + x * scale, oy + y * scale) for x, y in raw]

    # 1. Subtle dark outer rim for crisp contrast on white backgrounds
    rim = new_canvas()
    rdraw = ImageDraw.Draw(rim)
    rdraw.polygon(pts, fill=C_OUTER_DARK)
    rim = rim.filter(ImageFilter.MaxFilter(11))
    rim = rim.filter(ImageFilter.GaussianBlur(1.5))
    img.alpha_composite(rim)

    # 2. Bright iridescent border layer (cyan -> violet -> pink)
    border = new_canvas()
    bmask = Image.new("L", (CANVAS, CANVAS), 0)
    ImageDraw.Draw(bmask).polygon(pts, fill=255)
    bmask = bmask.filter(ImageFilter.MaxFilter(7))
    bgrad = new_canvas()
    bgdraw = ImageDraw.Draw(bgrad)
    for y in range(CANVAS):
        t = y / CANVAS
        col = lerp_color(C_CYAN, C_VIOLET, t * 1.4) if t < 0.65 else lerp_color(C_VIOLET, C_PINK, (t - 0.65) / 0.35)
        bgdraw.line([(0, y), (CANVAS, y)], fill=col)
    border.paste(bgrad, (0, 0), bmask)
    img.alpha_composite(border)

    # 3. Inner crystal deep indigo-violet gradient fill
    inner = new_canvas()
    gradient_fill_polygon(inner, pts, (62, 92, 182, 240), (18, 22, 56, 246))
    img.alpha_composite(inner)

    # 4. Left-facet glass specular highlight (crystal ridge)
    facet = [pts[0], pts[1], pts[2], (ox + 68 * scale, oy + 124 * scale)]
    fimg = new_canvas()
    gradient_fill_polygon(fimg, facet, (205, 245, 255, 95), (140, 180, 255, 18))
    img.alpha_composite(fimg)

    # 5. Crisp inner rim highlight line
    d = ImageDraw.Draw(img)
    d.line([pts[0], pts[1]], fill=(210, 246, 255, 220), width=max(2, int(3 * scale)))
    d.line([pts[0], pts[6]], fill=(230, 210, 255, 230), width=max(2, int(3 * scale)))

    # 6. Tiny 4-point star glint inside crystal chest
    draw_star4(d, ox + 52 * scale, oy + 98 * scale, 15 * scale, 4.5 * scale, C_WHITE)
    draw_star4(d, ox + 52 * scale, oy + 98 * scale, 10 * scale, 3 * scale, C_CYAN)


def make_arrow():
    img = new_canvas()
    draw_starlight_arrow_shape(img, scale=1.0, offset=(0, 0))
    return add_soft_shadow(img), (4, 4)


def make_up_arrow():
    img = new_canvas()
    pts = [(128, 20), (62, 114), (104, 114), (104, 228), (152, 228), (152, 114), (194, 114)]
    rim = new_canvas()
    ImageDraw.Draw(rim).polygon(pts, fill=C_OUTER_DARK)
    rim = rim.filter(ImageFilter.MaxFilter(11)).filter(ImageFilter.GaussianBlur(1.5))
    img.alpha_composite(rim)
    bmask = Image.new("L", (CANVAS, CANVAS), 0)
    ImageDraw.Draw(bmask).polygon(pts, fill=255)
    bmask = bmask.filter(ImageFilter.MaxFilter(7))
    bgrad = new_canvas()
    for y in range(CANVAS):
        ImageDraw.Draw(bgrad).line([(0, y), (CANVAS, y)], fill=lerp_color(C_CYAN, C_VIOLET, y / CANVAS))
    border = new_canvas()
    border.paste(bgrad, (0, 0), bmask)
    img.alpha_composite(border)
    inner = new_canvas()
    gradient_fill_polygon(inner, pts, (62, 92, 182, 240), (18, 22, 56, 246))
    img.alpha_composite(inner)
    draw_star4(ImageDraw.Draw(img), 128, 92, 16, 5, C_WHITE)
    return add_soft_shadow(img), (32, 5)


def make_hand():
    img = new_canvas()
    # Sleek pointing hand silhouette with starlight crystal fill
    d = ImageDraw.Draw(img)
    shape = new_canvas()
    sd = ImageDraw.Draw(shape)

    # Index finger (tip around 92, 24 -> hotspot 23, 6)
    sd.rounded_rectangle([74, 20, 110, 138], radius=18, fill=C_WHITE)
    # Other 3 curled fingers
    sd.rounded_rectangle([110, 74, 142, 142], radius=15, fill=C_WHITE)
    sd.rounded_rectangle([140, 84, 172, 148], radius=15, fill=C_WHITE)
    sd.rounded_rectangle([168, 98, 198, 158], radius=14, fill=C_WHITE)
    # Thumb
    sd.polygon([(74, 118), (44, 102), (34, 118), (64, 156), (86, 156)], fill=C_WHITE)
    sd.ellipse([32, 100, 58, 126], fill=C_WHITE)
    # Palm
    sd.rounded_rectangle([68, 116, 198, 212], radius=46, fill=C_WHITE)
    sd.rounded_rectangle([86, 196, 182, 228], radius=14, fill=C_WHITE)

    mask = shape.split()[3]
    # Dark outer rim
    rim = new_canvas()
    rim.paste(C_OUTER_DARK, (0, 0), mask.filter(ImageFilter.MaxFilter(13)))
    rim = rim.filter(ImageFilter.GaussianBlur(1.5))
    img.alpha_composite(rim)

    # Iridescent border
    bgrad = new_canvas()
    bgd = ImageDraw.Draw(bgrad)
    for y in range(CANVAS):
        bgd.line([(0, y), (CANVAS, y)], fill=lerp_color(C_CYAN, C_PINK, y / CANVAS))
    border = new_canvas()
    border.paste(bgrad, (0, 0), mask.filter(ImageFilter.MaxFilter(7)))
    img.alpha_composite(border)

    # Crystal fill
    cgrad = new_canvas()
    cgd = ImageDraw.Draw(cgrad)
    for y in range(CANVAS):
        cgd.line([(0, y), (CANVAS, y)], fill=lerp_color((72, 104, 194, 242), (22, 28, 66, 246), y / CANVAS))
    inner = new_canvas()
    inner.paste(cgrad, (0, 0), mask)
    img.alpha_composite(inner)

    # Finger crease lines + star glint on palm
    idraw = ImageDraw.Draw(img)
    idraw.line([(110, 92), (110, 134)], fill=(150, 220, 255, 160), width=4)
    idraw.line([(140, 100), (140, 138)], fill=(180, 180, 255, 150), width=4)
    idraw.line([(168, 112), (168, 144)], fill=(210, 160, 255, 150), width=4)
    draw_star4(idraw, 132, 174, 20, 6, C_WHITE)
    draw_star4(idraw, 132, 174, 12, 3.5, C_CYAN)
    return add_soft_shadow(img), (23, 6)


def make_ibeam():
    img = new_canvas()
    # High-contrast slender crystal I-Beam (visible on both dark and light editors!)
    shape = new_canvas()
    sd = ImageDraw.Draw(shape)
    sd.rounded_rectangle([120, 32, 136, 224], radius=7, fill=C_WHITE)
    sd.rounded_rectangle([84, 24, 172, 42], radius=9, fill=C_WHITE)
    sd.rounded_rectangle([84, 214, 172, 232], radius=9, fill=C_WHITE)
    mask = shape.split()[3]

    rim = new_canvas()
    rim.paste(C_OUTER_DARK, (0, 0), mask.filter(ImageFilter.MaxFilter(11)))
    rim = rim.filter(ImageFilter.GaussianBlur(1.2))
    img.alpha_composite(rim)

    grad = new_canvas()
    gd = ImageDraw.Draw(grad)
    for y in range(CANVAS):
        gd.line([(0, y), (CANVAS, y)], fill=lerp_color(C_CYAN, C_VIOLET, y / CANVAS))
    inner = new_canvas()
    inner.paste(grad, (0, 0), mask)
    img.alpha_composite(inner)

    draw_star4(ImageDraw.Draw(img), 128, 128, 14, 4, C_WHITE)
    return add_soft_shadow(img, radius=6, offset=(2, 3), alpha_scale=0.35), (32, 32)


def make_crosshair():
    img = new_canvas()
    shape = new_canvas()
    sd = ImageDraw.Draw(shape)
    sd.rounded_rectangle([121, 24, 135, 102], radius=6, fill=C_WHITE)
    sd.rounded_rectangle([121, 154, 135, 232], radius=6, fill=C_WHITE)
    sd.rounded_rectangle([24, 121, 102, 135], radius=6, fill=C_WHITE)
    sd.rounded_rectangle([154, 121, 232, 135], radius=6, fill=C_WHITE)
    mask = shape.split()[3]

    rim = new_canvas()
    rim.paste(C_OUTER_DARK, (0, 0), mask.filter(ImageFilter.MaxFilter(9)))
    img.alpha_composite(rim)
    grad = new_canvas()
    for y in range(CANVAS):
        ImageDraw.Draw(grad).line([(0, y), (CANVAS, y)], fill=lerp_color(C_CYAN, C_VIOLET, y / CANVAS))
    inner = new_canvas()
    inner.paste(grad, (0, 0), mask)
    img.alpha_composite(inner)
    d = ImageDraw.Draw(img)
    d.ellipse([120, 120, 136, 136], fill=C_PINK, outline=C_OUTER_DARK, width=3)
    return img, (32, 32)


def make_double_arrow(angle_deg):
    # Horizontal double arrow drawn at 0 deg then rotated
    base = new_canvas()
    pts = [
        (22, 128), (76, 82), (76, 108),
        (180, 108), (180, 82), (234, 128),
        (180, 174), (180, 148), (76, 148), (76, 174)
    ]
    rim = new_canvas()
    ImageDraw.Draw(rim).polygon(pts, fill=C_OUTER_DARK)
    rim = rim.filter(ImageFilter.MaxFilter(11)).filter(ImageFilter.GaussianBlur(1.2))
    base.alpha_composite(rim)

    bmask = Image.new("L", (CANVAS, CANVAS), 0)
    ImageDraw.Draw(bmask).polygon(pts, fill=255)
    bmask = bmask.filter(ImageFilter.MaxFilter(7))
    bgrad = new_canvas()
    for x in range(CANVAS):
        ImageDraw.Draw(bgrad).line([(x, 0), (x, CANVAS)], fill=lerp_color(C_CYAN, C_VIOLET, x / CANVAS))
    border = new_canvas()
    border.paste(bgrad, (0, 0), bmask)
    base.alpha_composite(border)

    inner = new_canvas()
    gradient_fill_polygon(inner, pts, (62, 92, 182, 240), (20, 26, 62, 246))
    base.alpha_composite(inner)
    draw_star4(ImageDraw.Draw(base), 128, 128, 14, 4.5, C_WHITE)

    if angle_deg != 0:
        base = base.rotate(angle_deg, resample=Image.Resampling.BICUBIC)
    return add_soft_shadow(base, radius=8, offset=(3, 4), alpha_scale=0.38), (32, 32)


def make_size_all():
    img = new_canvas()
    h = make_double_arrow(0)[0]
    v = make_double_arrow(90)[0]
    img.alpha_composite(h)
    img.alpha_composite(v)
    draw_star4(ImageDraw.Draw(img), 128, 128, 20, 6, C_WHITE)
    draw_star4(ImageDraw.Draw(img), 128, 128, 12, 3.5, C_CYAN)
    return img, (32, 32)


def make_no():
    img = new_canvas()
    ring = new_canvas()
    rd = ImageDraw.Draw(ring)
    rd.ellipse([40, 40, 216, 216], outline=C_WHITE, width=26)
    rd.line([(68, 68), (188, 188)], fill=C_WHITE, width=26)
    mask = ring.split()[3]

    rim = new_canvas()
    rim.paste(C_OUTER_DARK, (0, 0), mask.filter(ImageFilter.MaxFilter(11)))
    img.alpha_composite(rim)

    grad = new_canvas()
    for y in range(CANVAS):
        ImageDraw.Draw(grad).line([(0, y), (CANVAS, y)], fill=lerp_color(C_RED, C_VIOLET, y / CANVAS))
    inner = new_canvas()
    inner.paste(grad, (0, 0), mask)
    img.alpha_composite(inner)
    return add_soft_shadow(img), (32, 32)


def make_help():
    img = new_canvas()
    draw_starlight_arrow_shape(img, scale=0.88, offset=(0, 0))
    # Starlight badge with '?'
    d = ImageDraw.Draw(img)
    cx, cy, r = 180, 178, 44
    d.ellipse([cx - r - 6, cy - r - 6, cx + r + 6, cy + r + 6], fill=C_OUTER_DARK)
    d.ellipse([cx - r - 2, cy - r - 2, cx + r + 2, cy + r + 2], fill=C_CYAN)
    d.ellipse([cx - r + 4, cy - r + 4, cx + r - 4, cy + r - 4], fill=(28, 36, 82, 245))
    # Crisp '?' glyph
    d.arc([cx - 18, cy - 26, cx + 18, cy + 4], start=190, end=20, fill=C_WHITE, width=9)
    d.line([(cx + 12, cy - 6), (cx, cy + 8)], fill=C_WHITE, width=9)
    d.line([(cx, cy + 6), (cx, cy + 14)], fill=C_WHITE, width=9)
    d.ellipse([cx - 5, cy + 20, cx + 5, cy + 30], fill=C_CYAN)
    return add_soft_shadow(img), (4, 4)


def make_pen():
    img = new_canvas()
    # Sleek starlight stylus nib pointing to top-left (18, 18)
    pts = [(18, 18), (64, 34), (206, 176), (176, 206), (34, 64)]
    rim = new_canvas()
    ImageDraw.Draw(rim).polygon(pts, fill=C_OUTER_DARK)
    rim = rim.filter(ImageFilter.MaxFilter(11)).filter(ImageFilter.GaussianBlur(1.2))
    img.alpha_composite(rim)
    bmask = Image.new("L", (CANVAS, CANVAS), 0)
    ImageDraw.Draw(bmask).polygon(pts, fill=255)
    bmask = bmask.filter(ImageFilter.MaxFilter(7))
    bgrad = new_canvas()
    for y in range(CANVAS):
        ImageDraw.Draw(bgrad).line([(0, y), (CANVAS, y)], fill=lerp_color(C_CYAN, C_PINK, y / CANVAS))
    border = new_canvas()
    border.paste(bgrad, (0, 0), bmask)
    img.alpha_composite(border)
    inner = new_canvas()
    gradient_fill_polygon(inner, pts, (64, 96, 186, 242), (20, 26, 62, 246))
    img.alpha_composite(inner)
    draw_star4(ImageDraw.Draw(img), 124, 124, 18, 5.5, C_WHITE)
    return add_soft_shadow(img), (4, 4)


def draw_spinner_ring(img, cx, cy, radius, phase_deg):
    # Glowing starlight orbital spinner ring + orbiting star
    d = ImageDraw.Draw(img)
    # Dark subtle backing ring
    d.ellipse([cx - radius - 10, cy - radius - 10, cx + radius + 10, cy + radius + 10],
              outline=(10, 14, 34, 165), width=22)
    # 24 arc segments with gradient fade
    segs = 24
    for i in range(segs):
        t = i / segs
        a0 = phase_deg + i * (360 / segs)
        a1 = a0 + (360 / segs) + 2
        col = lerp_color(C_CYAN, C_VIOLET, t) if t < 0.5 else lerp_color(C_VIOLET, C_PINK, (t - 0.5) * 2)
        alpha = int(40 + 215 * (1.0 - t))
        d.arc([cx - radius, cy - radius, cx + radius, cy + radius],
              start=a0, end=a1, fill=(col[0], col[1], col[2], alpha), width=14)
    # Bright leading 4-point star
    rad = math.radians(phase_deg)
    sx = cx + math.cos(rad) * radius
    sy = cy + math.sin(rad) * radius
    draw_star4(d, sx, sy, 22, 6.5, C_WHITE)
    draw_star4(d, sx, sy, 14, 4, C_CYAN)


def make_wait_frames(n=12):
    frames = []
    for i in range(n):
        img = new_canvas()
        phase = i * (360.0 / n)
        draw_spinner_ring(img, 128, 128, 76, phase)
        # Center breathing star
        pulse = 1.0 + 0.18 * math.sin(2 * math.pi * i / n)
        draw_star4(ImageDraw.Draw(img), 128, 128, 30 * pulse, 9 * pulse, C_WHITE)
        draw_star4(ImageDraw.Draw(img), 128, 128, 18 * pulse, 5 * pulse, C_GOLD)
        frames.append(add_soft_shadow(img, radius=8, offset=(3, 4), alpha_scale=0.38))
    return frames, (32, 32)


def make_appstarting_frames(n=12):
    frames = []
    for i in range(n):
        img = new_canvas()
        draw_starlight_arrow_shape(img, scale=0.84, offset=(0, 0))
        phase = i * (360.0 / n)
        draw_spinner_ring(img, 178, 178, 46, phase)
        draw_star4(ImageDraw.Draw(img), 178, 178, 16, 5, C_WHITE)
        frames.append(add_soft_shadow(img, radius=8, offset=(3, 4), alpha_scale=0.38))
    return frames, (4, 4)


def encode_cur(img_256, hotspot):
    small = img_256.resize((SIZE, SIZE), Image.Resampling.LANCZOS)
    buf = io.BytesIO()
    small.save(buf, format="PNG")
    png = buf.getvalue()
    hx, hy = hotspot
    # ICONDIR (6 bytes) + ICONDIRENTRY (16 bytes) + PNG payload
    header = struct.pack("<HHH", 0, 2, 1)  # reserved=0, type=2 (CUR), count=1
    entry = struct.pack("<BBBBHHII", SIZE, SIZE, 0, 0, hx, hy, len(png), 22)
    return header + entry + png


def encode_ani(frames_256, hotspot, jif_rate=4):
    # RIFF 'ACON' animated cursor with 'anih' + LIST 'fram' ('icon' chunks)
    icon_chunks = []
    for f in frames_256:
        cur_bytes = encode_cur(f, hotspot)
        pad = b"\x00" if len(cur_bytes) % 2 else b""
        icon_chunks.append(b"icon" + struct.pack("<I", len(cur_bytes)) + cur_bytes + pad)
    fram_payload = b"fram" + b"".join(icon_chunks)
    fram_list = b"LIST" + struct.pack("<I", len(fram_payload)) + fram_payload

    # anih struct (36 bytes): cbSize, nFrames, nSteps, iWidth, iHeight, iBitCount, nPlanes, iDispRate, bfAttributes
    anih_data = struct.pack("<9I", 36, len(frames_256), len(frames_256), SIZE, SIZE, 32, 1, jif_rate, 1)
    anih_chunk = b"anih" + struct.pack("<I", len(anih_data)) + anih_data

    body = b"ACON" + anih_chunk + fram_list
    return b"RIFF" + struct.pack("<I", len(body)) + body


def main():
    static_specs = {
        "Starlight_Arrow.cur": make_arrow(),
        "Starlight_Help.cur": make_help(),
        "Starlight_IBeam.cur": make_ibeam(),
        "Starlight_Cross.cur": make_crosshair(),
        "Starlight_UpArrow.cur": make_up_arrow(),
        "Starlight_SizeNS.cur": make_double_arrow(90),
        "Starlight_SizeWE.cur": make_double_arrow(0),
        "Starlight_SizeNWSE.cur": make_double_arrow(-45),
        "Starlight_SizeNESW.cur": make_double_arrow(45),
        "Starlight_SizeAll.cur": make_size_all(),
        "Starlight_No.cur": make_no(),
        "Starlight_Hand.cur": make_hand(),
        "Starlight_Pen.cur": make_pen(),
    }

    preview_items = []
    for fname, (img, hot) in static_specs.items():
        path = os.path.join(OUT_DIR, fname)
        with open(path, "wb") as f:
            f.write(encode_cur(img, hot))
        preview_items.append((fname.replace("Starlight_", "").replace(".cur", ""), img.resize((96, 96), Image.Resampling.LANCZOS)))

    wait_frames, wait_hot = make_wait_frames(12)
    with open(os.path.join(OUT_DIR, "Starlight_Wait.ani"), "wb") as f:
        f.write(encode_ani(wait_frames, wait_hot, jif_rate=4))
    preview_items.append(("Wait (ANI)", wait_frames[0].resize((96, 96), Image.Resampling.LANCZOS)))

    app_frames, app_hot = make_appstarting_frames(12)
    with open(os.path.join(OUT_DIR, "Starlight_AppStarting.ani"), "wb") as f:
        f.write(encode_ani(app_frames, app_hot, jif_rate=4))
    preview_items.append(("Working (ANI)", app_frames[0].resize((96, 96), Image.Resampling.LANCZOS)))

    # Build a dual-tone preview sheet (top half dark starlight bg, bottom half light white bg) to verify contrast!
    cols = 5
    rows = math.ceil(len(preview_items) / cols)
    cell_w, cell_h = 150, 140
    sheet = Image.new("RGBA", (cols * cell_w, rows * cell_h), (24, 30, 62, 255))
    sdraw = ImageDraw.Draw(sheet)
    for idx, (label, icon) in enumerate(preview_items):
        r, c = divmod(idx, cols)
        x0, y0 = c * cell_w, r * cell_h
        # Checkerboard dark/light cells so we verify both backgrounds
        bg = (22, 28, 56, 255) if (r + c) % 2 == 0 else (238, 243, 250, 255)
        sdraw.rectangle([x0, y0, x0 + cell_w, y0 + cell_h], fill=bg)
        sheet.alpha_composite(icon, (x0 + (cell_w - 96) // 2, y0 + 12))
    sheet.save(os.path.join(OUT_DIR, "preview.png"))
    print(f"Generated {len(preview_items)} cursors + preview.png in {OUT_DIR}")


if __name__ == "__main__":
    main()
