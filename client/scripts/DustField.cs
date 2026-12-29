using Godot;

// Subtle space dust. Empty space gives the eye nothing to gauge motion against: distant stars barely shift. This
// hangs dim motes in WORLD space around the local ship, so that near ones slide past and sell the movement.
// Inside a dust cloud (DustVolumes) there are many more of them, in the colour of the cloud.
//
// One MultiMesh whose instances never change: the vertex shader wraps a fixed box of motes around the ship, so
// they stand still in the world and cost the CPU nothing however many there are.
//
// Deliberately subtle: dim, no HDR (kept below the glow threshold so the motes never bloom), so it reads as fine
// grit at speed without cluttering the view.
public partial class DustField : Node3D
{
    private static readonly StringName FadeParam = "fade";

    private const float BoxHalf = 90f; // tight, so that motes are near enough to slide past noticeably
    private const int Count = 1400; // in the thickest dust
    private const float ClearShare = 90f / Count; // of them in clear space

    // Motion-gated visibility: the dust exists to gauge MOVEMENT, so at rest it's just
    // clutter hovering in the void. Below MinSpeed it fades fully out; by FullSpeed it's
    // at full strength, ramping linearly between. Values are u/s (sim speed), picked low
    // so gentle drift already shows some grit and only a true standstill hides it.
    private const float MinSpeed = 2f;
    private const float FullSpeed = 18f;

    // Per-second rate toward the speed-derived target, so the field eases in/out over
    // a fraction of a second instead of snapping when the throttle crosses the threshold.
    private const float FadeRate = 3.5f;

    private readonly ShaderMaterial _mat = new() { Shader = new Shader { Code = MoteShader } };
    private WorldRenderer _world = null!;
    private MultiMeshInstance3D _motes = null!;
    private float _fade; // current smoothed 0..1 strength

    public override void _Ready()
    {
        _world = GetNode<WorldRenderer>("../WorldRenderer");
        _mat.SetShaderParameter("box", 2f * BoxHalf);
        _mat.SetShaderParameter("clear_share", ClearShare);

        var rng = new RandomNumberGenerator { Seed = 7 };
        var buffer = new float[Count * 16]; // a transform (unused: identity) and four random numbers each
        for (int i = 0; i < Count; i++)
        {
            int at = i * 16;
            buffer[at] = buffer[at + 5] = buffer[at + 10] = 1f;
            for (int k = 12; k < 16; k++)
                buffer[at + k] = rng.Randf();
        }
        var mesh = new MultiMesh
        {
            Mesh = new QuadMesh { Size = Vector2.One },
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseCustomData = true,
        };
        mesh.InstanceCount = Count;
        mesh.Buffer = buffer;
        _motes = new MultiMeshInstance3D
        {
            Multimesh = mesh,
            MaterialOverride = _mat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            CustomAabb = new Aabb(Vector3.One * -BoxHalf, Vector3.One * (2f * BoxHalf)),
            Visible = false,
        };
        AddChild(_motes);
    }

    // The dust of the sector on screen, null for none.
    public void SetDust(DustVolumes.Sector? dust)
    {
        if (dust == null)
        {
            _mat.SetShaderParameter("dust_extinction", 0f);
            return;
        }
        dust.FeedTo(_mat);
        _mat.SetShaderParameter("dust_colour", dust.MoteColour);
    }

    public override void _Process(double delta)
    {
        var ship = _world.Ships.LocalShip;
        if (ship == null)
        {
            // No local ship (pre-spawn overview): nothing to gauge motion against, so hide.
            _motes.Visible = false;
            _fade = 0f;
            return;
        }

        float target = Mathf.Clamp((ship.Speed - MinSpeed) / (FullSpeed - MinSpeed), 0f, 1f);
        _fade = Mathf.MoveToward(_fade, target, FadeRate * (float)delta);
        _motes.Visible = _fade > 0.001f;
        if (!_motes.Visible)
            return;
        _mat.SetShaderParameter(FadeParam, _fade);

        // Centred on the ship, nudged along its FACING (which is where the chase camera looks) so dust always
        // fills the view whichever way the ship is translating.
        _motes.GlobalPosition = ship.GlobalPosition + ship.GlobalTransform.Basis * Vector3.Back * (BoxHalf * 0.4f);
    }

    private const string MoteShader =
        """
            shader_type spatial;
            render_mode unshaded, blend_mix, depth_draw_never, cull_disabled, shadows_disabled, fog_disabled;

            """
        + DustShaders.Extinction
        + """

            uniform float box = 180.0;
            uniform float clear_share = 0.1;
            uniform float fade = 1.0;
            uniform vec3 dust_colour = vec3(0.7, 0.72, 0.8);
            varying flat vec4 v_colour;

            void vertex() {
            	vec3 middle = NODE_POSITION_WORLD;
            	vec3 offset = (fract(INSTANCE_CUSTOM.xyz - middle / box) - 0.5) * box;
            	vec3 at = middle + offset;
            	float thick = 0.0;
            	if (dust_extinction > 0.0) {
            		vec3 uvw = (at - dust_min) / dust_size;
            		if (all(greaterThan(uvw, vec3(0.0))) && all(lessThan(uvw, vec3(1.0))))
            			thick = smoothstep(0.05, 0.7, textureLod(dust_volume, uvw, 0.0).r);
            	}
            	// Each mote has its own threshold, so they come and go one by one as the dust thickens.
            	float shown = smoothstep(0.0, 0.05, mix(clear_share, 1.0, thick) - INSTANCE_CUSTOM.w);
            	// Gone before one can swell across the screen, and before the box wraps it to the other side.
            	float near = smoothstep(12.0, 35.0, distance(at, CAMERA_POSITION_WORLD));
            	vec3 rim = smoothstep(vec3(0.5), vec3(0.42), abs(offset) / box);
            	float alpha = 0.35 * shown * near * rim.x * rim.y * rim.z * fade;
            	float size = alpha > 0.004 ? mix(0.05, 0.12, fract(INSTANCE_CUSTOM.w * 37.0)) : 0.0;
            	v_colour = vec4(mix(vec3(0.7, 0.72, 0.8), dust_colour, thick), alpha);
            	VERTEX = (VIEW_MATRIX * vec4(at, 1.0)).xyz + vec3(VERTEX.xy * size, 0.0);
            	MODELVIEW_MATRIX = mat4(1.0);
            }
            void fragment() {
            	float r = length(UV * 2.0 - 1.0);
            	ALBEDO = v_colour.rgb;
            	ALPHA = v_colour.a * (1.0 - smoothstep(1.0 - 2.0 * fwidth(r), 1.0, r));
            }
            """;
}
