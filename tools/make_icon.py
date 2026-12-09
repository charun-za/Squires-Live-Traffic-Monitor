"""Draw the program's icon and write it as app.ico in the project folder.

    py -3 tools/make_icon.py

The icon is three bars of a traffic chart, in the first three device colours
(green, blue, orange), on a dark rounded square. It is drawn here in code,
at each size Windows asks for, so there is no image file to edit by hand and
nothing beyond the standard library is needed. app.ico is used for the tray
icon, the packaged server (.exe) and the desktop viewer.
"""
import os
import struct

SIZES = (16, 20, 24, 32, 40, 48, 64)
BACKGROUND = (0x19, 0x19, 0x19)
BARS = (((0x0A, 0xAC, 0x23), 0.50), ((0x33, 0x8C, 0xED), 0.86), ((0xE7, 0x66, 0x24), 0.66))   # colour, height
SAMPLES = 4                                 # each pixel is averaged from SAMPLES x SAMPLES points, for smooth edges


def colour_at(x, y):
    """The icon as a formula: (r, g, b, alpha) at a point, with x and y from 0 to 1."""
    radius = 0.2                            # rounded corners of the background square
    cx, cy = min(max(x, radius), 1 - radius), min(max(y, radius), 1 - radius)
    if (x - cx) ** 2 + (y - cy) ** 2 > radius ** 2:
        return 0, 0, 0, 0                   # outside the rounded square: transparent
    margin, gap, floor = 0.17, 0.07, 0.83   # bars stand on a baseline at `floor`
    width = (1 - 2 * margin - gap * (len(BARS) - 1)) / len(BARS)
    for index, (colour, height) in enumerate(BARS):
        left = margin + index * (width + gap)
        if left <= x < left + width and floor - height * (floor - margin) <= y < floor:
            return (*colour, 255)
    return (*BACKGROUND, 255)


def image(size):
    """One icon image: a 32-bit bitmap in the layout the .ico format wants."""
    rows = []
    for py in range(size):
        row = bytearray()
        for px in range(size):
            total = [0, 0, 0, 0]
            for sy in range(SAMPLES):
                for sx in range(SAMPLES):
                    r, g, b, a = colour_at((px + (sx + 0.5) / SAMPLES) / size, (py + (sy + 0.5) / SAMPLES) / size)
                    total[0] += r * a
                    total[1] += g * a
                    total[2] += b * a
                    total[3] += a
            alpha = total[3] // (SAMPLES * SAMPLES)
            r, g, b = (round(channel / total[3]) for channel in total[:3]) if total[3] else (0, 0, 0)
            row += bytes((b, g, r, alpha))  # stored blue, green, red, alpha
        rows.append(bytes(row))
    pixels = b"".join(reversed(rows))       # bitmaps are stored bottom row first
    mask_row = bytes(((size + 31) // 32) * 4)   # the old 1-bit mask: all zero, the alpha channel does the work
    header = struct.pack("<IiiHHIIiiII", 40, size, size * 2, 1, 32, 0, len(pixels), 0, 0, 0, 0)
    return header + pixels + mask_row * size


def main():
    images = [image(size) for size in SIZES]
    out = bytearray(struct.pack("<HHH", 0, 1, len(images)))
    offset = 6 + 16 * len(images)
    for size, data in zip(SIZES, images):
        out += struct.pack("<BBBBHHII", size, size, 0, 0, 1, 32, len(data), offset)
        offset += len(data)
    for data in images:
        out += data
    path = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "app.ico")
    with open(path, "wb") as fh:
        fh.write(out)
    print(f"wrote {path}: {len(SIZES)} sizes, {len(out)} bytes")


if __name__ == "__main__":
    main()
