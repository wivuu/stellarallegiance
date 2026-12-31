"""Deterministic asteroid shape field: the single source of randomness.

An asteroid is a star-shaped radial field ``r(u)`` over unit directions ``u`` (radius as a function of
direction, so no overhangs). The mesh and every texture sample this one field, so they cannot drift.

The field is built in the order a real rock is:

  * BODY    : silhouette by kind (see ``_BODY``)
      - rubble    : uneven, dusty, sometimes a two-lobed contact shape
      - fractured : break planes and concave bites with worn edges
      - crystal   : rounded host rock with hexagonal crystals growing out of it
  * CRATERS : many small, few large; bowl + raised rim + ejecta, softened by age
  * ROCK    : chipped faces at three scales, cracks, rock layers and a little fine grain
  * LAVA    : (uranium) the crust is split into plates with molten rock glowing in the gaps
  * DUST    : settles in patches and crater floors, and mutes the rock relief underneath
  * BOULDERS: loose blocks resting on top

Relief shrinks with scale, so large forms carry the shading and fine grain stays subtle. If fine grain is
ever made as steep as the large forms, it hides them and every rock turns into the same noise pattern.

ALL randomness lives in :func:`params_from_seed`.
"""

from __future__ import annotations

import numpy as np

from cubesphere import normalize

# The spectral types (carbonaceous / stony / metallic) plus the resource-class looks the game maps onto
# RockClass. Each is purely a silhouette + material recipe; gameplay meaning lives on the server. See
# shared/AsteroidShapes.cs for the class -> variant-pool binding.
KINDS = ("carbonaceous", "stony", "metallic", "helium3", "uranium", "regolith")

_BODY = {
    "carbonaceous": "rubble", "regolith": "rubble",
    "stony": "fractured", "metallic": "fractured", "uranium": "fractured",
    "helium3": "crystal",
}

# Tones are LINEAR (bake.py sRGB-encodes them), so keep them low or rocks read washed out.
#   rock    : bare host rock          dust : fines settled in hollows
#   mineral : fresh faces, worn edges, veins and crystals; this carries the class colour hardest
#   rough   : roughness of rock / dust / mineral      metal  : metalness of the mineral
#   exposed : how much mineral shows
_MATERIAL = {
    "carbonaceous": dict(rock=(0.030, 0.043, 0.074), dust=(0.050, 0.066, 0.100), mineral=(0.085, 0.125, 0.210),
                         rough=(0.86, 0.96, 0.60), metal=0.0, exposed=0.25),
    "stony":        dict(rock=(0.150, 0.200, 0.135), dust=(0.225, 0.275, 0.190), mineral=(0.420, 0.520, 0.370),
                         rough=(0.78, 0.93, 0.45), metal=0.0, exposed=0.45),
    "metallic":     dict(rock=(0.240, 0.235, 0.230), dust=(0.170, 0.155, 0.140), mineral=(0.560, 0.560, 0.590),
                         rough=(0.55, 0.88, 0.30), metal=0.9, exposed=0.80),
    "uranium":      dict(rock=(0.140, 0.044, 0.010), dust=(0.250, 0.086, 0.018), mineral=(0.460, 0.135, 0.018),
                         rough=(0.70, 0.95, 0.45), metal=0.0, exposed=0.40),
    "helium3":      dict(rock=(0.075, 0.140, 0.170), dust=(0.170, 0.300, 0.345), mineral=(0.300, 0.620, 0.700),
                         rough=(0.70, 0.88, 0.16), metal=0.0, exposed=0.40),
    "regolith":     dict(rock=(0.060, 0.049, 0.039), dust=(0.098, 0.080, 0.062), mineral=(0.135, 0.115, 0.092),
                         rough=(0.90, 0.98, 0.80), metal=0.0, exposed=0.15),
}

_CHIP_SCALES = (3.2, 8.5, 23.0)      # chip cells per unit length, coarse to fine
_BOULDER_SCALES = (7.0, 17.0, 42.0)
_CRATER_REACH = 2.4                  # crater influence, in crater radii


# ---------------------------------------------------------------------------
# Seed -> parameters
# ---------------------------------------------------------------------------

def params_from_seed(
    seed: int,
    *,
    kind: str = "carbonaceous",
    radius: float = 20.0,
    lobes: int = 7,            # rubble: number of broad lumps
    lumpiness: float = 0.35,   # rubble: how uneven the body is
    facets: int = 14,          # fractured: break planes; crystal: number of crystal pairs
    gouges: int = 5,           # fractured: concave bites
    craters: int | None = None,
    rocks: int = 240,          # loose boulders: 240 = normal cover
    rock_amp: float = 0.05,    # loose boulder height: 0.05 = normal
    roughness: float = 0.05,   # fine grain: 0.05 = normal
    tint: tuple[float, float, float] | None = None,
    value: float | None = None,
) -> dict:
    """Derive a fully explicit asteroid description from an integer seed."""
    if kind not in KINDS:
        raise ValueError(f"unknown kind {kind!r}; expected one of {KINDS}")
    rng = np.random.default_rng(int(seed) & 0xFFFFFFFF)
    body = _BODY[kind]
    noise = _noise_params(rng)
    if craters is None:
        craters = 150 if body == "rubble" else 26
    return _to_f32({
        "seed": int(seed),
        "kind": kind,
        "shape": body,
        "radius": float(radius),
        "noise": noise,
        "body": _body_params(rng, noise, body, lobes, lumpiness, facets, gouges),
        "craters": _crater_params(rng, craters, 0.40 if body == "rubble" else 0.24),
        "rock": _rock_params(rng, kind, body, rocks, rock_amp, roughness),
        "colour": _colour_params(rng, kind, tint, value),
    })


def _noise_params(rng) -> dict:
    return {
        "perm": np.tile(rng.permutation(256), 2).astype(np.int32),
        "vec": _random_unit_vectors(rng, 256),
        "point": rng.random((256, 3)),
        "value": rng.random((256, 2)),
        "offset": rng.uniform(0.0, 200.0, (64, 3)),   # one independent region of noise per layer
    }


def _body_params(rng, noise, body, lobes, lumpiness, facets, gouges) -> dict:
    out = {
        "axes": np.array([1.0, rng.uniform(0.76, 0.92), rng.uniform(0.66, 0.84)]),
        "rot": np.linalg.qr(rng.standard_normal((3, 3)))[0],
    }
    if body == "rubble":
        out["lumpiness"] = float(lumpiness)
        out["lobe_dir"] = _random_unit_vectors(rng, lobes)
        out["lobe_amp"] = 0.55 * lumpiness * rng.uniform(-0.6, 1.0, lobes)
        out["lobe_sharp"] = rng.uniform(2.0, 7.0, lobes)
        out["neck_dir"] = _random_unit_vectors(rng, 1)[0]
        # Shallow enough that the convex collision hull still follows the waist.
        out["neck_depth"] = float(rng.uniform(0.12, 0.26) if rng.random() < 0.5 else 0.0)
    elif body == "fractured":
        out["axes"] = out["axes"] * 1.12       # let the planes, not the ellipsoid, set the outline
        out["plane_dir"] = _spread_unit_vectors(rng, facets)
        out["plane_dist"] = rng.uniform(0.60, 0.90, facets)
        # A bite is a sphere outside the rock; the rock stops where a ray enters it.
        size = rng.uniform(0.45, 1.1, gouges)
        out["bite_centre"] = _spread_unit_vectors(rng, gouges) * (size + rng.uniform(0.58, 0.74, gouges))[:, None]
        out["bite_radius"] = size
    else:
        # Pairs: a main crystal and a smaller one leaning beside it. They only just break the surface: the rock
        # carries the shape, and the convex collision hull has no space between tips to bridge.
        main = _spread_unit_vectors(rng, facets)
        lean = normalize(main + 0.30 * _random_unit_vectors(rng, facets))
        axis = np.concatenate([main, lean])
        scale = np.concatenate([rng.uniform(0.7, 1.0, facets), rng.uniform(0.35, 0.65, facets)])
        ground = _host(axis, out, noise)
        normals, dists = [], []
        for a, big, floor in zip(axis, scale, ground):
            side = normalize(np.cross(a, _random_unit_vectors(rng, 1)[0]))
            other = np.cross(a, side)
            width, length = 0.11 * big, floor + 0.065 * big * rng.uniform(0.7, 1.0)
            for k in range(6):
                n = np.cos(k * np.pi / 3) * side + np.sin(k * np.pi / 3) * other
                wall = normalize(n + 0.10 * a)                       # slight taper
                tip = normalize(n + rng.uniform(1.1, 1.7) * a)       # uneven pyramid tip
                normals += [wall, tip]
                dists += [width * rng.uniform(0.85, 1.15) + 0.10 * floor, length * (tip @ a)]
        out["crystal_axis"] = axis
        out["crystal_dir"] = np.array(normals)
        out["crystal_dist"] = np.array(dists)
    return out


def _crater_params(rng, count, largest) -> dict:
    size = np.minimum(0.035 * (rng.random(count) + 1e-3) ** (-1 / 1.9), largest)
    size = np.sort(size)[::-1]      # small craters land on top of big ones
    return {"dir": _random_unit_vectors(rng, count), "size": size,
            "depth": rng.uniform(0.35, 1.0, count), "age": rng.random(count)}


def _rock_params(rng, kind, body, rocks, rock_amp, roughness) -> dict:
    rubble = body == "rubble"
    return {
        "chips": np.array({"rubble": (0.050, 0.024, 0.012), "fractured": (0.070, 0.042, 0.017),
                           "crystal": (0.060, 0.030, 0.014)}[body]),
        "chips_in_dust": np.array((0.35, 0.15, 0.10) if rubble else (0.60, 0.35, 0.20)),
        "crack": 0.010 if rubble else 0.022,
        "layers": 0.011 if kind == "stony" else 0.0,
        "lava": 0.024 if kind == "uranium" else 0.0,         # how deep the molten gaps lie
        "layer_dir": _random_unit_vectors(rng, 1)[0],
        "layer_count": float(rng.uniform(6.0, 10.0)),
        "grain": 0.012 * roughness / 0.05,
        "dust": 0.85 if rubble else 0.35,
        "boulder_cover": np.array((0.10, 0.22, 0.34)) * (1.0 if rubble else 0.4) * rocks / 240,
        "boulder_height": 0.85 * (rock_amp / 0.05) ** 0.4,   # gentle: tall blocks become thorns
    }


def _colour_params(rng, kind, tint, value) -> dict:
    m = _MATERIAL[kind]
    # Colour is the gameplay class identity, so resource kinds only wobble in brightness. Regolith, the
    # common filler, also gets a muted hue lean (grey <-> tan <-> olive) to break up a cloned field.
    spread, warm, green = {"regolith": (0.18, 0.08, 0.05), "metallic": (0.22, 0.16, 0.09)}.get(kind, (0.10, 0.0, 0.0))
    warm, green = rng.uniform(-warm, warm), rng.uniform(-green, green)
    gain = rng.uniform(1 - spread, 1 + spread) * (1.0 if value is None else float(value))
    gain = gain * (1.0 + np.array([warm, green, -warm]))
    add = np.zeros(3) if tint is None else np.asarray(tint, float)
    out = {}
    for name in ("rock", "dust", "mineral"):
        tone = np.array(m[name])
        # The nudge follows each tone's brightness, so it leans the hue without lifting the darks.
        out[name] = (tone * gain + add * tone.max() / 0.3).clip(0.005, 0.95)
    return out | {"rough": np.array(m["rough"]), "metal": m["metal"], "exposed": m["exposed"]}


# ---------------------------------------------------------------------------
# Noise
# ---------------------------------------------------------------------------

def _hash(noise, i):
    p = noise["perm"]
    return p[p[p[i[..., 0] & 255] + (i[..., 1] & 255)] + (i[..., 2] & 255)]


def _cells(noise, p, layer):
    p = p + noise["offset"][layer]
    i = np.floor(p)
    return i.astype(np.int32), (p - i).astype(np.float32)


_CORNERS = np.array([(x, y, z) for x in (0, 1) for y in (0, 1) for z in (0, 1)], np.int32)
_NEIGHBOURS = np.array([(x, y, z) for x in (-1, 0, 1) for y in (-1, 0, 1) for z in (-1, 0, 1)], np.int32)


def gradient_noise(noise, p, layer):
    """Smooth noise, roughly in [-1, 1]."""
    i, f = _cells(noise, p, layer)
    w = f * f * f * (f * (f * 6 - 15) + 10)
    total = np.zeros(f.shape[:-1], np.float32)
    for c in _CORNERS:
        weight = 1.0
        for k in range(3):
            weight = weight * (w[..., k] if c[k] else 1 - w[..., k])
        total += _dot(f - c.astype(np.float32), noise["vec"][_hash(noise, i + c)]) * weight
    return total * 1.6


def fbm(noise, p, layer, octaves, gain=0.5):
    total, amp = 0.0, 1.0
    for k in range(octaves):
        total = total + amp * gradient_noise(noise, p * 2.03 ** k, layer + k)
        amp *= gain
    return total


def _chips(noise, p, layer):
    """Lower envelope of randomly tilted, slightly curved planes: flat faces that meet in hard creases."""
    i, f = _cells(noise, p, layer)
    best = np.full(f.shape[:-1], 9.0, np.float32)
    for c in _NEIGHBOURS:
        h = _hash(noise, i + c)
        q = f - c.astype(np.float32) - noise["point"][h]
        np.minimum(best, 0.75 * _dot(q, noise["vec"][(h * 7 + 3) & 255]) + 0.55 * _dot(q, q)
                   + 0.25 * noise["value"][h, 0], out=best)
    return best - 0.35


def _plates(noise, p, layer):
    """Distance to the nearest border between irregular plates, in cells (0 on the border)."""
    i, f = _cells(noise, p, layer)
    to = [c.astype(np.float32) + noise["point"][_hash(noise, i + c)] - f for c in _NEIGHBOURS]
    near, first = np.full(f.shape[:-1], 9.0, np.float32), np.zeros_like(f)
    for v in to:
        d = _dot(v, v)
        first = np.where((d < near)[..., None], v, first)
        near = np.minimum(near, d)
    border = np.full(f.shape[:-1], 9.0, np.float32)
    for v in to:
        across = v - first
        gap = np.sqrt(_dot(across, across))
        np.minimum(border, np.where(gap > 1e-4, 0.5 * _dot(v + first, across) / np.maximum(gap, 1e-4), 9.0), out=border)
    return border


def _lava(noise, pos):
    """(molten, heat): where the crust is open, and how brightly it glows there and just beside it."""
    q = pos + 0.07 * np.stack([gradient_noise(noise, pos * 4.5, 58 + k) for k in range(3)], -1)
    hot = smoothstep(-0.50, 0.25, fbm(noise, pos * 1.5, 61, 2))        # some regions have long cooled
    wide = _plates(noise, q * 2.7, 63)
    fine = _plates(noise, q * 7.5, 57)
    churn = fbm(noise, pos * 13, 55, 3)
    width = (0.012 + 0.070 * hot * hot) * (1 + 0.7 * churn)            # ragged banks
    main = (1 - smoothstep(0.25 * width, width, wide)) * smoothstep(0.02, 0.35, hot)
    small = (1 - smoothstep(0.01, 0.055, fine)) * smoothstep(0.45, 0.95, hot)
    molten = np.maximum(main, 0.6 * small)
    skin = smoothstep(0.05, 0.45, gradient_noise(noise, pos * 24, 60))  # rafts of crust cooling on top
    spill = np.exp(-wide / 0.07) * hot                                 # light on the crust next to a gap
    glow = molten * (0.35 + 0.50 * hot) * (1 + 0.45 * churn) * (1 - 0.6 * skin)
    return molten, np.clip(np.maximum(glow, 0.30 * spill), 0, 1)


def _boulders(noise, p, layer, cover):
    """Height of scattered, partly flattened blocks (0 where there are none)."""
    i, f = _cells(noise, p, layer)
    top = np.zeros(f.shape[:-1], np.float32)
    for c in _NEIGHBOURS:
        h = _hash(noise, i + c)
        hit = np.nonzero(noise["value"][h, 1] < cover)[0]
        if not len(hit):
            continue
        h = h[hit]
        q = f[hit] - c.astype(np.float32) - noise["point"][h]
        size = 0.16 + 0.34 * noise["value"][h, 0] ** 2
        e = np.sqrt(_dot(q, q) + 1.3 * _dot(q, noise["vec"][(h * 5 + 1) & 255]) ** 2) / size
        e = np.maximum(e, 1.25 * np.abs(_dot(q, noise["vec"][(h * 11 + 7) & 255])) / size + 0.25)
        top[hit] = np.maximum(top[hit], size * np.sqrt(np.clip(1 - e * e, 0, 1)))
    return top


# ---------------------------------------------------------------------------
# Field evaluation
# ---------------------------------------------------------------------------

def _ellipsoid(u, b, noise, amount):
    """(warped directions, radius) of the stretched ball every body starts from."""
    warp = np.stack([fbm(noise, u * 1.6, 3 * k, 3) for k in range(3)], -1)
    q = normalize(u + amount * warp)
    return q, 1 / np.linalg.norm((q @ b["rot"]) / b["axes"], axis=-1)


def _host(u, b, noise):
    """Radius of the rounded rock that crystals grow out of."""
    return 0.92 * _ellipsoid(u, b, noise, 0.10)[1] * (1 + 0.12 * fbm(noise, u * 1.6, 9, 3))


def _body(u, p):
    """(radius, crystal mask) of the bare silhouette."""
    b, noise = p["body"], p["noise"]
    if p["shape"] == "crystal":
        r = _host(u, b, noise)
        # each crystal is an intersection of half-spaces; the rock is the union of host and crystals
        inv = np.maximum(u @ b["crystal_dir"].T, 1e-3) / b["crystal_dist"]
        tip = 1 / inv.reshape(*inv.shape[:-1], -1, 12).max(-1)
        tip = np.where(u @ b["crystal_axis"].T > 0.3, tip, 0).max(-1)     # the far side is open
        return np.maximum(r, tip), smoothstep(0.0, 0.02, tip - r)
    q, r = _ellipsoid(u, b, noise, {"rubble": 0.16, "fractured": 0.07}[p["shape"]])
    if p["shape"] == "rubble":
        r = r * (1 + 0.45 * b["lumpiness"] * fbm(noise, u * 1.25, 9, 3))
        r = r + (b["lobe_amp"] * np.exp(b["lobe_sharp"] * (q @ b["lobe_dir"].T - 1))).sum(-1)
        r = r * (1 - b["neck_depth"] * np.exp(-((q @ b["neck_dir"] - 0.12) / 0.26) ** 2))
    else:
        # soft minimum over the planes gives slightly worn edges
        k = 60.0
        inv = np.maximum(q @ b["plane_dir"].T, 0.02) / b["plane_dist"]
        total = np.exp(k * (np.minimum(inv, 2.0) - 1)).sum(-1) + np.exp(k * (1 / r - 1))
        r = 1 / (np.log(total) / k + 1)
        along = q @ b["bite_centre"].T
        inside = along ** 2 - (b["bite_centre"] ** 2).sum(-1) + b["bite_radius"] ** 2
        enter = np.where((inside > 0) & (along > 0), along - np.sqrt(np.maximum(inside, 0)), 9.0)
        r = np.minimum(r, enter.min(-1))
        r = r * (1 + 0.04 * fbm(noise, u * 1.8, 9, 3))
    return r, np.zeros_like(r)


def _apply_craters(u, r, crystal, p, ragged):
    c = p["craters"]
    fresh, floor = np.zeros_like(r), np.zeros_like(r)
    # Skip craters that cannot reach this batch of directions.
    centre = normalize(u.mean(0))
    spread = np.arccos(np.clip((u @ centre).min(), -1, 1))
    gap = np.arccos(np.clip(c["dir"] @ centre, -1, 1))
    for k in np.nonzero(gap < spread + _CRATER_REACH * c["size"])[0]:
        size, age = float(c["size"][k]), float(c["age"][k])
        near = np.nonzero(u @ c["dir"][k] > np.cos(_CRATER_REACH * size))[0]
        if not len(near):
            continue
        x = np.arccos(np.clip(u[near] @ c["dir"][k], -1, 1)) / size * (1 + 0.13 * ragged[near])
        depth = 0.30 * size * float(c["depth"][k]) * (1 - 0.55 * age)
        bowl = np.where(x < 1, x * x - 1, 0.08 * np.exp(-2.5 * np.maximum(x - 1, 0)) * smoothstep(1.0, 1.15, x))
        rim = 0.24 * np.exp(-((x - 1.02) / (0.13 + 0.16 * age)) ** 2)
        r[near] += depth * (bowl + rim) * smoothstep(_CRATER_REACH, 1.8, x) * (1 - crystal[near])
        erase = np.minimum(x, 1)
        fresh[near] = np.maximum(fresh[near] * erase, (1 - age) * smoothstep(1.9, 0.9, x))
        floor[near] = np.maximum(floor[near] * erase, smoothstep(0.75, 0.2, x) * (0.4 + 0.6 * age))
    return fresh, floor


def evaluate(u: np.ndarray, p: dict) -> dict:
    """Evaluate the field at unit directions ``u`` (N, 3), in units of the asteroid radius.

    Returns ``r`` plus the surface signals the material needs, each (N,): ``relief`` (height above the
    cratered body), ``dust``, ``fresh``, ``crack``, ``boulder``, ``crystal``, ``heat`` (glow of
    molten rock) and ``tone`` / ``speckle`` / ``vein`` colour noise.
    """
    u = np.asarray(u, np.float32)
    noise, rock = p["noise"], p["rock"]
    r, crystal = _body(u, p)
    fresh, floor = _apply_craters(u, r, crystal, p, fbm(noise, u * 9, 12, 3))

    pos = u * r[..., None]
    patches = smoothstep(-0.25, 0.35, fbm(noise, u * 2.2, 15, 4))
    dust = np.clip(np.maximum(floor, patches * rock["dust"]), 0, 1) * (1 - crystal)
    bare = 1 - dust

    warped = pos + 0.05 * np.stack([fbm(noise, pos * 5, 18 + 3 * k, 3) for k in range(3)], -1)
    relief = np.zeros_like(r)
    for k, scale in enumerate(_CHIP_SCALES):
        keep = rock["chips_in_dust"][k]
        relief += rock["chips"][k] * _chips(noise, warped * scale, 27 + k) * (keep + (1 - keep) * bare)

    line = 1 - 2 * np.abs(gradient_noise(noise, warped * 3.1, 30))
    crack = smoothstep(0.93, 1.0, line) * smoothstep(-0.1, 0.3, gradient_noise(noise, pos * 2, 31)) * bare
    relief -= rock["crack"] * crack

    if rock["layers"]:
        # Uneven spacing, and only where the rock happens to split along its bedding.
        band = warped @ rock["layer_dir"] * rock["layer_count"] + 1.3 * fbm(noise, pos * 1.7, 32, 2)
        band = band - np.floor(band)
        shown = smoothstep(-0.05, 0.4, gradient_noise(noise, pos * 1.5, 34))
        relief += rock["layers"] * (smoothstep(0, 0.75, band) - smoothstep(0.8, 1, band)) * bare * shown

    relief += rock["grain"] * fbm(noise, pos * 14, 35, 6, 0.48) * (0.35 + 0.65 * bare)
    relief *= 1 - 0.93 * crystal        # crystal faces stay nearly flat

    boulder = np.zeros_like(r)
    for k, scale in enumerate(_BOULDER_SCALES):
        top = _boulders(noise, pos * scale, 42 + k, rock["boulder_cover"][k])
        np.maximum(boulder, top / scale * (0.55 + 0.6 * dust), out=boulder)
    boulder *= rock["boulder_height"] * (1 - crystal)

    heat = np.zeros_like(r)
    if rock["lava"]:
        molten, heat = _lava(noise, pos)
        relief = relief * (1 - 0.85 * molten) - rock["lava"] * molten
        boulder *= 1 - molten
        dust *= 1 - molten

    vein = smoothstep(0.80, 0.97, 1 - 2 * np.abs(fbm(noise, pos * 2.6, 45, 3)))
    return {
        "r": r + relief + boulder, "relief": relief + boulder, "dust": dust, "fresh": fresh, "crack": crack,
        "boulder": smoothstep(0, 0.004, boulder), "crystal": crystal,
        "tone": fbm(noise, pos * 2.3, 48, 5), "speckle": fbm(noise, pos * 11, 53, 4), "vein": vein,
        "heat": heat,
    }


# ---------------------------------------------------------------------------
# Utilities
# ---------------------------------------------------------------------------

def smoothstep(a, b, x):
    t = np.clip((x - a) / (b - a), 0, 1)
    return t * t * (3 - 2 * t)


def params_to_jsonable(p: dict) -> dict:
    def conv(x):
        if isinstance(x, dict):
            return {k: conv(v) for k, v in x.items()}
        if isinstance(x, np.ndarray):
            return x.tolist()
        if isinstance(x, np.floating):
            return float(x)
        return x
    return {k: conv(v) for k, v in p.items() if k != "noise"}   # noise tables are bulk, and follow from the seed


def _to_f32(p):
    if isinstance(p, dict):
        return {k: _to_f32(v) for k, v in p.items()}
    if isinstance(p, np.ndarray) and p.dtype.kind == "f":
        return p.astype(np.float32)
    return p


def _dot(a, b):
    return np.einsum("...i,...i->...", a, b)


def _random_unit_vectors(rng: np.random.Generator, n: int) -> np.ndarray:
    return normalize(rng.standard_normal((n, 3)))


def _spread_unit_vectors(rng: np.random.Generator, n: int) -> np.ndarray:
    """Random directions that avoid crowding: each is the loneliest of several candidates."""
    out = [_random_unit_vectors(rng, 1)[0]]
    while len(out) < n:
        candidates = _random_unit_vectors(rng, 6)
        out.append(candidates[np.argmin((candidates @ np.array(out).T).max(-1))])
    return np.array(out[:n])
