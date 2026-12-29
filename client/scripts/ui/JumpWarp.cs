using System;
using Godot;

namespace StellarAllegiance.Ui;

// What a ripcord does to the crew's own view: a glow creeps in from the edges over the last seconds, the scene is
// wrung into the middle of the screen at the jump, and the new one bulges out and wobbles into place. It bends
// the 3D picture only, under the HUD. WarpFlash covers the cut between the two. The settings can turn the
// bending off (UserPrefs.JumpDistortion); the glow and the flash stay.
public partial class JumpWarp : CanvasLayer
{
    private static readonly StringName EdgeParam = "edge";
    private static readonly StringName PullParam = "pull";
    private static readonly StringName WhiteParam = "white";
    private static readonly StringName BulgeParam = "bulge";

    private const float LeaveSeconds = 0.3f;
    private const float ArriveSeconds = 0.7f;

    private static readonly Shader WarpShader = new() { Code = WarpCode };

    internal static void WarmShaders() => _ = WarpShader;

    private readonly ShaderMaterial _mat = new() { Shader = WarpShader };
    private ColorRect _rect = null!;
    private Func<RipcordCharge?> _charge = () => null;
    private float _edge;
    private float _pull;
    private float _arrive = -1f; // seconds since the new scene was uncovered; under 0 = not arriving
    private bool _held; // jumped, and the flash still covers the cut

    // `charge` gives the ship the view rides on, null when there is none (or the view is the F3 map).
    public void Init(Func<RipcordCharge?> charge) => _charge = charge;

    public override void _Ready()
    {
        Layer = 0; // over the 3D scene, under the HUD (1)
        _rect = new ColorRect
        {
            Material = _mat,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Visible = false,
        };
        AddChild(_rect);
        _rect.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        _mat.SetShaderParameter("tint", RipcordLook.Tint);
    }

    // The ship has jumped; Settle() follows once the new scene is there.
    public void Jump() => (_held, _pull, _arrive) = (true, 1f, -1f);

    public void Settle()
    {
        if (!_held)
            return;
        (_held, _pull, _edge, _arrive) = (false, 0f, 0f, 0f);
    }

    public override void _Process(double delta)
    {
        float dt = (float)delta;
        var charge = _held ? null : _charge();
        if (charge is { Counting: true })
        {
            _edge = Mathf.MoveToward(_edge, Mathf.Pow(charge.Urgency, 1.5f), dt * 3f);
            _pull = Mathf.Max(_pull, 1f - Mathf.Clamp(charge.Left / LeaveSeconds, 0f, 1f));
        }
        else if (!_held)
        {
            _edge = Mathf.MoveToward(_edge, 0f, dt * 8f); // cancelled: clear at once
            _pull = Mathf.MoveToward(_pull, 0f, dt * 8f);
        }
        if (_arrive >= 0f && (_arrive += dt) >= ArriveSeconds)
            _arrive = -1f;

        _rect.Visible = _edge > 0f || _pull > 0f || _arrive >= 0f;
        if (!_rect.Visible)
            return;
        bool bend = UserPrefs.JumpDistortion;
        float left = _arrive < 0f ? 0f : 1f - _arrive / ArriveSeconds;
        _mat.SetShaderParameter(EdgeParam, _edge);
        _mat.SetShaderParameter(PullParam, bend ? _pull : 0f);
        _mat.SetShaderParameter(WhiteParam, Mathf.SmoothStep(0.8f, 1f, _pull));
        _mat.SetShaderParameter(BulgeParam, bend ? left * left * Mathf.Max(Mathf.Cos(_arrive * 12f), -0.6f) : 0f);
    }

    private const string WarpCode = """
        shader_type canvas_item;
        uniform sampler2D screen : hint_screen_texture, filter_linear, repeat_disable;
        uniform vec3 tint : source_color;
        uniform float edge = 0.0;
        uniform float pull = 0.0;  // 0..1, leaving
        uniform float white = 0.0;
        uniform float bulge = 0.0; // 1 .. 0 with a swing below, arriving

        float hash(float n) { return fract(sin(n * 91.345) * 47453.5453); }
        float noise(float x) { return mix(hash(floor(x)), hash(floor(x) + 1.0), smoothstep(0.0, 1.0, fract(x))); }

        // Where the picture shown at `c` (from the middle, in screen heights) comes from.
        vec2 source(vec2 c, float amount) {
            float r = length(c);
            float a = atan(c.y, c.x);
            float p = pull * pull * amount;
            // Wrung toward the middle, unevenly, so the scene tears into arms instead of just spinning.
            a += p * 3.2 * exp(-r * 1.6) + p * 0.35 * sin(r * 9.0 - pull * 7.0);
            r *= 1.0 + p * (2.4 + 1.3 * sin(a * 3.0 + pull * 4.0) + 0.6 * sin(a * 7.0 - pull * 9.0));
            // Stretched out toward the edges, and a wobble running through it.
            float b = bulge * amount;
            r *= 1.0 - 0.62 * b * exp(-r * 1.5);
            a += 0.22 * b * sin(r * 8.0 + bulge * 5.0);
            vec2 s = vec2(cos(a), sin(a)) * r;
            s *= vec2(1.0 + 0.28 * b, 1.0 - 0.28 * b);
            return s;
        }

        // Past the picture's edge: leaving smears the last pixels into streaks, arriving mirrors it.
        vec2 inside(vec2 uv) {
            uv = pull > 0.0 ? uv : 1.0 - abs(1.0 - abs(uv));
            return clamp(uv, 0.001, 0.999);
        }

        void fragment() {
            float aspect = SCREEN_PIXEL_SIZE.y / SCREEN_PIXEL_SIZE.x;
            vec2 c = (SCREEN_UV - 0.5) * vec2(aspect, 1.0);
            vec2 back = vec2(1.0 / aspect, 1.0);
            float split = 0.05 * max(pull * pull, abs(bulge)); // the colours come apart at the rim
            vec3 col = vec3(
                textureLod(screen, inside(source(c, 1.0 - split) * back + 0.5), 0.0).r,
                textureLod(screen, inside(source(c, 1.0) * back + 0.5), 0.0).g,
                textureLod(screen, inside(source(c, 1.0 + split) * back + 0.5), 0.0).b
            );
            float r = length((SCREEN_UV - 0.5) * 2.0);
            float a = atan(c.y, c.x);
            float streak = noise((a + 3.2) * 14.0 + TIME * 0.7) * noise((a + 3.2) * 37.0 - TIME * 1.9);
            float rim = smoothstep(1.2 - 0.3 * edge, 1.6, r + streak * 0.35 * edge);
            col += tint * rim * edge * 0.5;
            COLOR = vec4(mix(col, mix(tint, vec3(1.0), 0.75), white * 0.92), 1.0);
        }
        """;
}
