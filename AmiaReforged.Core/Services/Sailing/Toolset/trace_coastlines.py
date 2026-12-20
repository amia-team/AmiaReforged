"""Trace sailing_map.dds coastlines into world-unit polylines.

Usage (Python 3 with numpy and Pillow):
    python3 trace_coastlines.py path/to/sailing_map.dds coast.json 36
    python3 emit_coastlines.py coast.json ../Charts/ChartCoastlineData.cs ../Navigation/ShipLandData.cs
The last argument of the first command is the frame width in pixels to ignore.

The DDS is stored upside down; NWN flips it on load. We trace the in-game (flipped) view.
In-game pixel (x, y) with y down -> world X = (x + .5) * .8, world Y = 640 - (y + .5) * .8.
"""
import sys, json
import numpy as np
from PIL import Image, ImageFilter

SRC = sys.argv[1]
OUT = sys.argv[2]
im = Image.open(SRC).convert('RGB').transpose(Image.FLIP_TOP_BOTTOM)
a = np.asarray(im).astype(int)
H, W = a.shape[:2]
r, g, b = a[..., 0], a[..., 1], a[..., 2]
land = (r > b + 20).astype(np.uint8) * 255

# Remove the dark frame/vignette: keep only the inner square, then extend it to the edges by
# repeating the inner border, so no coastline is traced along the frame.
B = int(sys.argv[3]) if len(sys.argv) > 3 else 36
inner = land[B:H - B, B:W - B]
# Vignette specks touching the inner border would be stretched into stripes; drop small ones first.
from collections import deque
ih, iw = inner.shape; seen = np.zeros(inner.shape, bool)
blurred_inner = np.asarray(Image.fromarray(inner.astype(np.uint8)).filter(ImageFilter.GaussianBlur(2.0))) > 110
for y0 in range(ih):
    for x0 in range(iw):
        if blurred_inner[y0, x0] and not seen[y0, x0]:
            q = deque([(y0, x0)]); seen[y0, x0] = True; cells = []; edge = False
            while q:
                cy, cx = q.popleft(); cells.append((cy, cx))
                if cy in (0, ih - 1) or cx in (0, iw - 1): edge = True
                for dy, dx in ((1, 0), (-1, 0), (0, 1), (0, -1)):
                    ny, nx = cy + dy, cx + dx
                    if 0 <= ny < ih and 0 <= nx < iw and blurred_inner[ny, nx] and not seen[ny, nx]:
                        seen[ny, nx] = True; q.append((ny, nx))
            if edge and len(cells) < 600:
                ys, xs = zip(*cells); inner[np.array(ys), np.array(xs)] = 0
land = np.pad(inner, B, mode='edge')

def blur(arr, s):
    return np.asarray(Image.fromarray(arr.astype(np.uint8)).filter(ImageFilter.GaussianBlur(s))).astype(float) / 255

def components(mask):
    from collections import deque
    lab = np.zeros(mask.shape, int); n = 0; sizes = {}
    for y in range(H):
        for x in range(W):
            if mask[y, x] and not lab[y, x]:
                n += 1; q = deque([(y, x)]); lab[y, x] = n; c = 0
                while q:
                    cy, cx = q.popleft(); c += 1
                    for dy, dx in ((1, 0), (-1, 0), (0, 1), (0, -1)):
                        ny, nx = cy + dy, cx + dx
                        if 0 <= ny < H and 0 <= nx < W and mask[ny, nx] and not lab[ny, nx]:
                            lab[ny, nx] = n; q.append((ny, nx))
                sizes[n] = c
    return lab, sizes

# Smooth, then drop specks (wave crests) and fill small holes (lakes/specks of water inside land).
base = blur(land, 2.0) > 0.5
lab, sizes = components(base)
base = np.isin(lab, [k for k, v in sizes.items() if v >= 12])
lab, sizes = components(~base)
base = base | np.isin(lab, [k for k, v in sizes.items() if v < 400])
clean = base.astype(np.uint8) * 255

def march(field, level):
    """Marching squares on pixel centres; returns chains of (x, y) in pixel-centre units."""
    f = field
    H, W = f.shape
    segs = []
    def interp(p, q, vp, vq):
        t = (level - vp) / (vq - vp) if vq != vp else .5
        return (p[0] + (q[0] - p[0]) * t, p[1] + (q[1] - p[1]) * t)
    for y in range(H - 1):
        for x in range(W - 1):
            v = (f[y, x], f[y, x + 1], f[y + 1, x + 1], f[y + 1, x])
            idx = sum((1 << i) for i in range(4) if v[i] > level)
            if idx in (0, 15): continue
            c = [(x, y), (x + 1, y), (x + 1, y + 1), (x, y + 1)]
            # edges: 0 top (0-1), 1 right (1-2), 2 bottom (2-3), 3 left (3-0); key them globally
            keys = [('h', x, y), ('v', x + 1, y), ('h', x, y + 1), ('v', x, y)]
            def pt(e):
                i, j = [(0, 1), (1, 2), (2, 3), (3, 0)][e]
                return interp(c[i], c[j], v[i], v[j])
            table = {1: [(3, 0)], 2: [(0, 1)], 3: [(3, 1)], 4: [(1, 2)], 6: [(0, 2)], 7: [(3, 2)], 8: [(2, 3)],
                     9: [(2, 0)], 11: [(2, 1)], 12: [(1, 3)], 13: [(1, 0)], 14: [(0, 3)]}
            if idx in (5, 10):
                centre = sum(v) / 4 > level
                pairs = {5: [(3, 2), (1, 0)] if centre else [(3, 0), (1, 2)],
                         10: [(0, 1), (2, 3)] if centre else [(0, 3), (2, 1)]}[idx]
            else:
                pairs = table[idx]
            for e1, e2 in pairs:
                segs.append(((keys[e1], pt(e1)), (keys[e2], pt(e2))))
    adj = {}
    pos = {}
    for (k1, p1), (k2, p2) in segs:
        adj.setdefault(k1, []).append(k2); adj.setdefault(k2, []).append(k1)
        pos[k1] = p1; pos[k2] = p2
    seen = set(); chains = []
    starts = [k for k, n in adj.items() if len(n) == 1] + list(adj.keys())
    for s in starts:
        if s in seen: continue
        chain = [s]; seen.add(s); prev = None; cur = s
        while True:
            nxt = [n for n in adj[cur] if n != prev and n not in seen]
            if not nxt:
                if len(chain) > 2 and s in adj[cur] and prev is not None: chain.append(s)
                break
            prev, cur = cur, nxt[0]; chain.append(cur); seen.add(cur)
        chains.append([pos[k] for k in chain])
    return chains

def rdp(points, eps):
    if len(points) < 3: return points
    p = np.array(points)
    def rec(i, j):
        if j <= i + 1: return [i]
        a, b = p[i], p[j]; d = b - a; n = np.hypot(*d)
        seg = p[i + 1:j]
        dist = np.abs(np.cross(d, seg - a)) / n if n > 0 else np.hypot(*(seg - a).T)
        k = int(np.argmax(dist))
        if dist[k] > eps: return rec(i, i + 1 + k) + rec(i + 1 + k, j)
        return [i]
    return [points[i] for i in rec(0, len(points) - 1)] + [points[-1]]

def chaikin(points, closed, n=1):
    for _ in range(n):
        out = [] if closed else [points[0]]
        rng = range(len(points) - 1)
        for i in rng:
            p, q = points[i], points[i + 1]
            out += [(.75 * p[0] + .25 * q[0], .75 * p[1] + .25 * q[1]), (.25 * p[0] + .75 * q[0], .25 * p[1] + .75 * q[1])]
        if closed: out.append(out[0])
        else: out.append(points[-1])
        points = out
    return points

def world(p):
    return (round((p[0] + .5) * .8, 2), round(640 - (p[1] + .5) * .8, 2))

layers = [  # (kind, field, level, simplify tolerance in pixels, minimum length in pixels)
    (0, blur(clean, 1.2), .5, .35, 10),   # coastline
    (1, blur(clean, 3.5), .22, .5, 24),   # shallow water
    (2, blur(clean, 7.0), .10, .7, 40),   # outer sounding line
]
LO, HI = (B + 2) * .8, 640 - (B + 2) * .8
def clip(chain):
    """Split a chain into the runs that lie inside the map frame (pixel units)."""
    runs, run = [], []
    for p in chain:
        if B + 2 <= p[0] <= W - B - 3 and B + 2 <= p[1] <= H - B - 3: run.append(p)
        elif run: runs.append(run); run = []
    if run: runs.append(run)
    return runs
lines = []
for kind, field, level, tol, minimum in layers:
  for whole in march(field, level):
    pieces = clip(whole)
    for chain in pieces:
        closed = len(pieces) == 1 and len(chain) > 3 and chain[0] == chain[-1]
        length = sum(np.hypot(chain[i + 1][0] - chain[i][0], chain[i + 1][1] - chain[i][1]) for i in range(len(chain) - 1))
        if length < minimum: continue
        pts = chaikin(rdp(chain, tol), closed, 1)
        w = [world(p) for p in pts]
        xs = [p[0] for p in w]; ys = [p[1] for p in w]
        lines.append({"kind": kind, "closed": closed, "bounds": [min(xs), min(ys), max(xs), max(ys)],
                      "points": [c for p in w for c in p]})
# Collision outline (kind 3): land grown ~2 px (1.6 world units) so hulls stop just offshore. Closed polygons:
# the field is padded with water, so land touching the map edge closes along the edge. Never clipped.
grown = np.asarray(Image.fromarray(clean).filter(ImageFilter.MaxFilter(5)))
field = np.pad(blur(grown, 1.0), 2, constant_values=0)
for chain in march(field, .5):
    chain = [(x - 2, y - 2) for x, y in chain]
    if len(chain) < 4 or chain[0] != chain[-1]: continue
    pts = rdp(chain, .5)
    w = [(min(max(x, 0), 640), min(max(y, 0), 640)) for x, y in (world(p) for p in pts)]
    if len(w) < 4: continue
    xs = [p[0] for p in w]; ys = [p[1] for p in w]
    # Thin slivers reaching the map edge are frame noise stretched outward, not land.
    if (max(xs) - min(xs) < 5 or max(ys) - min(ys) < 5) and (min(xs) <= 1 or min(ys) <= 1 or max(xs) >= 639 or max(ys) >= 639): continue
    lines.append({"kind": 3, "closed": True, "bounds": [min(xs), min(ys), max(xs), max(ys)],
                  "points": [c for p in w for c in p]})
json.dump(lines, open(OUT, 'w'))
counts = {k: sum(1 for l in lines if l['kind'] == k) for k in (0, 1, 2, 3)}
print("lines", counts, "points", sum(len(l['points']) // 2 for l in lines))
Image.fromarray(clean).save(OUT + '.mask.png')
