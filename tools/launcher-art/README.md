# launcher-art — Game Launcher icons, logo, and background

The static art of the Avalonia desktop Game Launcher (`launcher/App/`), which has to look like the game without
depending on Godot at runtime. Everything is made from the game's own art and ends up as committed PNG/ICO files in
`launcher/App/Assets/`. Make them again here rather than editing them, whenever the game's side changes.

## `gen_icons.py` — app icon + wordmark

```sh
uv run --with resvg-py==0.5.0 --with pillow==12.3.0 --with numpy==2.5.3 python3 tools/launcher-art/gen_icons.py
```

Inputs: `client/assets/ui/app_icon.svg` (the 1024-intrinsic, full-bleed
square app icon; `app_icon_macos.svg` is the separate macOS-only "raised"
variant and is not used here), `client/assets/ui/logo.png` (the transparent
wordmark/emblem, already used as the engine boot splash).

Outputs:
- `launcher/App/Assets/app.ico` — multi-resolution Windows icon, 16/20/24/32/40/48/64/128/256 px
- `launcher/App/Assets/icon-256.png` — 256x256 RGBA, the window icon and Linux AppImage icon
- `launcher/App/Assets/logo-680.png` — `logo.png` downscaled (LANCZOS, alpha kept, aspect kept) to 680px wide
- `client/assets/ui/app_icon.ico` — a byte-identical copy of `app.ico` for the Godot Windows export
  preset (`application/icon`), so the game exe's icon is the same pixels as the launcher's (Godot keeps
  only its 16/32/48/64/128/256 sizes)

SVG rasterisation uses **resvg-py** (Rust `resvg` via a prebuilt wheel — no
system libraries needed; verified working on this machine). `cairosvg` is
tried as a fallback only if resvg-py is unavailable, but it needs a system
libcairo this Mac doesn't have; if neither works the script explains why and
exits non-zero rather than fabricating an icon. The SVG is rendered once at
its own intrinsic size (1024x1024) and every smaller size is LANCZOS-downsampled
from that single master, so the nine sizes are all consistent with each other.

Both `app_icon.svg`'s render and `logo.png` are straight-alpha RGBA whose
fully-transparent pixels carry RGB=(0,0,0) — Pillow's plain `Image.resize`
would blend that black into partially-transparent edge pixels regardless of
alpha (a dark fringe/halo), so every downsample goes through a
premultiply-resize-unpremultiply helper (`_resize_straight_alpha`) instead.

## `menu-sky.png` — the background

A picture of one of the nebulas behind the game's menus (`client/scripts/ui/MenuSky.cs`), taken in the game's gallery with
nothing in front of it:

```sh
godot --path client --resolution 1840x1120 res://scenes/UiShowcase.tscn \
  -- --ui-open=sky1 --ui-shot-delay=8 --ui-shot=$PWD/launcher/App/Assets/menu-sky.png
```

`sky1` is the second in `MenuSky`'s list, Shoalhaven: blue like the logo, and calm where the text is. The delay lets it
fade in. 1840x1120 is twice the launcher's 920x560 window. The game darkens the left, top and bottom for the text; the
launcher darkens the right too while it shows release notes (`Backdrop.TextAtRight`).

The outputs are committed generated assets: take or generate them again rather than editing them.
