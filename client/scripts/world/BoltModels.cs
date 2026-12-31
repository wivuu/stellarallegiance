using System;
using System.Collections.Generic;
using Godot;
using StellarAllegiance.Shared;

// Builds what a gun's shots look like from the `bolt:` block of its projectile (BoltLookDef). Every shot of one
// look shares one mesh and one material, and the turning runs in the shader, so BoltField draws them all at once.
//
// A mesh stacks up to four layers, all in one surface: the body (core, strands, ridges or rings), a soft glow
// around it, and a flare that always faces the camera, because a pilot sees their own shots from straight behind.
public static class BoltModels
{
    // The layers, as the shader reads them from UV2.y.
    private const float Halo = 0f,
        Core = 1f,
        Strand = 2f,
        Ring = 3f,
        Star = 4f,
        Flare = 5f;

    private const float TwistTurns = 1.25f; // how far strands and ridges wind over the length
    private const float DrillTurns = 0.6f;

    private static readonly Dictionary<BoltLookDef, (Mesh Mesh, ShaderMaterial Mat)> Cache = new();
    private static readonly Shader BoltShader = new() { Code = Code };

    internal static void WarmShaders() => _ = BoltShader;

    // What every bolt of this look shares. It flies along +Z, centred.
    public static (Mesh Mesh, ShaderMaterial Material) Of(in BoltLookDef look)
    {
        if (!Cache.TryGetValue(look, out var model))
            Cache[look] = model = (Build(look), NewMaterial(look));
        return model;
    }

    // A single one as a node, to show it off or to warm it up. The bolts in flight are drawn by BoltField.
    public static MeshInstance3D New(in BoltLookDef look)
    {
        var (mesh, material) = Of(look);
        return new MeshInstance3D
        {
            Mesh = mesh,
            MaterialOverride = material,
            Rotation = new Vector3(0f, 0f, GD.Randf() * Mathf.Tau), // so a volley doesn't turn in step
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            ExtraCullMargin = 4f, // the shader widens distant bolts and turns the flare
        };
    }

    public static Color ColorOf(uint rgba) => new(rgba);

    private static ShaderMaterial NewMaterial(in BoltLookDef look)
    {
        var mat = new ShaderMaterial { Shader = BoltShader };
        mat.SetShaderParameter("tint", ColorOf(look.Color));
        mat.SetShaderParameter("core_tint", ColorOf(look.CoreColor));
        mat.SetShaderParameter("glow", look.Glow);
        mat.SetShaderParameter("opacity", look.Opacity);
        mat.SetShaderParameter("spin", look.Spin);
        mat.SetShaderParameter("tail", look.Shape == BoltShape.Rings ? 0f : 1f);
        return mat;
    }

    private static Mesh Build(BoltLookDef look)
    {
        var sheet = new Sheet();
        float r = look.Radius,
            length = look.Length,
            haloRadius = r * look.Halo;
        int count = Math.Max(1, (int)look.Count);

        switch (look.Shape)
        {
            case BoltShape.Twist:
                Body(r * 0.4f, length, Core);
                for (int i = 0; i < count; i++)
                    WindStrand(i * Mathf.Tau / count);
                break;
            case BoltShape.Drill:
                sheet.Add(
                    8 * count,
                    24,
                    Core,
                    (around, along) =>
                    {
                        float ridge = Ridge(around, along);
                        return Lathe(around, along, r * (0.6f + 0.4f * ridge), length);
                    },
                    (_, along) => r * Taper(along),
                    Ridge
                );
                break;
            case BoltShape.Rings:
                for (int i = 0; i < count; i++)
                    AddRing(count == 1 ? 1f : i / (count - 1f), count == 1 ? 0f : (i / (count - 1f) - 0.5f) * length);
                return sheet.Commit(); // hollow: no glow or flare in the middle
            case BoltShape.Star:
                sheet.Add(
                    12 * count,
                    20,
                    Star,
                    (around, along) =>
                    {
                        float a = around * Mathf.Tau;
                        float reach = r * StarReach(around) * StarProfile(along);
                        return new Vector3(Mathf.Cos(a) * reach, Mathf.Sin(a) * reach, (along - 0.5f) * length);
                    },
                    (_, along) => r * StarProfile(along),
                    (around, along) => StarReach(around) * StarProfile(along)
                );
                sheet.AddFlare(new Vector3(0f, 0f, length * 0.1f), haloRadius);
                return sheet.Commit(); // a glow around the body would read as a tail
            default:
                Body(r, length, Core);
                break;
        }
        Body(haloRadius, length + haloRadius, Halo);
        sheet.AddFlare(new Vector3(0f, 0f, length * 0.2f), haloRadius * 1.3f);
        return sheet.Commit();

        void Body(float radius, float over, float layer) =>
            sheet.Add(
                12,
                16,
                layer,
                (around, along) => Lathe(around, along, radius, over),
                (_, along) => radius * Taper(along),
                (_, _) => 1f
            );

        float Ridge(float around, float along) =>
            0.5f + 0.5f * Mathf.Cos(count * (around * Mathf.Tau - along * DrillTurns * Mathf.Tau));

        // Short, stubby points.
        float StarReach(float around)
        {
            float point = around * count;
            float off = 2f * Mathf.Abs(point - Mathf.Round(point)); // 0 on a point, 1 in a notch
            return Mathf.Lerp(1f, 0.5f, off);
        }

        void WindStrand(float phase)
        {
            float thick = r * look.Thickness;
            sheet.Add(
                6,
                28,
                Strand,
                (around, along) =>
                {
                    float swell = Mathf.Sqrt(Mathf.Sin(Mathf.Pi * Mathf.Clamp(along, 0.004f, 0.996f)));
                    float angle = phase + along * TwistTurns * Mathf.Tau;
                    var radial = new Vector3(Mathf.Cos(angle), Mathf.Sin(angle), 0f);
                    float orbit = r * (1f - look.Thickness) * swell;
                    var side = new Vector3(-radial.Y, radial.X, 0f);
                    var tangent = (side * orbit * TwistTurns * Mathf.Tau + Vector3.Back * length).Normalized();
                    var across = tangent.Cross(radial);
                    float a = around * Mathf.Tau;
                    return radial * orbit
                        + Vector3.Back * (along - 0.5f) * length
                        + (radial * Mathf.Cos(a) + across * Mathf.Sin(a)) * thick * swell;
                },
                (_, _) => thick,
                (_, _) => 1f
            );
        }

        // `place`: 0 = the last ring, 1 = the first and largest.
        void AddRing(float place, float z)
        {
            float size = r * Mathf.Lerp(0.55f, 1f, place);
            float thick = r * look.Thickness;
            Torus(thick, Ring);
            Torus(thick * look.Halo, Halo);

            void Torus(float tube, float layer) =>
                sheet.Add(
                    8,
                    40,
                    layer,
                    (around, along) =>
                    {
                        float a = around * Mathf.Tau,
                            b = along * Mathf.Tau;
                        float reach = size + tube * Mathf.Cos(a);
                        return new Vector3(Mathf.Cos(b) * reach, Mathf.Sin(b) * reach, z + tube * Mathf.Sin(a));
                    },
                    (_, _) => tube,
                    // Two bright arcs per ring: without them nobody could see it turn.
                    (_, along) => Mathf.Lerp(0.5f, 1f, place) * (0.58f + 0.42f * Mathf.Cos(2f * along * Mathf.Tau))
                );
        }
    }

    // Thin at the tail, round at the nose.
    private static float Taper(float along) =>
        along < 0.75f
            ? Mathf.Lerp(0.08f, 1f, Mathf.Pow(along / 0.75f, 0.8f))
            : Mathf.Sqrt(Mathf.Max(0f, 1f - Mathf.Pow((along - 0.75f) / 0.25f, 2f)));

    // Hollow slopes fore and aft, so it is a star from the side too; the rear point is a little longer.
    private static float StarProfile(float along) =>
        Mathf.Pow(Mathf.Max(0f, along < 0.6f ? along / 0.6f : (1f - along) / 0.4f), 2.2f);

    private static Vector3 Lathe(float around, float along, float radius, float length)
    {
        float a = around * Mathf.Tau;
        float r = radius * Taper(along);
        return new Vector3(Mathf.Cos(a) * r, Mathf.Sin(a) * r, (along - 0.5f) * length);
    }

    // Collects the layers of one bolt into a single surface.
    private sealed class Sheet
    {
        private readonly List<Vector3> _points = new();
        private readonly List<Vector3> _normals = new();
        private readonly List<Vector2> _uv = new(); // along the bolt, brightness (flare: the corner)
        private readonly List<Vector2> _uv2 = new(); // half thickness in units, layer
        private readonly List<int> _indices = new();

        // A grid bent into a tube by `at(around, along)`, both 0..1.
        public void Add(
            int columns,
            int rows,
            float layer,
            Func<float, float, Vector3> at,
            Func<float, float, float> thickness,
            Func<float, float, float> light
        )
        {
            const float Step = 0.002f;
            int first = _points.Count;
            for (int row = 0; row <= rows; row++)
            for (int col = 0; col <= columns; col++)
            {
                float u = (float)col / columns,
                    v = (float)row / rows;
                // The ends close to a point, where a slope can't be measured: take it just beside them.
                float inner = Mathf.Clamp(v, 0.01f, 0.99f);
                Vector3 du = at(u + Step, inner) - at(u - Step, inner);
                Vector3 dv = at(u, inner + Step) - at(u, inner - Step);
                _points.Add(at(u, v));
                _normals.Add(du.Cross(dv).Normalized());
                _uv.Add(new Vector2(v, light(u, v)));
                _uv2.Add(new Vector2(Mathf.Max(thickness(u, v), 1e-3f), layer));
            }
            // A tube's own middle tells outside from inside.
            Vector3 middle = (at(0f, 0.5f) + at(0.5f, 0.5f)) * 0.5f;
            Vector3 rim = at(0f, 0.5f);
            Vector3 slope = (at(Step, 0.5f) - at(-Step, 0.5f)).Cross(at(0f, 0.5f + Step) - at(0f, 0.5f - Step));
            bool inward = slope.Dot(rim - middle) < 0f;
            if (inward)
                for (int i = first; i < _normals.Count; i++)
                    _normals[i] = -_normals[i];

            for (int row = 0; row < rows; row++)
            for (int col = 0; col < columns; col++)
            {
                int a = first + row * (columns + 1) + col,
                    b = a + 1,
                    c = a + columns + 1,
                    d = c + 1;
                // Godot's front faces are clockwise.
                _indices.AddRange(inward ? new[] { a, b, c, b, d, c } : new[] { a, c, b, b, c, d });
            }
        }

        public void AddFlare(Vector3 centre, float size)
        {
            int first = _points.Count;
            foreach (var corner in new Vector2[] { new(-1f, -1f), new(1f, -1f), new(-1f, 1f), new(1f, 1f) })
            {
                _points.Add(centre);
                _normals.Add(Vector3.Back);
                _uv.Add(corner);
                _uv2.Add(new Vector2(size, Flare));
            }
            _indices.AddRange(new[] { first, first + 2, first + 1, first + 1, first + 2, first + 3 });
        }

        public ArrayMesh Commit()
        {
            var arrays = new Godot.Collections.Array();
            arrays.Resize((int)Mesh.ArrayType.Max);
            arrays[(int)Mesh.ArrayType.Vertex] = _points.ToArray();
            arrays[(int)Mesh.ArrayType.Normal] = _normals.ToArray();
            arrays[(int)Mesh.ArrayType.TexUV] = _uv.ToArray();
            arrays[(int)Mesh.ArrayType.TexUV2] = _uv2.ToArray();
            arrays[(int)Mesh.ArrayType.Index] = _indices.ToArray();
            var mesh = new ArrayMesh();
            mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
            return mesh;
        }
    }

    // Premultiplied blending lets one surface both cover (ALPHA) and add light (ALBEDO with ALPHA 0).
    private const string Code = """
        shader_type spatial;
        render_mode unshaded, blend_premul_alpha, cull_back, depth_draw_never, shadows_disabled;

        uniform vec4 tint : source_color;
        uniform vec4 core_tint : source_color;
        uniform float glow = 1.0;
        uniform float opacity = 1.0;
        uniform float spin = 0.0;
        uniform float tail = 1.0; // 1 = the glow fades toward the tail; 0 for rings, which have none

        const float MIN_PIXELS = 0.7; // half of the thinnest a body is drawn, however far away

        varying float dim;

        void vertex() {
            float turn = TIME * spin * TAU;
            mat2 roll = mat2(vec2(cos(turn), sin(turn)), vec2(-sin(turn), cos(turn)));
            VERTEX.xy = roll * VERTEX.xy;
            NORMAL.xy = roll * NORMAL.xy;

            // A distant tracer thinner than a pixel would flicker: keep its width and take off light instead.
            float away = max(-(MODELVIEW_MATRIX * vec4(VERTEX, 1.0)).z, 0.01);
            float need = MIN_PIXELS * 2.0 * away / (abs(PROJECTION_MATRIX[1][1]) * VIEWPORT_SIZE.y);
            float size = max(UV2.x, need);
            dim = sqrt(UV2.x / size);
            if (UV2.y > 4.5) {
                mat3 to_model = transpose(mat3(MODEL_MATRIX));
                VERTEX += to_model * (INV_VIEW_MATRIX[0].xyz * UV.x + INV_VIEW_MATRIX[1].xyz * UV.y) * size;
            } else {
                VERTEX += NORMAL * (size - UV2.x);
            }
        }

        void fragment() {
            float facing = abs(dot(normalize(NORMAL), VIEW));
            float layer = UV2.y;
            float soft = smoothstep(0.05, 0.85, facing); // bodies melt into their glow instead of ending in an outline
            vec3 light;
            float cover = 0.0;
            if (layer < 0.5) { // halo
                light = tint.rgb * 0.34 * pow(facing, 5.0) * mix(1.0, smoothstep(0.0, 0.5, UV.x), tail) * UV.y;
            } else if (layer < 1.5) { // core; UV.y is the height of a drill's ridge
                float heat = smoothstep(0.1, 0.7, UV.x) * smoothstep(0.35, 0.95, facing) * UV.y;
                light = mix(tint.rgb * mix(0.25, 1.3, UV.y), core_tint.rgb * 1.9, heat);
                light *= soft;
                cover = opacity * soft * soft;
            } else if (layer < 2.5) { // strand
                light = tint.rgb * 1.2 + core_tint.rgb * 0.4 * pow(facing, 6.0);
                light *= soft;
                cover = opacity * soft * soft;
            } else if (layer < 3.5) { // ring: light without an outline, thinning out toward its edges
                float wave = 0.7 + 0.3 * sin(UV.x * TAU * 5.0 - TIME * 11.0) * sin(UV.x * TAU * 3.0 + TIME * 7.0);
                light = (tint.rgb * 0.9 * pow(facing, 2.5) + core_tint.rgb * 0.5 * pow(facing, 9.0)) * UV.y * wave;
                cover = opacity * facing * facing;
            } else if (layer < 4.5) { // star; UV.y is the distance from the axis: hot middle, points that fade out
                float fade = 1.0 - smoothstep(0.3, 1.0, UV.y);
                fade *= smoothstep(0.05, 0.45, UV.x) * smoothstep(1.0, 0.7, UV.x);
                light = mix(core_tint.rgb * 1.8, tint.rgb * 1.2, smoothstep(0.0, 0.45, UV.y)) * fade;
                cover = opacity * fade * fade;
            } else { // flare, with the hot spot a pilot sees of a shot from straight behind
                float near = max(0.0, 1.0 - length(UV));
                light = tint.rgb * 0.45 * pow(near, 2.5) + core_tint.rgb * 0.9 * pow(near, 9.0);
            }
            ALBEDO = light * glow * dim;
            ALPHA = cover * dim;
        }
        """;
}
