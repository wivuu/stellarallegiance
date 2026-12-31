using System;
using System.Collections.Generic;
using Godot;

// What an explosion is made of: the ignition flash, sparks and glowing dust, tumbling hull pieces, the
// burning streamers the fastest pieces trail, and thin smoke. Each layer is ONE mesh shared by every
// blast, so a blast costs one draw per layer and builds nothing when a ship dies (AssetPreloader warms
// the lot).
//
// The mesh only says WHICH element a vertex belongs to. Where that element flies, how fast, how long it
// lives and how it tumbles all come from hashing its number with the blast's `seed` in the vertex
// shader, so no two blasts look alike. Lengths are in blast radii; the node's scale sizes them.
//
// The smoke is three simulated bursts baked to flipbooks (assets/fx/explosion_*.png, one array layer
// per burst, 8x8 cells). They hold data, not a picture: how the smoke is lit from each of six sides, its
// opacity, its fire, and how it moves to the next cell. The shader lights it from the sector's sun.
public static class ExplosionLayers
{
    private const int StreakCount = 170;
    private const int DustCount = 520; // fine glowing motes, drawn with the streaks
    private const int PuffCount = 5; // overlapping smoke bursts; the first is the main one

    // Wreckage: numbers 0 to 39 are the small pieces (each mesh several times), 40 to 43 the big ones, and
    // the first 14 trail fire. A blast shows only `pieces` of them, see CommonCode, which repeats these.
    private const int StreamerCount = 14;
    private const int StreamerSteps = 18;
    private const int SmallPieceCount = 40;

    // How far any element can get, in blast radii: the bound every layer is culled with.
    private const float Reach = 8f;

    public static ArrayMesh Flash { get; private set; } = null!;
    public static ArrayMesh Smoke { get; private set; } = null!;
    public static ArrayMesh Sparks { get; private set; } = null!;
    public static ArrayMesh Streamers { get; private set; } = null!;
    public static ArrayMesh Debris { get; private set; } = null!;

    private static ArrayMesh[] _all = [];

    // Seconds after ignition when nothing of a layer is left; the shaders below decide.
    public static float LifeOf(Mesh layer) =>
        layer == Flash ? 0.13f
        : layer == Streamers ? 1.9f
        : layer == Sparks ? 2.6f
        : float.MaxValue;

    internal static void Warm()
    {
        if (Sparks != null)
            return;
        Sparks = Build(SparkShader, b => Repeat(StreakCount + DustCount, i => b.Strip(i, 1)));
        Flash = Build(FlashShader, b => b.Strip(0, 1));
        Smoke = Build(SmokeShader, b => Repeat(PuffCount, i => b.Strip(i, 1)));
        Streamers = Build(StreamerShader, b => Repeat(StreamerCount, i => b.Strip(i, StreamerSteps)));
        Debris = BuildDebris();

        _all = [Flash, Smoke, Sparks, Streamers, Debris];

        var noise = new NoiseTexture2D
        {
            Width = 256,
            Height = 256,
            Seamless = true,
            GenerateMipmaps = true,
            Noise = new FastNoiseLite
            {
                Seed = 5,
                Frequency = 0.03f,
                FractalOctaves = 4,
            },
        };
        foreach (var mesh in new[] { Flash, Smoke, Streamers })
            MaterialOf(mesh).SetShaderParameter("noise_tex", noise);
        MaterialOf(Sparks).SetShaderParameter("streaks", (float)StreakCount);
        foreach (string map in new[] { "six_a", "six_b", "mv" })
            MaterialOf(Smoke).SetShaderParameter(map, GD.Load<TextureLayered>($"res://assets/fx/explosion_{map}.png"));

        static void Repeat(int count, Action<int> each)
        {
            for (int i = 0; i < count; i++)
                each(i);
        }

        // The small pieces come first and are the fast ones; the few big ones tumble slowly after them.
        static ArrayMesh BuildDebris()
        {
            var scene = GD.Load<PackedScene>("res://assets/fx/explosion-wreckage.glb").Instantiate();
            var small = new List<Mesh>();
            var big = new List<Mesh>();
            foreach (var node in scene.FindChildren("*", nameof(MeshInstance3D), owned: false))
                (node.Name.ToString().StartsWith("big") ? big : small).Add(((MeshInstance3D)node).Mesh);
            var mesh = Build(DebrisShader, b =>
            {
                Repeat(SmallPieceCount, i => b.Piece(i, small[i % small.Count]));
                Repeat(big.Count, i => b.Piece(SmallPieceCount + i, big[i]));
            });
            var look = (BaseMaterial3D)small[0].SurfaceGetMaterial(0);
            MaterialOf(mesh).SetShaderParameter("albedo_tex", look.AlbedoTexture);
            MaterialOf(mesh).SetShaderParameter("normal_tex", look.NormalTexture);
            MaterialOf(mesh).SetShaderParameter("orm_tex", look.RoughnessTexture);
            scene.Free();
            return mesh;
        }

        static ArrayMesh Build(string shader, Action<MeshBuilder> fill)
        {
            var builder = new MeshBuilder();
            fill(builder);
            var mesh = builder.Build();
            mesh.SurfaceSetMaterial(0, new ShaderMaterial { Shader = new Shader { Code = shader } });
            mesh.CustomAabb = new Aabb(Vector3.One * -Reach, Vector3.One * 2f * Reach);
            return mesh;
        }
    }

    // The time all blasts are drawn at. Telling every layer of every blast its age each frame cost more than drawing them.
    public static float Now { get; private set; }
    private static readonly StringName NowParam = "now";
    private static ulong _ticked; // the frame Now is for

    // Moves the clock to this frame, once however many blasts ask. `first` = nothing is burning: start over, to stay
    // precise.
    public static void Tick(double delta, bool first)
    {
        ulong frame = Engine.GetProcessFrames();
        if (frame == _ticked && !first)
            return;
        _ticked = frame;
        Now = first ? 0f : Now + (float)delta;
        foreach (var layer in _all)
            MaterialOf(layer).SetShaderParameter(NowParam, Now);
    }

    // The sun is one per sector and moves only on a sector change, so every blast can share it.
    public static void LightSmoke(Vector3 sunDirection) => MaterialOf(Smoke).SetShaderParameter("sun_dir", sunDirection);

    private static ShaderMaterial MaterialOf(ArrayMesh mesh) => (ShaderMaterial)mesh.SurfaceGetMaterial(0);

    // UV2.x carries the element's number in every layer.
    private sealed class MeshBuilder
    {
        private readonly List<Vector3> _pos = [];
        private readonly List<Vector3> _normal = [];
        private readonly List<float> _tangent = []; // wreckage only, like the colours
        private readonly List<Color> _color = [];
        private readonly List<Vector2> _uv = [];
        private readonly List<Vector2> _id = [];
        private readonly List<int> _index = [];

        private int Vertex(Vector3 pos, Vector3 normal, Vector2 uv, int id)
        {
            _pos.Add(pos);
            _normal.Add(normal);
            _uv.Add(uv);
            _id.Add(new Vector2(id, 0f));
            return _pos.Count - 1;
        }

        // A camera-facing ribbon the shader lays along the flight path: UV.x across, UV.y from the head back.
        public void Strip(int id, int steps)
        {
            for (int s = 0; s <= steps; s++)
            {
                float v = (float)s / steps;
                int left = Vertex(Vector3.Zero, Vector3.Up, new Vector2(-1f, v), id);
                Vertex(Vector3.Zero, Vector3.Up, new Vector2(1f, v), id);
                if (s < steps)
                    _index.AddRange([left, left + 1, left + 2, left + 1, left + 3, left + 2]);
            }
        }

        // One wreckage piece, copied in as authored; the shader scales and flies it.
        public void Piece(int id, Mesh piece)
        {
            var arrays = piece.SurfaceGetArrays(0);
            int first = _pos.Count;
            var pos = arrays[(int)Mesh.ArrayType.Vertex].AsVector3Array();
            _pos.AddRange(pos);
            _normal.AddRange(arrays[(int)Mesh.ArrayType.Normal].AsVector3Array());
            _tangent.AddRange(arrays[(int)Mesh.ArrayType.Tangent].AsFloat32Array());
            _uv.AddRange(arrays[(int)Mesh.ArrayType.TexUV].AsVector2Array());
            _color.AddRange(arrays[(int)Mesh.ArrayType.Color].AsColorArray());
            for (int i = 0; i < pos.Length; i++)
                _id.Add(new Vector2(id, 0f));
            foreach (int i in arrays[(int)Mesh.ArrayType.Index].AsInt32Array())
                _index.Add(first + i);
        }

        public ArrayMesh Build()
        {
            var arrays = new Godot.Collections.Array();
            arrays.Resize((int)Mesh.ArrayType.Max);
            arrays[(int)Mesh.ArrayType.Vertex] = _pos.ToArray();
            arrays[(int)Mesh.ArrayType.Normal] = _normal.ToArray();
            arrays[(int)Mesh.ArrayType.TexUV] = _uv.ToArray();
            arrays[(int)Mesh.ArrayType.TexUV2] = _id.ToArray();
            arrays[(int)Mesh.ArrayType.Index] = _index.ToArray();
            if (_color.Count > 0)
            {
                arrays[(int)Mesh.ArrayType.Tangent] = _tangent.ToArray();
                arrays[(int)Mesh.ArrayType.Color] = _color.ToArray();
            }
            var mesh = new ArrayMesh();
            mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
            return mesh;
        }
    }

    // Shared by every explosion shader, the fireball's included.
    internal const string CommonCode = """
        uniform float now = 0.0; // one clock for every blast, see ExplosionLayers.Tick
        instance uniform float born = 0.0;
        instance uniform float tempo = 1.0; // how fast this blast burns
        #define age ((now - born) * tempo) // seconds since ignition
        instance uniform float seed = 0.0; // 0..1, different for every blast

        instance uniform float warhead = 0.0; // 1 = a warhead: a fireball rather than sparks
        instance uniform float pieces = 0.0; // how many pieces of wreckage this blast throws, 0..44

        // Which pieces those are: a different handful for every seed (7 shares no factor with 44).
        bool thrown(float id) {
            return mod(id * 7.0 + floor(seed * 44.0), 44.0) < pieces;
        }

        // Four random numbers (0..1) for element `id` of this blast; `salt` asks for another four.
        vec4 rnd(float id, uint salt) {
            uvec4 v = uvec4(uint(id), uint(seed * 16777215.0), salt, 7u) * 1664525u + 1013904223u;
            v.x += v.y * v.w; v.y += v.z * v.x; v.z += v.x * v.y; v.w += v.y * v.z;
            v ^= v >> 16u;
            v.x += v.y * v.w; v.y += v.z * v.x; v.z += v.x * v.y; v.w += v.y * v.z;
            return vec4(v >> 8u) / 16777215.0;
        }

        vec3 on_sphere(vec2 r) {
            float y = 2.0 * r.x - 1.0;
            float a = 6.2831853 * r.y;
            return vec3(sqrt(1.0 - y * y) * vec2(cos(a), sin(a)), y).xzy;
        }

        // heat 1 is white-hot, 0.5 orange, 0.2 dull red, 0 dark.
        vec3 fire_color(float heat) {
            float h = clamp(heat, 0.0, 1.0);
            vec3 c = mix(vec3(0.5, 0.012, 0.0), vec3(1.0, 0.11, 0.0), smoothstep(0.05, 0.38, h));
            c = mix(c, vec3(1.0, 0.33, 0.03), smoothstep(0.34, 0.68, h));
            c = mix(c, vec3(1.0, 0.80, 0.50), smoothstep(0.66, 1.0, h));
            return c * smoothstep(0.0, 0.3, h) * mix(0.25, 3.6, h * h * h);
        }

        // Distance flown after t seconds: fast out of the blast, then slowing a little.
        float travel(float speed, float t) {
            return 0.1 + speed * (1.0 - exp(-0.8 * max(t, 0.0))) / 0.8;
        }

        // The flight of hull piece `id`, shared by the piece and the streamer behind it. The first few
        // are the fastest, which are the ones that trail fire; the big ones (40 and up) are the slowest.
        vec3 piece_dir(float id) { return on_sphere(rnd(id, 1u).xy); }
        float piece_speed(float id) {
            float r = rnd(id, 1u).z;
            return id < 14.0 ? mix(1.1, 2.9, r) : id < 40.0 ? mix(0.4, 1.8, r) : mix(0.35, 0.9, r);
        }
        """;

    // Lays a ribbon vertex beside the path from `a` to `b` (view space), never thinner than a pixel;
    // .w pays back the light a widened ribbon would add.
    internal const string RibbonCode = """
        vec4 ribbon(vec3 p, vec3 along, float across, float half_width, float proj_y, float height) {
            vec3 side = cross(along, p);
            side = length(side) > 1e-6 ? normalize(side) : vec3(1.0, 0.0, 0.0);
            float pixel = max(-p.z, 0.0) / (abs(proj_y) * height);
            float w = max(half_width, pixel);
            return vec4(p + side * across * w, half_width / w);
        }
        """;

    private const string SparkShader =
        """
            shader_type spatial;
            render_mode unshaded, blend_add, depth_draw_never, cull_disabled, shadows_disabled, skip_vertex_transform;
            """
        + CommonCode
        + RibbonCode
        + """
            uniform float streaks;
            varying float heat;
            varying float dim;
            void vertex() {
                bool mote = UV2.x >= streaks;
                vec4 r = rnd(UV2.x, 11u);
                vec4 q = rnd(UV2.x, 12u);
                // Most sparks leave in a few loose jets, which keeps the burst lopsided.
                vec3 dir = on_sphere(r.xy);
                if (q.x < 0.8)
                    dir = normalize(on_sphere(rnd(floor(q.y * 6.0), 13u).xy) + dir * 0.5);
                float speed = mote ? mix(0.5, 3.4, pow(r.z, 1.4)) : mix(1.2, 6.5, pow(r.z, 2.0));
                float life = mote ? mix(0.5, 2.6, r.w * r.w) : mix(0.25, 1.7, pow(r.w, 1.7));
                float t = age / life;
                float lag = mote ? 0.012 : mix(0.03, 0.10, q.z);
                vec3 a = (MODELVIEW_MATRIX * vec4(dir * travel(speed, age), 1.0)).xyz;
                vec3 b = (MODELVIEW_MATRIX * vec4(dir * travel(speed, age - lag), 1.0)).xyz;
                float width = (mote ? 0.007 : mix(0.004, 0.013, pow(q.w, 3.0))) * length(MODEL_MATRIX[0].xyz);
                vec4 placed = ribbon(mix(a, b, UV.y), a - b, UV.x, width, PROJECTION_MATRIX[1][1], VIEWPORT_SIZE.y);
                VERTEX = placed.xyz;
                dim = placed.w;
                if (t >= 1.0 || warhead * r.x > 0.35)
                    VERTEX = vec3(0.0, 0.0, 1e6); // burnt out, or not thrown at all: behind the camera
                heat = 1.05 - 0.75 * t - (mote ? 0.12 : 0.0);
            }
            void fragment() {
                ALBEDO = fire_color(heat) * 1.8 * dim * (1.0 - abs(UV.x)) * (1.0 - UV.y);
            }
            """;

    // The slam at ignition: a ragged white blot that is gone within a few frames.
    private const string FlashShader =
        """
            shader_type spatial;
            render_mode unshaded, blend_add, depth_draw_never, cull_disabled, shadows_disabled, skip_vertex_transform;
            """
        + CommonCode
        + """
            const float LIFE = 0.13;
            uniform sampler2D noise_tex : repeat_enable, filter_linear_mipmap;
            void vertex() {
                float size = (0.35 + 0.75 * sqrt(age / LIFE)) * length(MODEL_MATRIX[0].xyz);
                UV = vec2(UV.x, UV.y * 2.0 - 1.0);
                VERTEX = (MODELVIEW_MATRIX * vec4(0.0, 0.0, 0.0, 1.0)).xyz + vec3(UV, 0.0) * size;
                // Pulled toward the camera at the same size on screen, so the hull that blew up cannot hide it.
                VERTEX *= max(1.0 - 0.9 * size / length(VERTEX), 0.2);
                if (age > LIFE)
                    VERTEX = vec3(0.0, 0.0, 1e6);
            }
            void fragment() {
                float r = length(UV);
                // Noise sampled along the direction from the middle gives ragged spokes, not a round glow.
                float n = texture(noise_tex, normalize(UV + 1e-4) * 0.13 + seed * 17.0 + r * 0.05).r;
                float body = smoothstep(1.0, 0.0, r * (0.75 + 0.9 * n));
                float fade = 1.0 - age / LIFE;
                ALBEDO = mix(vec3(1.0, 0.62, 0.3), vec3(1.0, 0.95, 0.88), body) * pow(body, 2.5) * 2.6 * fade;
            }
            """;

    private const string SmokeShader =
        """
            shader_type spatial;
            render_mode unshaded, blend_premul_alpha, depth_draw_never, cull_disabled, shadows_disabled, skip_vertex_transform;
            """
        + CommonCode
        + """
            const float GRID = 8.0;
            // Largest motion in each bake, as a fraction of a cell (mv_max_cell_fraction in its JSON).
            const vec3 MV_SCALE = vec3(0.01241, 0.01365, 0.01227);
            uniform sampler2DArray six_a : filter_linear_mipmap; // lit from right, top, back; opacity
            uniform sampler2DArray six_b : filter_linear_mipmap; // lit from left, bottom, front; fire
            uniform sampler2DArray mv : filter_linear;
            uniform sampler2D noise_tex : repeat_enable, filter_linear_mipmap;
            uniform sampler2D depth_tex : hint_depth_texture, filter_nearest, repeat_disable;
            uniform vec3 sun_dir = vec3(0.0, 1.0, 0.0);
            varying flat vec4 puff;    // burst number, cell time, heat, half size in units
            varying flat vec3 sun_in;  // sun direction in the puff's own right/up/toward-camera frame
            varying flat vec2 speckle; // where this puff samples the noise

            // The bake plays its first quarter second at 60 cells a second, then slows down.
            float cell_at(float t) {
                if (t < 0.25)
                    return t * 60.0;
                if (t < 1.6)
                    return 15.0 + (sqrt(0.0002918 + 0.0016667 * (t - 0.25)) - 0.017083) / 0.00083333;
                return min(55.0 + (t - 1.6) * 20.0, 63.0);
            }

            void vertex() {
                float id = UV2.x;
                bool main_puff = id < 0.5;
                vec4 r = rnd(id, 41u);
                vec4 q = rnd(id, 42u);
                vec4 s = rnd(id, 43u);
                float t = max(age - (main_puff ? 0.0 : 0.16 * (1.0 - 0.6 * warhead) * r.x), 0.0) * mix(0.55, 0.9, r.y);
                t += warhead * 0.09 * (1.0 - exp(-25.0 * age)); // a warhead's fire is out at once
                // The gas keeps coasting apart after the bake has settled.
                float spread = main_puff ? 0.12 : mix(0.3, 0.95, q.z);
                vec3 centre = on_sphere(q.xy) * spread * travel(1.0, t);
                float size = (main_puff ? 1.7 : mix(0.9, 1.45, r.z)) * (1.0 + 0.22 * t) * length(MODEL_MATRIX[0].xyz);

                // Roll about a fixed world axis, so the smoke does not turn with the pilot's camera.
                vec3 origin = (VIEW_MATRIX * vec4(MODEL_MATRIX[3].xyz, 1.0)).xyz;
                vec3 up = (VIEW_MATRIX * vec4(on_sphere(s.xy), 0.0)).xyz;
                vec3 back = normalize(-origin);
                vec3 right = normalize(cross(up, back));
                up = cross(back, right);
                if (s.z < 0.5)
                    right = -right; // mirrored bursts double the variety

                UV = vec2(UV.x * 0.5 + 0.5, UV.y);
                VERTEX = (MODELVIEW_MATRIX * vec4(centre, 1.0)).xyz
                    + (right * (UV.x - 0.5) + up * (0.5 - UV.y)) * 2.0 * size;
                // A warhead goes off against a hull: pull its fire toward the camera, at the same size on
                // screen, so that hull cannot swallow half of it.
                float pull = max(1.0 - 2.2 * warhead * length(MODEL_MATRIX[0].xyz) / length(origin), 0.3);
                VERTEX *= pull;
                size *= pull;
                vec3 sun = (VIEW_MATRIX * vec4(sun_dir, 0.0)).xyz;
                sun_in = vec3(dot(sun, right), dot(sun, up), dot(sun, back));
                puff = vec4(mod(floor(r.w * 3.0) + id, 3.0), cell_at(t), mix(0.85, 1.15, q.w), size);
                speckle = s.zw * 7.0;
            }

            vec3 cell_uv(vec2 uv, float cell) {
                vec2 at = vec2(mod(cell, GRID), floor(cell / GRID));
                return vec3((at + clamp(uv, 0.004, 0.996)) / GRID, puff.x);
            }

            void fragment() {
                float cell = floor(puff.y);
                float next = min(cell + 1.0, 63.0);
                float blend = puff.y - cell;
                vec2 motion = (texture(mv, cell_uv(UV, cell)).rg - 0.5) * 2.0 * MV_SCALE[int(puff.x)] * vec2(1.0, -1.0);
                vec3 uv0 = cell_uv(UV - motion * blend, cell);
                vec3 uv1 = cell_uv(UV + motion * (1.0 - blend), next);
                vec4 a = mix(texture(six_a, uv0), texture(six_a, uv1), blend);
                vec4 b = mix(texture(six_b, uv0), texture(six_b, uv1), blend);

                // Fine erosion: adds detail the bake is too coarse for, and tears the smoke open as it ages.
                float n = texture(noise_tex, UV * 1.7 + speckle).r * 0.65 + texture(noise_tex, UV * 4.9 - speckle).r * 0.35;
                float thin = smoothstep(0.25, 2.4, age);
                float cut = n * (0.08 + 0.4 * thin);
                // A warhead's is dense while it burns, so it reads against a bright hull too.
                float dense = warhead * (1.0 - smoothstep(0.35, 1.0, age));
                float density = mix(0.62, 0.95, dense) * smoothstep(cut, cut + mix(0.75, 0.3, dense), a.a) * (1.0 - thin * thin);

                // Soft where it cuts through a hull, and gone before it can fill the cockpit.
                float depth = texture(depth_tex, SCREEN_UV).x;
                vec4 behind = INV_PROJECTION_MATRIX * vec4(SCREEN_UV * 2.0 - 1.0, depth, 1.0);
                density *= clamp((VERTEX.z - behind.z / behind.w) / (0.3 * puff.w), 0.0, 1.0);
                density *= smoothstep(0.1, 0.9, -VERTEX.z / puff.w);

                vec3 weight = sun_in * sun_in;
                vec3 facing = mix(b.rgb, a.rgb, step(0.0, sun_in));
                vec3 around = (a.rgb + b.rgb) * 0.5;
                // The square deepens the folds, which the bake's own scattering leaves rather flat.
                float lit = dot(facing, weight);
                vec3 light = vec3(1.0, 0.95, 0.88) * lit * lit * 2.6 + vec3(0.05, 0.055, 0.07);
                // Fire deep inside keeps lighting the smoke from within for a moment.
                light += vec3(1.0, 0.36, 0.07) * dot(around, vec3(0.333)) * 9.0 * exp(-age * 3.6);
                float burning = smoothstep(0.05, 0.3, b.a);
                float heat = b.a * puff.z * (0.55 + 0.75 * n) * (1.0 - 0.5 * smoothstep(0.0, 0.6, age));
                // A warhead's whole cloud burns, not just the bake's core. It cools from its thin edges
                // inward, the noise leaving dark folds between the last flames.
                float flame = (1.35 - 1.25 * age) * (0.3 + 1.0 * n) * mix(0.55, 1.0, smoothstep(0.1, 0.8, a.a)) * puff.z;
                flame *= warhead;
                heat = max(heat, flame);
                burning = max(burning, smoothstep(0.12, 0.42, flame));
                vec3 smoke = vec3(0.085, 0.077, 0.07) * light * (1.0 - 0.9 * burning) * (1.0 - 0.45 * warhead);
                ALBEDO = (smoke + fire_color(heat) * burning) * density;
                ALPHA = density;
            }
            """;

    private const string StreamerShader =
        """
            shader_type spatial;
            render_mode unshaded, blend_premul_alpha, depth_draw_never, cull_disabled, shadows_disabled, skip_vertex_transform;
            """
        + CommonCode
        + RibbonCode
        + """
            const float TRAIL = 0.9; // seconds of flight the ribbon covers
            uniform sampler2D noise_tex : repeat_enable, filter_linear_mipmap;
            varying float since; // how long ago this point of the trail was laid
            varying float life;
            varying float dim;
            varying float row;
            void vertex() {
                float id = UV2.x;
                vec4 r = rnd(id, 21u);
                float speed = piece_speed(id);
                vec3 dir = piece_dir(id);
                since = UV.y * min(age, TRAIL);
                life = mix(0.7, 1.9, r.x);
                float laid = travel(speed, age - since);
                // Hot gas left behind drifts off the straight line.
                vec3 drift = on_sphere(rnd(id, 22u).xy) * sin(laid * mix(5.0, 11.0, r.y) + r.z * 6.28) * 0.09 * since;
                vec3 step_dir = (MODELVIEW_MATRIX * vec4(dir, 0.0)).xyz;
                vec3 p = (MODELVIEW_MATRIX * vec4(dir * laid + drift, 1.0)).xyz;
                float width = mix(0.010, 0.028, r.w * r.w) * (0.6 + 2.6 * since) * length(MODEL_MATRIX[0].xyz);
                vec4 placed = ribbon(p, step_dir, UV.x, width, PROJECTION_MATRIX[1][1], VIEWPORT_SIZE.y);
                VERTEX = thrown(id) ? placed.xyz : vec3(0.0, 0.0, 1e6);
                dim = placed.w;
                row = r.y * 7.0 + laid * 0.55;
            }
            void fragment() {
                float n = texture(noise_tex, vec2(row, UV.x * 0.16 + row * 0.13)).r;
                float body = 1.0 - UV.x * UV.x;
                float fade = clamp(1.0 - age / life, 0.0, 1.0);
                float tail = 1.0 - since / TRAIL;
                float density = smoothstep(0.0, 0.55, body * tail - 0.75 * n * (0.3 + since)) * fade * dim;
                float heat = (0.95 - 1.5 * since - 0.35 * age) * (0.55 + 0.9 * n);
                ALBEDO = fire_color(heat) * density * 1.1 + vec3(0.035, 0.03, 0.028) * density;
                ALPHA = density * 0.7;
            }
            """;

    private const string DebrisShader =
        """
            shader_type spatial;
            render_mode cull_disabled, shadows_disabled;
            """
        + CommonCode
        + """
            uniform sampler2D albedo_tex : source_color, filter_linear_mipmap;
            uniform sampler2D normal_tex : hint_normal, filter_linear_mipmap;
            uniform sampler2D orm_tex : filter_linear_mipmap;
            varying float cooling;
            vec3 spin(vec3 v, vec3 axis, float c, float s) {
                return v * c + cross(axis, v) * s + axis * dot(axis, v) * (1.0 - c);
            }
            void vertex() {
                float id = UV2.x;
                bool big = id >= 40.0;
                vec4 r = rnd(id, 31u);
                vec3 axis = on_sphere(rnd(id, 32u).xy);
                float a = r.x * 6.28 + age * (big ? mix(0.6, 2.4, r.y) : mix(2.0, 9.0, r.y));
                float life = mix(2.4, 3.6, r.z);
                float size = !thrown(id) ? 0.0 : big ? mix(0.18, 0.27, r.w) : mix(0.045, 0.13, r.w * r.w);
                size *= 1.0 - smoothstep(0.75, 1.0, age / life); // shrinks away instead of popping
                float c = cos(a);
                float s = sin(a);
                VERTEX = spin(VERTEX * size, axis, c, s) + piece_dir(id) * travel(piece_speed(id), age);
                NORMAL = spin(NORMAL, axis, c, s);
                TANGENT = spin(TANGENT, axis, c, s);
                BINORMAL = spin(BINORMAL, axis, c, s);
                cooling = 1.15 - age * mix(0.2, 0.42, rnd(id, 32u).z);
            }
            void fragment() {
                vec3 orm = texture(orm_tex, UV).rgb;
                ALBEDO = texture(albedo_tex, UV).rgb;
                NORMAL_MAP = texture(normal_tex, UV).rgb;
                AO = orm.r * COLOR.g;
                ROUGHNESS = orm.g;
                METALLIC = orm.b;
                // Glows from the torn edges inward, and the glow draws back to them as the metal cools.
                EMISSION = fire_color(COLOR.r * 1.2 * cooling - 0.2 * (1.0 - cooling)) * 1.2;
            }
            """;
}
