using System.Collections.Generic;
using Godot;

// Shared VFX texture builders — DRY home for the small procedural textures that keep getting
// copy-pasted across one-shot/looping effects (EngineGlow cores, ExplosionEffect flash/embers,
// HitFlash, BaseBeacon nav lights, ...). Every caller shares one texture per size, so none may change it: Godot
// paints these on the CPU, and a ship painting its own four was a good part of the frame it appeared in.
public static class VfxTextures
{
    private static readonly Dictionary<int, GradientTexture2D> _dots = [];

    // Soft round mote: hot centre fading to transparent, radial fill from the texture's centre
    // out to its edge — drives bloom via emission (texture/energy, not raw colour). `size` is
    // the square texture's width/height in px; callers with a tighter on-screen mote (e.g. base
    // nav beacons) pass a smaller size.
    public static GradientTexture2D RadialDot(int size = 128)
    {
        if (_dots.TryGetValue(size, out var made))
            return made;
        var gradient = new Gradient
        {
            Offsets = [0f, 0.5f, 1f],
            Colors = [new Color(1f, 1f, 1f, 1f), new Color(1f, 1f, 1f, 0.4f), new Color(1f, 1f, 1f, 0f)],
        };
        return _dots[size] = new GradientTexture2D
        {
            Gradient = gradient,
            Width = size,
            Height = size,
            Fill = GradientTexture2D.FillEnum.Radial,
            FillFrom = new Vector2(0.5f, 0.5f),
            FillTo = new Vector2(0.5f, 0f),
        };
    }
}
