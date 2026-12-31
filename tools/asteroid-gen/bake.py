"""Bake the cube-sphere mesh and its texture atlases from the shape field.

  * tangent-space normal map (high res), encoded against the mesh's own interpolated normals and
    tangents. OpenGL / +Y convention.
  * albedo (sRGB) and ORM (R = ambient occlusion, G = roughness, B = metalness), mid res. Dust, worn
    edges and exposed mineral are placed from the shape: slope, curvature, crater age.
  * glow (sRGB), the light of molten rock, only for kinds that have lava.
  * height (16-bit), the relief on top of the body, as an optional sidecar.
"""

from __future__ import annotations

from concurrent.futures import ThreadPoolExecutor

import numpy as np
from PIL import Image

import cubesphere as cs
import shapefield
from shapefield import smoothstep

_HEIGHT_SCALE = 0.18                 # relief (asteroid radii) that fills half the height map's range
_BLOCK = 32                          # rows per work item: keeps the noise working set in cache
_AZIMUTHS = 8
_RINGS = (0.006, 0.014, 0.03, 0.065, 0.14, 0.28)    # occlusion / curvature sample distances


def bake(params: dict, segments: int, map_size: int, tex_size: int, jobs: int = 1) -> dict:
    """Return ``mesh`` arrays and the ``normal`` / ``albedo`` / ``orm`` / ``height`` images, plus
    ``glow`` (None unless the rock has lava)."""
    size, tex = cs.face_size(map_size), cs.face_size(tex_size)
    if size % tex:
        raise ValueError(f"map size {map_size} must be a multiple of texture size {tex_size}")
    with ThreadPoolExecutor(max(1, jobs)) as pool:
        run = pool.map
        mesh = _mesh(params, segments, size, run)
        field = _field(params, size, run)
        normals = np.stack(list(run(lambda f: _face_normals(field["r"][f], f, size), range(6))))
        normal = np.stack(list(run(lambda f: _encode_normals(normals[f], mesh, f, size), range(6))))
        k = size // tex
        small = {name: _shrink(a, k) for name, a in field.items()}
        surface = list(run(lambda f: _surface(params["colour"], small, cs.normalize(_shrink(normals, k)[f]), f, tex),
                           range(6)))
    albedo, orm = (cs.atlas(np.stack(maps)) for maps in zip(*surface))
    glow = _to_u8(_linear_to_srgb(_glow(cs.atlas(small["heat"])))) if params["rock"]["lava"] else None
    height = np.clip(cs.atlas(small["relief"]) / _HEIGHT_SCALE * 0.5 + 0.5, 0, 1)
    return {
        "mesh": mesh,
        "normal": Image.fromarray(cs.atlas(normal), "RGB"),
        "albedo": Image.fromarray(albedo, "RGB"),
        "orm": Image.fromarray(orm, "RGB"),
        "glow": None if glow is None else Image.fromarray(glow, "RGB"),
        "height": Image.fromarray((height * 65535.0 + 0.5).astype(np.uint16)),
    }


# ---------------------------------------------------------------------------
# Geometry
# ---------------------------------------------------------------------------

def _mesh(params, segments, size, run) -> dict:
    grid = cs.mesh(segments)
    dirs, weld = grid["dirs"][grid["first"]], grid["weld"]
    # Average the field over each vertex's own patch, or relief finer than the mesh would alias into spikes.
    side = cs.normalize(np.cross(dirs, np.array([0.31, 0.83, 0.46], np.float32)))
    up = np.cross(dirs, side)
    reach = np.pi / 2 / segments * 0.5
    samples = [dirs] + [cs.normalize(dirs + reach * (np.cos(a) * side + np.sin(a) * up)).astype(np.float32)
                        for a in np.arange(8) * np.pi / 4]
    blocks = [(s, i) for s in samples for i in range(0, len(dirs), 20000)]
    values = list(run(lambda b: shapefield.evaluate(b[0][b[1]:b[1] + 20000], params)["r"], blocks))
    r = np.concatenate(values).reshape(len(samples), -1).mean(0)

    unique = dirs * r[:, None]
    faces = weld[grid["faces"]]
    corner = unique[faces]
    area = np.cross(corner[:, 1] - corner[:, 0], corner[:, 2] - corner[:, 0])
    normal = np.zeros_like(unique)
    for k in range(3):
        np.add.at(normal, faces[:, k], area)
    normal = cs.normalize(normal)[weld]

    right = np.repeat(np.stack([a for _, a, _ in cs.FACES]), (segments + 1) ** 2, axis=0)
    right = right - (right * grid["dirs"]).sum(-1, keepdims=True) * grid["dirs"]
    tangent = cs.normalize(right - (right * normal).sum(-1, keepdims=True) * normal)
    return {
        "position": (unique[weld] * params["radius"]).astype(np.float32),
        "normal": normal.astype(np.float32),
        # every face is laid out so that normal x tangent points up the image: handedness +1
        "tangent": np.concatenate([tangent, np.ones((len(tangent), 1))], -1).astype(np.float32),
        "uv": cs.mesh_uv(segments, size),
        "faces": grid["faces"],
    }


def _field(params, size, run) -> dict:
    jobs = [(f, y) for f in range(6) for y in range(0, size, _BLOCK)]
    out: dict[str, np.ndarray] = {}

    def block(job):
        f, y = job
        return shapefield.evaluate(cs.texel_directions(f, size, y, y + _BLOCK).reshape(-1, 3), params)

    for (f, y), values in zip(jobs, run(block, jobs)):
        for name, v in values.items():
            if name not in out:
                out[name] = np.empty((6, size, size), np.float32)
            out[name][f, y:y + _BLOCK] = v.reshape(-1, size)
    return out


def _face_normals(r, face, size):
    pos = cs.texel_directions(face, size) * r[..., None]
    down, right = np.gradient(pos, axis=0), np.gradient(pos, axis=1)
    return cs.normalize(np.cross(down, right)).astype(np.float32)


def _encode_normals(normals, mesh, face, size):
    n = int(round((len(mesh["position"]) / 6) ** 0.5))
    part = slice(face * n * n, (face + 1) * n * n)
    axis_n = cs.normalize(cs.upsample(mesh["normal"][part].reshape(n, n, 3), size))
    axis_t = cs.upsample(mesh["tangent"][part, :3].reshape(n, n, 3), size)
    axis_t = cs.normalize(axis_t - (axis_t * axis_n).sum(-1, keepdims=True) * axis_n)
    axis_b = np.cross(axis_n, axis_t)
    ts = np.stack([(normals * a).sum(-1) for a in (axis_t, axis_b, axis_n)], -1)
    ts[..., 2] = np.maximum(ts[..., 2], 0.05)
    return _to_u8(cs.normalize(ts) * 0.5 + 0.5)


# ---------------------------------------------------------------------------
# Material
# ---------------------------------------------------------------------------

def _shape_signals(r, normals, face, size):
    """Ambient occlusion, curvature (+ edge / - hollow) and slope, from rings of nearby surface points."""
    u = cs.texel_directions(face, size)
    pos = u * r[face][..., None]
    side = cs.normalize(np.cross(u, np.where(np.abs(u[..., 1:2]) < 0.9, np.float32([0, 1, 0]), np.float32([1, 0, 0]))))
    up = np.cross(u, side)
    horizon = np.zeros((_AZIMUTHS, *u.shape[:2]), np.float32)
    bend = np.zeros((len(_RINGS), *u.shape[:2]), np.float32)
    tilt = np.zeros_like(u)
    for a in range(_AZIMUTHS):
        way = np.cos(a * 2 * np.pi / _AZIMUTHS + 0.3) * side + np.sin(a * 2 * np.pi / _AZIMUTHS + 0.3) * up
        for k, ring in enumerate(_RINGS):
            v = cs.normalize(u + ring * way)
            there = r[cs.locate(v, size)]
            step = v * there[..., None] - pos
            rise = (step * normals).sum(-1) / np.linalg.norm(step, axis=-1)
            np.maximum(horizon[a], rise * (1 - 0.8 * ring / _RINGS[-1]), out=horizon[a])
            bend[k] -= rise / _AZIMUTHS
            if k == 4:
                tilt += (there / (ring * _AZIMUTHS / 2))[..., None] * way
    ao = np.clip(1 - 1.25 * (horizon ** 1.3).mean(0), 0.06, 1)
    curve = np.clip(3.0 * bend[1], -1, 1) * 0.5 + np.clip(3.0 * bend[3] - 0.1, -1, 1) * 0.5
    broad = cs.normalize(u - tilt / r[face][..., None])
    return ao, curve, 1 - np.clip((normals * broad).sum(-1), 0, 1)


def _glow(heat):
    """Emitted light (linear) of molten rock: dull red at the edges, orange, then yellow where it is hottest."""
    stops = (0.0, 0.16, 0.45, 0.75, 1.0)
    tones = np.array([(0, 0, 0), (0.070, 0.007, 0), (0.50, 0.055, 0.002), (0.95, 0.19, 0.010), (1.0, 0.38, 0.045)])
    return np.stack([np.interp(heat, stops, tones[:, k]) for k in range(3)], -1)


def _surface(colour, field, normals, face, size):
    f = {name: a[face] for name, a in field.items()}
    ao, curve, slope = _shape_signals(field["r"], normals, face, size)
    tone, speckle, crystal = f["tone"], f["speckle"], f["crystal"]
    edge, hollow = np.clip(curve, 0, 1), np.clip(-curve, 0, 1)

    # Dust slides off steep faces and boulders and collects in hollows.
    dust = f["dust"] * smoothstep(0.45, 0.12, slope) * (1 - 0.75 * f["boulder"]) + 0.5 * hollow * (1 - crystal)
    dust = np.clip(dust, 0, 1)
    mineral = f["vein"] * smoothstep(-0.15, 0.25, tone) + 0.75 * edge + 0.45 * f["fresh"] + 0.25 * smoothstep(0.1, 0.5, tone)
    mineral = np.clip(colour["exposed"] * mineral, 0, 1) * (1 - 0.65 * dust)
    mineral = np.maximum(mineral, crystal * np.clip(0.45 + 0.35 * tone, 0, 1))

    c = colour["rock"] * (1 + 0.32 * tone + 0.22 * speckle)[..., None]
    c = _mix(c, colour["mineral"], mineral)
    c = _mix(c, colour["dust"] * (1 + 0.15 * tone + 0.08 * speckle)[..., None], 0.85 * dust)
    c = c * ((1 + 0.22 * curve) * (1 - 0.45 * f["crack"]) * (0.72 + 0.28 * ao))[..., None]

    rock_rough, dust_rough, mineral_rough = colour["rough"]
    rough = rock_rough + (mineral_rough - rock_rough) * mineral
    rough = np.clip(rough + (dust_rough - rough) * dust + 0.07 * speckle, 0.08, 1)
    return _to_u8(_linear_to_srgb(c)), _to_u8(np.stack([ao, rough, colour["metal"] * mineral], -1))


# ---------------------------------------------------------------------------
# Utilities
# ---------------------------------------------------------------------------

def _shrink(a, k):
    """Average k x k texel blocks of (6, size, size, ...)."""
    if k == 1:
        return a
    n = a.shape[1] // k
    return a.reshape(6, n, k, n, k, *a.shape[3:]).mean((2, 4))


def _mix(a, b, t):
    return a + (b - a) * t[..., None]


def _to_u8(x):
    return np.clip(x * 255.0 + 0.5, 0, 255).astype(np.uint8)


def _linear_to_srgb(c):
    c = np.clip(c, 0.0, 1.0)
    return np.where(c <= 0.0031308, c * 12.92, 1.055 * np.power(c, 1 / 2.4) - 0.055)
