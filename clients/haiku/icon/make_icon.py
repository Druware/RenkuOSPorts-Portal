#!/usr/bin/env python3
"""RenkuPorts Builder icon: a construction barricade with a flasher lamp, as HVIF (Haiku vector icon).

The geometry is defined once below. `make_icon.py [preview dir]` prints the two icon resources (lamp lit = the
app icon, lamp dark = the tray item's off frame) as rdef text to replace the ones in ../Builder.rdef, and writes
lit.svg and dark.svg previews into the preview directory (default: the current one). The previews are decoded back
from the HVIF bytes, so they show what was encoded.

Format (src/libs/icon/flat_icon/FlatIconImporter.cpp): 'ncif', styles, paths, shapes. Coordinates are in a 64x64
space; gradients are defined over x = -64..64 (radial: radius 64) and placed with an affine matrix of float24s.
Python 3, stdlib only.
"""
import math
import os
import struct

# --- encoding --------------------------------------------------------------------------------------------------

def coord(v):
	"""One coordinate: 1 byte (integer -32..95) or 2 bytes (15 bit, 1/102 precision)."""
	v = max(-128.0, min(192.0, v))
	if v == int(v) and -32 <= v <= 95:
		return bytes([int(v) + 32])
	value = int((v + 128.0) * 102.0) | 0x8000
	return bytes([value >> 8, value & 0xFF])


def float24(v):
	bits = struct.unpack("<I", struct.pack("<f", v))[0]
	sign, exponent, mantissa = bits >> 31, ((bits >> 23) & 0xFF) - 127, bits & 0x7FFFFF
	if v == 0 or exponent >= 32 or exponent < -32:
		return b"\0\0\0"
	short = (sign << 23) | ((exponent + 32) << 17) | (mantissa >> 6)
	return bytes([short >> 16, (short >> 8) & 0xFF, short & 0xFF])


def rgba(c):
	return bytes(c) if len(c) == 4 else bytes(c) + b"\xff"


class Icon:
	def __init__(self):
		self.styles, self.paths, self.shapes = [], [], []

	def solid(self, color):
		self.styles.append(b"\x01" + rgba(color))
		return len(self.styles) - 1

	def _gradient(self, kind, matrix, stops):
		data = bytes([2, kind, 1 << 1, len(stops)]) + b"".join(float24(m) for m in matrix)
		for offset, color in stops:
			data += bytes([round(offset * 255)]) + rgba(color)
		self.styles.append(data)
		return len(self.styles) - 1

	def linear(self, p0, p1, stops):
		"""Linear gradient from p0 (offset 0) to p1 (offset 1)."""
		dx, dy = p1[0] - p0[0], p1[1] - p0[1]
		s = math.hypot(dx, dy) / 128.0
		a = math.atan2(dy, dx)
		matrix = (s * math.cos(a), s * math.sin(a), -s * math.sin(a), s * math.cos(a),
			(p0[0] + p1[0]) / 2, (p0[1] + p1[1]) / 2)
		return self._gradient(0, matrix, stops)

	def radial(self, center, rx, ry, stops):
		return self._gradient(1, (rx / 64.0, 0, 0, ry / 64.0, center[0], center[1]), stops)

	def poly(self, points):
		data = bytes([(1 << 1) | (1 << 3), len(points)]) + b"".join(coord(x) + coord(y) for x, y in points)
		self.paths.append(data)
		return len(self.paths) - 1

	def curves(self, nodes):
		"""Closed path of (point, in-control, out-control); the segment i->i+1 uses out[i] and in[i+1]."""
		data = bytes([1 << 1, len(nodes)])
		for node in nodes:
			data += b"".join(coord(x) + coord(y) for x, y in node)
		self.paths.append(data)
		return len(self.paths) - 1

	def ellipse(self, cx, cy, rx, ry):
		k = 0.5523 # Bezier circle constant
		return self.curves([
			((cx, cy - ry), (cx - rx * k, cy - ry), (cx + rx * k, cy - ry)),
			((cx + rx, cy), (cx + rx, cy - ry * k), (cx + rx, cy + ry * k)),
			((cx, cy + ry), (cx + rx * k, cy + ry), (cx - rx * k, cy + ry)),
			((cx - rx, cy), (cx - rx, cy + ry * k), (cx - rx, cy - ry * k))])

	def shape(self, style, paths, stroke=0):
		"""A filled shape, or with stroke > 0 its outline that wide (round joins and caps)."""
		data = bytes([10, style, len(paths)]) + bytes(paths)
		if stroke:
			data += bytes([1 << 4, 1, 23, stroke + 128, 2 | (2 << 4), 4])
		else:
			data += b"\0"
		self.shapes.append(data)

	def data(self):
		return (b"ncif" + bytes([len(self.styles)]) + b"".join(self.styles) + bytes([len(self.paths)])
			+ b"".join(self.paths) + bytes([len(self.shapes)]) + b"".join(self.shapes))


# --- geometry ----------------------------------------------------------------------------------------------------

def clip(subject, convex):
	"""Sutherland-Hodgman: subject polygon clipped to a convex polygon (both clockwise on screen)."""
	def inside(p, a, b):
		return (b[0] - a[0]) * (p[1] - a[1]) - (b[1] - a[1]) * (p[0] - a[0]) >= 0

	def cross(p, q, a, b):
		x1, y1, x2, y2, x3, y3, x4, y4 = *p, *q, *a, *b
		d = (x1 - x2) * (y3 - y4) - (y1 - y2) * (x3 - x4)
		t = ((x1 - x3) * (y3 - y4) - (y1 - y3) * (x3 - x4)) / d
		return (x1 + t * (x2 - x1), y1 + t * (y2 - y1))

	out = subject
	for i in range(len(convex)):
		a, b = convex[i], convex[(i + 1) % len(convex)]
		points, out = out, []
		for j in range(len(points)):
			p, q = points[j], points[(j + 1) % len(points)]
			if inside(q, a, b):
				if not inside(p, a, b):
					out.append(cross(p, q, a, b))
				out.append(q)
			elif inside(p, a, b):
				out.append(cross(p, q, a, b))
	return [(round(x, 2), round(y, 2)) for x, y in out]


OUTLINE = (40, 24, 8)
DEPTH = (4, -3)	# the rail's thickness, going back and to the right

# The top rail: front face corners clockwise from top left, then the top and right end faces.
FRONT = [(4, 33), (54, 27), (54, 37), (4, 43)]
TOP = [(4, 33), (4 + DEPTH[0], 33 + DEPTH[1]), (54 + DEPTH[0], 27 + DEPTH[1]), (54, 27)]
END = [(54, 27), (54 + DEPTH[0], 27 + DEPTH[1]), (54 + DEPTH[0], 37 + DEPTH[1]), (54, 37)]

# A-frame legs, splayed towards the viewer (front) and away (back).
LEGS_BACK = [[(10, 38), (14, 37), (21, 54), (17, 55)], [(48, 33), (52, 32), (59, 50), (55, 51)]]
LEGS_FRONT = [[(8, 41), (13, 40), (8, 60), (3, 60)], [(46, 36), (51, 35), (47, 57), (42, 57)]]


def make(lit):
	icon = Icon()
	shadow = icon.radial((32, 57), 31, 6, [(0, (0, 0, 0, 110)), (1, (0, 0, 0, 0))])
	icon.shape(shadow, [icon.ellipse(32, 57, 31, 6)])

	outline = icon.solid(OUTLINE)
	leg_back = icon.linear((10, 36), (22, 54), [(0, (190, 186, 178)), (1, (120, 114, 104))])
	for leg in LEGS_BACK:
		path = icon.poly(leg)
		icon.shape(leg_back, [path])
		icon.shape(outline, [path], stroke=2)

	# Rail: white reflective face with orange diagonal stripes, light from the top left.
	face = icon.linear((4, 30), (20, 50), [(0, (255, 255, 255)), (1, (214, 214, 210))])
	front = icon.poly(FRONT)
	icon.shape(face, [front])
	orange = icon.linear((4, 28), (20, 52), [(0, (255, 150, 40)), (1, (214, 82, 8))])
	stripes = []
	for x in range(-8, 60, 12):
		band = [(x, 46), (x + 6, 46), (x + 18, 24), (x + 12, 24)]
		piece = clip(band, FRONT)
		if len(piece) >= 3:
			stripes.append(icon.poly(piece))
	icon.shape(orange, stripes)
	top = icon.poly(TOP)
	icon.shape(icon.linear((4, 28), (58, 24), [(0, (255, 255, 255)), (1, (232, 228, 220))]), [top])
	end = icon.poly(END)
	icon.shape(icon.linear((54, 26), (58, 36), [(0, (196, 120, 60)), (1, (140, 70, 20))]), [end])
	icon.shape(outline, [front, top, end], stroke=2)

	leg_front = icon.linear((3, 40), (14, 58), [(0, (236, 234, 228)), (1, (150, 144, 134))])
	for leg in LEGS_FRONT:
		path = icon.poly(leg)
		icon.shape(leg_front, [path])
		icon.shape(outline, [path], stroke=2)

	# Flasher: a black housing on the rail, an amber dome on top.
	housing = icon.poly([(25, 31), (25, 24), (28, 22), (38, 21), (38, 28), (35, 30)])
	icon.shape(icon.linear((25, 22), (38, 30), [(0, (90, 90, 96)), (1, (20, 20, 24))]), [housing])
	icon.shape(outline, [housing], stroke=2)
	if lit:
		glow = icon.radial((31.5, 13), 20, 18, [(0, (255, 220, 80, 200)), (0.45, (255, 170, 20, 90)),
			(1, (255, 150, 0, 0))])
		icon.shape(glow, [icon.ellipse(31.5, 13, 20, 18)])
		dome_stops = [(0, (255, 255, 210)), (0.35, (255, 214, 40)), (1, (230, 120, 0))]
	else:
		dome_stops = [(0, (190, 150, 90)), (0.5, (150, 100, 40)), (1, (96, 58, 16))]
	dome = icon.curves([
		((24, 23), (24, 23), (24, 16)),
		((31.5, 7), (27, 7), (36, 7)),
		((39, 22), (39, 16), (39, 22)),
		((31.5, 24), (36, 24), (27, 24))])
	icon.shape(icon.radial((28.5, 11), 15, 15, dome_stops), [dome])
	icon.shape(outline, [dome], stroke=2)
	shine = icon.ellipse(28, 12, 2, 3)
	icon.shape(icon.solid((255, 255, 255, 200 if lit else 90)), [shine])
	return icon.data()


# --- preview: decode the HVIF bytes into SVG ---------------------------------------------------------------------

class Reader:
	def __init__(self, data):
		self.data, self.pos = data, 0

	def u8(self):
		self.pos += 1
		return self.data[self.pos - 1]

	def take(self, n):
		self.pos += n
		return self.data[self.pos - n:self.pos]

	def coord(self):
		v = self.u8()
		if v & 128:
			return (((v & 127) << 8) | self.u8()) / 102.0 - 128.0
		return v - 32.0

	def float24(self):
		b = self.take(3)
		short = (b[0] << 16) | (b[1] << 8) | b[2]
		if short == 0:
			return 0.0
		bits = ((short >> 23) << 31) | ((((short >> 17) & 0x3F) - 32 + 127) << 23) | ((short & 0x1FFFF) << 6)
		return struct.unpack("<f", struct.pack("<I", bits))[0]


def to_svg(data):
	r = Reader(data)
	assert r.take(4) == b"ncif"
	defs, paints = [], []
	for i in range(r.u8()):
		kind = r.u8()
		if kind == 1:
			c = r.take(4)
			paints.append(("rgb(%d,%d,%d)" % tuple(c[:3]), c[3] / 255))
			continue
		assert kind == 2, kind
		gtype, flags, count = r.u8(), r.u8(), r.u8()
		assert flags == 2
		m = [r.float24() for _ in range(6)]
		stops = "".join('<stop offset="%.3f" stop-color="rgb(%d,%d,%d)" stop-opacity="%.3f"/>'
			% (r.u8() / 255, *r.take(4)[:3], r.data[r.pos - 1] / 255) for _ in range(count))
		matrix = "matrix(%s)" % " ".join("%.4f" % v for v in m)
		if gtype == 0:
			defs.append('<linearGradient id="g%d" gradientUnits="userSpaceOnUse" x1="-64" y1="0" x2="64" y2="0" '
				'gradientTransform="%s">%s</linearGradient>' % (i, matrix, stops))
		else:
			defs.append('<radialGradient id="g%d" gradientUnits="userSpaceOnUse" cx="0" cy="0" r="64" '
				'gradientTransform="%s">%s</radialGradient>' % (i, matrix, stops))
		paints.append(("url(#g%d)" % i, 1))
	paths = []
	for _ in range(r.u8()):
		flags, count = r.u8(), r.u8()
		assert not flags & 4
		if flags & 8:
			pts = [(r.coord(), r.coord()) for _ in range(count)]
			d = "M" + " L".join("%.2f,%.2f" % p for p in pts)
		else:
			nodes = [[(r.coord(), r.coord()) for _ in range(3)] for _ in range(count)]
			d = "M%.2f,%.2f" % nodes[0][0]
			for a, b in zip(nodes, nodes[1:] + nodes[:1]):
				d += " C%.2f,%.2f %.2f,%.2f %.2f,%.2f" % (*a[2], *b[1], *b[0])
		paths.append(d + (" Z" if flags & 2 else ""))
	body = []
	for _ in range(r.u8()):
		assert r.u8() == 10
		style, n = r.u8(), r.u8()
		d = " ".join(paths[r.u8()] for _ in range(n))
		flags = r.u8()
		assert flags in (0, 16), flags
		paint, opacity = paints[style]
		if flags:
			assert r.u8() == 1 and r.u8() == 23
			width, _, _ = r.u8() - 128, r.u8(), r.u8()
			body.append('<path d="%s" fill="none" stroke="%s" stroke-opacity="%.3f" stroke-width="%d" '
				'stroke-linejoin="round" stroke-linecap="round"/>' % (d, paint, opacity, width))
		else:
			body.append('<path d="%s" fill="%s" fill-opacity="%.3f" fill-rule="nonzero"/>' % (d, paint, opacity))
	assert r.pos == len(data), "trailing bytes"
	return ('<svg xmlns="http://www.w3.org/2000/svg" width="256" height="256" viewBox="0 0 64 64"><defs>%s</defs>%s</svg>\n'
		% ("".join(defs), "".join(body)))


def rdef(name, data, resource_id=None):
	head = "resource vector_icon" if resource_id is None else 'resource(%d, "%s") #\'VICN\' array' % (resource_id, name)
	lines = ["\t$\"%s\"" % data[i:i + 32].hex().upper() for i in range(0, len(data), 32)]
	return "%s {\n%s\n};\n" % (head, "\n".join(lines))


if __name__ == "__main__":
	import sys
	out = sys.argv[1] if len(sys.argv) > 1 else "."
	lit, dark = make(True), make(False)
	print("// Generated by icon/make_icon.py; edit the geometry there.")
	print(rdef("app icon", lit))
	print("// The lamp-off frame of the tray item (loaded by name in DeskbarView.cpp).")
	print(rdef("BuilderIconDark", dark, 2), end="")
	for name, data in (("lit", lit), ("dark", dark)):
		with open(os.path.join(out, name + ".svg"), "w") as f:
			f.write(to_svg(data))
	print("lit %d bytes, dark %d bytes" % (len(lit), len(dark)), file=sys.stderr)
