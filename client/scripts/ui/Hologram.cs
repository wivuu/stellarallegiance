using Godot;

namespace StellarAllegiance.Ui;

// A model drawn as a see-through hologram in one color: bright outlines and panel lines, faint faces, and whatever
// lies behind shows through. Made for the target display (TargetPane).
//
// All layers add up, so nothing is sorted or hidden. Render the view it is drawn in Oversample times too large and show
// it with OverScene: the outlines are thinner than a pixel and would break up into dots, and without premultiplied
// alpha the faint parts would darken what is behind them.
public static class Hologram
{
    public const float Oversample = 3f;

    private const string ShaderCode = """
        shader_type spatial;
        render_mode unshaded, blend_add, depth_draw_never, cull_back, shadows_disabled;

        instance uniform vec4 tint : source_color = vec4(1.0);
        uniform sampler2D albedo : source_color, hint_default_white, filter_linear_mipmap_anisotropic, repeat_enable;
        uniform sampler2D relief : hint_normal, filter_linear_mipmap_anisotropic, repeat_enable;

        const float SOFTEN = 2.0; // mip levels; the finest relief only flickers at this size
        const float FACE = 0.02; // a surface seen straight on
        const float EDGE = 1.0; // one that turns away
        const float PANELS = 0.1; // the hull's paint: more of it fills the outlines in

        void fragment() {
            vec2 bump = texture(relief, UV, SOFTEN).xy * 2.0 - 1.0;
            vec3 normal = normalize(NORMAL + (TANGENT * bump.x + BINORMAL * bump.y) * 0.6);
            float edge = pow(1.0 - clamp(dot(normal, VIEW), 0.0, 1.0), 2.2);
            float light = FACE + EDGE * edge + PANELS * dot(texture(albedo, UV, SOFTEN).rgb, vec3(0.33));
            ALBEDO = tint.rgb * light;
            ALPHA = clamp(light, 0.0, 1.0);
        }
        """;

    // Averages the 3 x 3 texels behind each pixel, with 4 reads between them.
    private const string OverSceneCode = """
        shader_type canvas_item;
        render_mode unshaded, blend_premul_alpha;

        void fragment() {
            vec2 d = TEXTURE_PIXEL_SIZE * 2.0 / 3.0;
            COLOR = 0.25 * (texture(TEXTURE, UV - d) + texture(TEXTURE, UV + d)
                + texture(TEXTURE, UV + vec2(d.x, -d.y)) + texture(TEXTURE, UV + vec2(-d.x, d.y)));
        }
        """;

    private static readonly StringName TintParam = "tint";
    private static readonly StringName AlbedoParam = "albedo";
    private static readonly StringName ReliefParam = "relief";

    private static readonly Shader HoloShader = new() { Code = ShaderCode };
    private static readonly ShaderMaterial Plain = new() { Shader = HoloShader };

    // For the control that shows the view.
    public static readonly ShaderMaterial OverScene = new() { Shader = new Shader { Code = OverSceneCode } };

    internal static void WarmShaders() => _ = (Plain, OverScene);

    public static void Apply(Node node, Color tint)
    {
        if (node is MeshInstance3D { Mesh: { } mesh } mi)
        {
            for (int i = 0; i < mesh.GetSurfaceCount(); i++)
                mi.SetSurfaceOverrideMaterial(i, MaterialFor(mi.GetActiveMaterial(i)));
            mi.MaterialOverride = null;
            mi.SetInstanceShaderParameter(TintParam, tint);
        }
        foreach (Node child in node.GetChildren())
            Apply(child, tint);
    }

    // Not kept: it would hold on to the textures of a station that is no longer in the match (StationTextures).
    private static ShaderMaterial MaterialFor(Material? hull)
    {
        if (hull is not BaseMaterial3D source)
            return Plain;
        var made = new ShaderMaterial { Shader = HoloShader };
        if (source.AlbedoTexture is { } albedo)
            made.SetShaderParameter(AlbedoParam, albedo);
        if (source.NormalTexture is { } relief)
            made.SetShaderParameter(ReliefParam, relief);
        return made;
    }
}
