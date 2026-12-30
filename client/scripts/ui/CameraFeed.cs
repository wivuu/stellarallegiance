using Godot;

namespace StellarAllegiance.Ui;

// The picture of an outside camera (ShipyardView): a wide lens that bulges a little, faint grain and lines, darker
// corners. Cut() makes it break up and go dark; Changeover is the moment to put something else in front of the lens,
// and then it comes back.
//
// Material goes on the SubViewportContainer that draws the picture. What is drawn over it has to follow the lens:
// ToScreen and ToPicture say where a point of the flat picture is seen, and the other way round.
public sealed class CameraFeed
{
    private const float Bulge = 0.16f;

    // How much larger the lens makes what is in the middle of the picture.
    public const float Enlarges = 1f + Bulge;

    // Seconds from the start of a cut.
    private const float DarkAt = 0.07f;
    private const float BackAt = 0.19f;
    private const float SteadyAt = 0.6f;

    public readonly ShaderMaterial Material = new() { Shader = new Shader { Code = Code } };

    private float _time = SteadyAt;
    private bool _changed = true; // the changeover of this cut is done
    private float _aspect;

    // The picture can be seen well enough to point at something in it.
    public bool Steady => _time >= (BackAt + SteadyAt) / 2f;

    public void Cut()
    {
        // Already dark: stay there a little longer.
        _time = _changed && _time >= BackAt ? 0f : Mathf.Min(_time, DarkAt);
        _changed = false;
    }

    // From dark, for a picture that wasn't there before.
    public void Start()
    {
        _time = DarkAt;
        _changed = false;
    }

    // True once per cut, when the picture is dark. While `hold` is set it stays dark and that moment waits.
    public bool Advance(float seconds, float aspect, bool hold)
    {
        bool changeover = false;
        _time += seconds;
        if (_time >= DarkAt && !_changed)
        {
            _time = DarkAt; // building the next scene can take a moment, which isn't part of the dark time
            changeover = _changed = !hold;
        }
        _aspect = aspect;
        Material.SetShaderParameter("aspect", aspect);
        float back = Mathf.Clamp((_time - BackAt) / (SteadyAt - BackAt), 0f, 1f);
        bool dark = _time is >= DarkAt and < BackAt;
        Material.SetShaderParameter(
            "gain",
            dark ? 0f
                : _time < DarkAt ? 0.62f
                : Return(back)
        );
        Material.SetShaderParameter("slip", _time < DarkAt ? 0.045f : 0.05f * Mathf.Pow(1f - back, 5f));
        return changeover;
    }

    // Brightness as the picture returns: a flicker, a touch too bright, then steady.
    private static float Return(float t) =>
        t < 0.12f ? 0.35f
        : t < 0.24f ? 0.75f
        : Mathf.Lerp(1.08f, 1f, Mathf.SmoothStep(0.24f, 1f, t));

    public Vector2 ToPicture(Vector2 screen, Vector2 size)
    {
        Vector2 p = screen / size * 2f - Vector2.One;
        return (p * Lens(p) + Vector2.One) / 2f * size;
    }

    public Vector2 ToScreen(Vector2 picture, Vector2 size)
    {
        Vector2 q = picture / size * 2f - Vector2.One;
        Vector2 p = q;
        for (int i = 0; i < 5; i++)
            p = q / Lens(p);
        return (p + Vector2.One) / 2f * size;
    }

    // 1 in the corners, less towards the middle.
    private float Lens(Vector2 p)
    {
        float r2 = (p.X * p.X * _aspect * _aspect + p.Y * p.Y) / (_aspect * _aspect + 1f);
        return (1f + Bulge * r2) / (1f + Bulge);
    }

    private const string Code = """
        shader_type canvas_item;

        uniform float aspect = 1.777;
        uniform float gain = 1.0;  // 0 = no picture
        uniform float slip = 0.0;  // how far bands of the picture jump sideways
        const float BULGE = 0.16;  // CameraFeed.Bulge
        const float LINES = 1080.0; // grain and lines stay the same size on any screen

        varying vec4 tint;

        void vertex() {
        	tint = COLOR;
        }

        float hash(vec2 p) {
        	vec3 q = fract(vec3(p.xyx) * 0.1031);
        	q += dot(q, q.yzx + 33.33);
        	return fract((q.x + q.y) * q.z);
        }

        void fragment() {
        	float tick = floor(TIME * 24.0);
        	vec2 p = UV * 2.0 - 1.0;
        	float r2 = (p.x * p.x * aspect * aspect + p.y * p.y) / (aspect * aspect + 1.0);
        	vec2 at = (p * (1.0 + BULGE * r2) / (1.0 + BULGE)) * 0.5 + 0.5;
        	vec2 cell = floor(vec2(UV.x * aspect, UV.y) * LINES);

        	vec3 c;
        	if (slip > 0.0005) {
        		float band = floor(UV.y * 23.0 + 5.0 * hash(vec2(tick, 7.0)));
        		at.x = clamp(at.x + (hash(vec2(band, tick)) - 0.5) * 2.0 * slip, 0.0, 1.0);
        		float ghost = slip * 0.35;
        		c = 0.5 * textureLod(TEXTURE, at, 0.0).rgb
        			+ 0.25 * textureLod(TEXTURE, at + vec2(ghost, 0.0), 0.0).rgb
        			+ 0.25 * textureLod(TEXTURE, at - vec2(ghost, 0.0), 0.0).rgb;
        	} else {
        		c = textureLod(TEXTURE, at, 0.0).rgb;
        	}

        	c = mix(vec3(dot(c, vec3(0.299, 0.587, 0.114))), c, 0.86) * vec3(0.97, 1.0, 1.02);
        	c *= 1.0 - 0.34 * pow(r2, 1.4);
        	c *= 1.0 - 0.018 * step(mod(cell.y, 3.0), 0.5);
        	c = c * gain + vec3(0.012);
        	c += (hash(cell + tick * vec2(17.0, 59.0)) - 0.5) * 0.03;
        	COLOR = vec4(c, 1.0) * tint;
        }
        """;
}
