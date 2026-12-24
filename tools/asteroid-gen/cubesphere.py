"""Cube-sphere layout shared by the mesh and every texture.

Six equal faces are packed 3x2 into one atlas. Unlike latitude/longitude UVs there are no poles, so
nothing pinches and texel density is nearly even. Each face carries a gutter whose texels are evaluated
from the field just past the face edge, so filtering and mipmaps never pull in an unrelated face.

Within a face the parameters are equal angles: ``dir = normalize(c + tan(s)*a + tan(t)*b)`` with s, t in
[-pi/4, pi/4], ``a`` pointing right in the image and ``b`` down it.
"""

from __future__ import annotations

import numpy as np

_X, _Y, _Z = np.eye(3, dtype=np.float32)
# (centre, image-right, image-down), chosen so right x up == outward
FACES = ((_Z, _X, -_Y), (_X, -_Z, -_Y), (-_Z, -_X, -_Y), (-_X, _Z, -_Y), (_Y, _X, _Z), (-_Y, _X, -_Z))
COLS, ROWS = 3, 2
_QUARTER = np.pi / 4


def face_size(map_size: int) -> int:
    """Face edge in texels for a map described by its texel count around the equator."""
    size = map_size // 4
    if size < 64 or size % 64:
        raise ValueError(f"map size must be a multiple of 256, got {map_size}")
    return size


def gutter(size: int) -> int:
    return size // 64


def _directions(face: int, s: np.ndarray, t: np.ndarray) -> np.ndarray:
    c, a, b = FACES[face]
    return normalize(c + np.tan(s)[..., None] * a + np.tan(t)[..., None] * b).astype(np.float32)


def texel_directions(face: int, size: int, y0: int = 0, y1: int | None = None) -> np.ndarray:
    """Unit directions of the texel centres in rows [y0, y1) of a face, gutter included."""
    g = gutter(size)
    angle = ((np.arange(size) + 0.5 - g) / (size - 2 * g) - 0.5) * 2 * _QUARTER
    t, s = np.meshgrid(angle[y0:y1], angle, indexing="ij")
    return _directions(face, s, t)


def locate(u: np.ndarray, size: int) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """(face, row, column) of the texel nearest to each direction."""
    axis = np.argmax(np.abs(u), axis=-1)
    sign = np.take_along_axis(u, axis[..., None], -1)[..., 0] > 0
    # axis x/y/z and sign -> index into FACES
    face = np.array([[3, 1], [5, 4], [2, 0]])[axis, sign.astype(int)]
    c, a, b = (np.array([f[k] for f in FACES])[face] for k in range(3))
    depth = (u * c).sum(-1)
    g = gutter(size)

    def texel(v):
        x = np.arctan((u * v).sum(-1) / depth) / (2 * _QUARTER) + 0.5
        return np.clip(np.floor(g + x * (size - 2 * g)).astype(np.int32), 0, size - 1)

    return face, texel(b), texel(a)


def mesh(segments: int) -> dict:
    """Grid mesh with ``segments`` quads along each face edge.

    ``weld`` maps every vertex to its unique direction: vertices on cube edges are duplicated for their
    UVs but must share one position and one normal.
    """
    n = segments
    angle = (np.arange(n + 1) / n - 0.5) * 2 * _QUARTER
    t, s = np.meshgrid(angle, angle, indexing="ij")
    dirs = np.concatenate([_directions(f, s, t).reshape(-1, 3) for f in range(6)])
    corner = np.arange(n)[:, None] * (n + 1) + np.arange(n)[None, :]
    down, right = corner + n + 1, corner + 1
    quads = np.stack([corner, down, right, right, down, down + 1], -1).reshape(-1, 3)
    faces = np.concatenate([quads + f * (n + 1) ** 2 for f in range(6)]).astype(np.uint32)
    _, first, weld = np.unique(np.round(dirs * 1e5).astype(np.int64), axis=0,
                               return_index=True, return_inverse=True)
    return {"dirs": dirs, "faces": faces, "first": first, "weld": weld.reshape(-1), "segments": n}


def mesh_uv(segments: int, size: int) -> np.ndarray:
    """Atlas UVs of :func:`mesh` (origin top-left)."""
    # The gutter is a fixed fraction of the face, so these UVs fit every texture resolution.
    g = gutter(size) / size
    x = g + (1 - 2 * g) * np.arange(segments + 1) / segments
    v, u = np.meshgrid(x, x, indexing="ij")
    return np.concatenate([np.stack([(f % COLS + u) / COLS, (f // COLS + v) / ROWS], -1).reshape(-1, 2)
                           for f in range(6)]).astype(np.float32)


def upsample(face_values: np.ndarray, size: int) -> np.ndarray:
    """Interpolate one face's (n+1, n+1, k) vertex values to its texels, extrapolating into the gutter."""
    n = face_values.shape[0] - 1
    g = gutter(size)
    x = (np.arange(size) + 0.5 - g) / (size - 2 * g) * n
    i = np.clip(np.floor(x).astype(int), 0, n - 1)
    w = (x - i).astype(np.float32)
    cols = face_values[:, i] * (1 - w)[None, :, None] + face_values[:, i + 1] * w[None, :, None]
    return cols[i] * (1 - w)[:, None, None] + cols[i + 1] * w[:, None, None]


def atlas(faces: np.ndarray) -> np.ndarray:
    """Pack (6, size, size, ...) into the 3x2 atlas image."""
    return np.concatenate([np.concatenate(list(faces[r * COLS:(r + 1) * COLS]), axis=1)
                           for r in range(ROWS)], axis=0)


def normalize(v: np.ndarray) -> np.ndarray:
    return v / np.maximum(np.linalg.norm(v, axis=-1, keepdims=True), 1e-12)
