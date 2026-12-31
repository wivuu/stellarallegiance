"""Assemble a Godot-ready GLB from a baked mesh and its PBR textures.

The mesh carries POSITION, NORMAL (its own smooth normals), TEXCOORD_0 (cube-sphere atlas, see
cubesphere.py) and TANGENT. bake.py encodes the normal map against exactly these normals and tangents.

These textures are embedded as PNGs and bound to a standard glTF metallic-roughness material, so
importing the .glb into Godot "just works":
  * normalTexture          <- normal map (high res)
  * baseColorTexture       <- albedo (sRGB)
  * metallicRoughnessTexture / occlusionTexture <- the ORM map (R=AO, G=roughness, B=metal)
  * emissiveTexture        <- glow (sRGB), only on rocks with lava

The height map is NOT embedded (glTF has no standard displacement slot); it is an optional sidecar PNG.
"""

from __future__ import annotations

import io

import pygltflib
from PIL import Image

FLOAT = pygltflib.FLOAT
UINT = pygltflib.UNSIGNED_INT
ARRAY_BUFFER = pygltflib.ARRAY_BUFFER
ELEMENT_ARRAY_BUFFER = pygltflib.ELEMENT_ARRAY_BUFFER


def build_glb(params: dict, mesh: dict, normal_png: Image.Image, albedo_png: Image.Image,
              orm_png: Image.Image, glow_png: Image.Image | None = None) -> bytes:
    """Return GLB bytes for the asteroid described by ``params``."""
    pos, nrm, uv, tan = (mesh[k] for k in ("position", "normal", "uv", "tangent"))
    indices = mesh["faces"].reshape(-1)

    # --- pack one binary buffer (4-byte aligned views) ---
    blob = bytearray()
    views = []  # (byte_offset, byte_length, target_or_None)

    def add(data: bytes, target):
        _pad(blob)
        off = len(blob)
        blob.extend(data)
        views.append((off, len(data), target))
        return len(views) - 1

    v_pos = add(pos.tobytes(), ARRAY_BUFFER)
    v_nrm = add(nrm.tobytes(), ARRAY_BUFFER)
    v_uv = add(uv.tobytes(), ARRAY_BUFFER)
    v_tan = add(tan.tobytes(), ARRAY_BUFFER)
    v_idx = add(indices.tobytes(), ELEMENT_ARRAY_BUFFER)

    def add_png(img):
        buf = io.BytesIO()
        img.save(buf, format="PNG", compress_level=9)
        return add(buf.getvalue(), None)

    v_normal = add_png(normal_png)
    v_albedo = add_png(albedo_png)
    v_orm = add_png(orm_png)
    v_glow = None if glow_png is None else add_png(glow_png)

    # --- accessors ---
    accessors = [
        pygltflib.Accessor(bufferView=v_pos, componentType=FLOAT, count=len(pos),
                           type="VEC3",
                           min=pos.min(axis=0).tolist(), max=pos.max(axis=0).tolist()),
        pygltflib.Accessor(bufferView=v_nrm, componentType=FLOAT, count=len(nrm),
                           type="VEC3"),
        pygltflib.Accessor(bufferView=v_uv, componentType=FLOAT, count=len(uv),
                           type="VEC2"),
        pygltflib.Accessor(bufferView=v_tan, componentType=FLOAT, count=len(tan),
                           type="VEC4"),
        pygltflib.Accessor(bufferView=v_idx, componentType=UINT, count=len(indices),
                           type="SCALAR"),
    ]
    A_POS, A_NRM, A_UV, A_TAN, A_IDX = range(5)

    buffer_views = [
        pygltflib.BufferView(buffer=0, byteOffset=o, byteLength=l, target=t)
        for (o, l, t) in views
    ]

    # textures: 0=normal, 1=albedo(sRGB), 2=ORM(linear)
    T_NORMAL, T_ALBEDO, T_ORM = 0, 1, 2
    material = pygltflib.Material(
        name=f"asteroid_{params['kind']}",
        pbrMetallicRoughness=pygltflib.PbrMetallicRoughness(
            baseColorFactor=[1.0, 1.0, 1.0, 1.0],
            baseColorTexture=pygltflib.TextureInfo(index=T_ALBEDO),
            metallicFactor=1.0,
            roughnessFactor=1.0,
            metallicRoughnessTexture=pygltflib.TextureInfo(index=T_ORM),
        ),
        normalTexture=pygltflib.NormalMaterialTexture(index=T_NORMAL),
        occlusionTexture=pygltflib.OcclusionTextureInfo(index=T_ORM),
    )

    images = [v_normal, v_albedo, v_orm]
    if v_glow is not None:
        images.append(v_glow)
        material.emissiveTexture = pygltflib.TextureInfo(index=len(images) - 1)
        material.emissiveFactor = [1.0, 1.0, 1.0]

    gltf = pygltflib.GLTF2(
        scene=0,
        scenes=[pygltflib.Scene(nodes=[0])],
        nodes=[pygltflib.Node(mesh=0, name=f"asteroid_{params['seed']}")],
        meshes=[pygltflib.Mesh(primitives=[pygltflib.Primitive(
            attributes=pygltflib.Attributes(
                POSITION=A_POS, NORMAL=A_NRM, TEXCOORD_0=A_UV, TANGENT=A_TAN),
            indices=A_IDX,
            material=0,
        )])],
        materials=[material],
        textures=[pygltflib.Texture(source=i, sampler=0) for i in range(len(images))],
        samplers=[pygltflib.Sampler(wrapS=pygltflib.CLAMP_TO_EDGE, wrapT=pygltflib.CLAMP_TO_EDGE)],
        images=[pygltflib.Image(bufferView=v, mimeType="image/png") for v in images],
        accessors=accessors,
        bufferViews=buffer_views,
        buffers=[pygltflib.Buffer(byteLength=len(blob))],
    )
    gltf.set_binary_blob(bytes(blob))
    return b"".join(gltf.save_to_bytes())


def _pad(buf: bytearray, align: int = 4):
    while len(buf) % align != 0:
        buf.append(0)
