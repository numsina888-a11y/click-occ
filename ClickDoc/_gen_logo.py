import zlib, struct, math, os

OUT = r"D:\Code\AICoding\spinte\ClickDoc\src\ClickDoc.App"

def png_bytes(w, h, rgba):
    raw = bytearray()
    stride = w * 4
    for y in range(h):
        raw.append(0)  # filter type 0 (None)
        raw += rgba[y * stride:(y + 1) * stride]
    comp = zlib.compress(bytes(raw), 9)

    def chunk(typ, data):
        body = typ + data
        return struct.pack(">I", len(data)) + body + struct.pack(">I", zlib.crc32(body) & 0xFFFFFFFF)

    sig = b"\x89PNG\r\n\x1a\n"
    ihdr = struct.pack(">IIBBBBB", w, h, 8, 6, 0, 0, 0)  # 8-bit RGBA
    return sig + chunk(b"IHDR", ihdr) + chunk(b"IDAT", comp) + chunk(b"IEND", b"")


def inside(x, y, s, c):
    if x < 0 or y < 0 or x >= s or y >= s:
        return False
    if c <= x <= s - c - 1 and c <= y <= s - c - 1:
        return True
    ccx = c if x < c else s - c - 1
    ccy = c if y < c else s - c - 1
    return (x - ccx) ** 2 + (y - ccy) ** 2 <= c * c


def render(size):
    cx = cy = size / 2.0
    outer = size * 0.40
    ring_t = size * 0.075
    dot_r = size * 0.12
    corner = max(2, int(size * 0.22))
    buf = bytearray()
    for y in range(size):
        for x in range(size):
            if not inside(x, y, size, corner):
                buf += b"\x00\x00\x00\x00"
                continue
            # 品牌橙底 #E8590C
            r, g, b = 0xE8, 0x59, 0x0C
            d = math.hypot(x - cx, y - cy)
            if abs(d - outer) <= ring_t / 2.0:
                r, g, b = 255, 255, 255
            elif d <= dot_r:
                r, g, b = 255, 255, 255
            buf += bytes((r, g, b, 255))
    return bytes(buf)


def make_ico(images):
    header = struct.pack("<HHH", 0, 1, len(images))
    dir_entries = b""
    offset = 6 + 16 * len(images)
    for (w, h, png) in images:
        bw = w if w < 256 else 0
        bh = h if h < 256 else 0
        dir_entries += struct.pack("<BBBBHHII", bw, bh, 0, 0, 1, 32, len(png), offset)
        offset += len(png)
    return header + dir_entries + b"".join(png for (_, _, png) in images)


sizes = [256, 128, 96, 64, 48, 32, 16]
imgs = [(s, s, png_bytes(s, s, render(s))) for s in sizes]
ico = make_ico(imgs)
with open(os.path.join(OUT, "logo.ico"), "wb") as f:
    f.write(ico)
print("wrote logo.ico", len(ico), "bytes")

# 矢量版（标题栏 / 文档用）
svg = """<svg xmlns="http://www.w3.org/2000/svg" width="128" height="128" viewBox="0 0 128 128">
  <rect x="6" y="6" width="116" height="116" rx="26" ry="26" fill="#E8590C"/>
  <circle cx="64" cy="64" r="34" fill="none" stroke="#FFFFFF" stroke-width="9"/>
  <circle cx="64" cy="64" r="11" fill="#FFFFFF"/>
</svg>
"""
with open(os.path.join(OUT, "logo.svg"), "w", encoding="utf-8") as f:
    f.write(svg)
print("wrote logo.svg")
