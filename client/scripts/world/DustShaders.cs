// The GLSL behind a dusty sector. The steps, in the order they run:
//   Detail     once:       a small tiling 3D noise that breaks the clouds up close to the camera
//   Density    per sector: the streamed clouds, warped and torn by fractal noise, into a 3D texture
//   Light      per sector: how much sunlight and skylight reaches each point of that texture
//   March      per frame:  half-resolution rays through the result, stopped by the depth buffer
//   Denoise    per frame:  averages out the pattern March offsets its rays with
//   Composite  per frame:  onto the full-resolution picture, following the edges in the depth buffer
//   CoverCopy  per frame:  the same onto the copy of the picture that a warp gate's lens bends
// The noise hashes integers, so every GPU grows the same clouds.
public static class DustShaders
{
    private const string Noise = """
        uvec3 pcg3(uvec3 v) {
            v = v * 1664525u + 1013904223u;
            v.x += v.y * v.z; v.y += v.z * v.x; v.z += v.x * v.y;
            v ^= v >> 16u;
            v.x += v.y * v.z; v.y += v.z * v.x; v.z += v.x * v.y;
            return v;
        }
        vec3 hash3(ivec3 c) { return vec3(pcg3(uvec3(c)) >> 8u) / 16777215.0; }
        ivec3 wrapped(ivec3 c, int period) { return period > 0 ? ((c % period) + period) % period : c; }
        // period 0 = never repeats
        float noise(vec3 p, int period) {
            ivec3 i = ivec3(floor(p));
            vec3 f = p - vec3(i);
            f = f * f * f * (f * (f * 6.0 - 15.0) + 10.0);
            float v[8];
            for (int k = 0; k < 8; k++)
                v[k] = hash3(wrapped(i + ivec3(k & 1, (k >> 1) & 1, k >> 2), period)).x;
            return mix(mix(mix(v[0], v[1], f.x), mix(v[2], v[3], f.x), f.y),
                       mix(mix(v[4], v[5], f.x), mix(v[6], v[7], f.x), f.y), f.z);
        }
        float fbm(vec3 p, int octaves, int period) {
            float sum = 0.0, amp = 0.5, total = 0.0;
            for (int i = 0; i < octaves; i++) {
                sum += amp * noise(p, period);
                total += amp;
                amp *= 0.5;
                p = p * 2.0 + (period > 0 ? vec3(0.0) : vec3(17.3, 9.1, 31.7));
                period *= 2;
            }
            return sum / total;
        }
        """;

    public const string Detail =
        "#version 450\n"
        + Noise
        + """

            layout(local_size_x = 8, local_size_y = 8, local_size_z = 8) in;
            layout(r8, set = 0, binding = 0) uniform restrict writeonly image3D result;
            layout(push_constant, std430) uniform Push { ivec4 first; } push;

            float cells(vec3 p, int period) { // 1 at a cell's heart, 0 between cells: round billows
                ivec3 i = ivec3(floor(p));
                vec3 f = p - vec3(i);
                float d = 1.0;
                for (int z = -1; z <= 1; z++) for (int y = -1; y <= 1; y++) for (int x = -1; x <= 1; x++) {
                    ivec3 o = ivec3(x, y, z);
                    vec3 r = vec3(o) + hash3(wrapped(i + o, period) + 77) - f;
                    d = min(d, dot(r, r));
                }
                return 1.0 - sqrt(d);
            }
            void main() {
                ivec3 at = ivec3(gl_GlobalInvocationID) + push.first.xyz;
                vec3 p = (vec3(at) + 0.5) / vec3(imageSize(result));
                vec3 q = p + 0.05 * (vec3(noise(p * 5.0, 5), noise(p * 5.0 + 0.5, 5), noise(p.zxy * 5.0, 5)) - 0.5);
                float billow = 0.6 * cells(q * 4.0, 4) + 0.28 * cells(q * 9.0, 9) + 0.12 * cells(q * 19.0, 19);
                float soft = fbm(p * 4.0, 5, 4);
                imageStore(result, at, vec4(clamp(mix(billow, soft, 0.45) * 1.25, 0.0, 1.0)));
            }
            """;

    // Half the size again: far samples lie many texels apart, and reading the full size for them is slow.
    public const string Shrink =
        "#version 450\n"
        + """
            layout(local_size_x = 8, local_size_y = 8, local_size_z = 8) in;
            layout(r8, set = 0, binding = 0) uniform restrict readonly image3D source;
            layout(r8, set = 0, binding = 1) uniform restrict writeonly image3D result;
            layout(push_constant, std430) uniform Push { ivec4 first; } push;
            void main() {
                ivec3 at = ivec3(gl_GlobalInvocationID) + push.first.xyz;
                float sum = 0.0;
                for (int i = 0; i < 8; i++)
                    sum += imageLoad(source, at * 2 + ivec3(i & 1, (i >> 1) & 1, i >> 2)).r;
                imageStore(result, at, vec4(sum / 8.0));
            }
            """;

    // Shared by Density and Light: what a sector's bake needs to know.
    private const string BakeInput = """
        struct Cloud { vec4 x, y, z; vec4 weight; }; // rows that take a world point into the cloud's unit ball
        layout(std140, set = 0, binding = 0) uniform Bake {
            vec4 box_min;   // w: extinction per unit at full density
            vec4 box_size;  // w: typical cloud radius
            vec4 to_sun;
            ivec4 seed;     // w: number of clouds
        };
        layout(push_constant, std430) uniform Push { ivec4 first; } push;
        """;

    public const string Density =
        "#version 450\n"
        + Noise
        + BakeInput
        + """

            layout(local_size_x = 8, local_size_y = 8, local_size_z = 8) in;
            layout(std430, set = 0, binding = 1) restrict readonly buffer Clouds { Cloud clouds[]; };
            layout(rgba8, set = 0, binding = 2) uniform restrict writeonly image3D result;

            void main() {
                ivec3 at = ivec3(gl_GlobalInvocationID) + push.first.xyz;
                ivec3 dim = imageSize(result);
                if (any(greaterThanEqual(at, dim))) return;
                vec3 uvw = (vec3(at) + 0.5) / vec3(dim);
                vec3 p = box_min.xyz + uvw * box_size.xyz;
                vec3 s = p / box_size.w + vec3(seed.xyz);

                // Bend space first, so that round clouds come out as drawn-out, folded shapes.
                vec3 warp = vec3(fbm(s * 1.1, 3, 0), fbm(s * 1.1 + 40.7, 3, 0), fbm(s * 1.1 + 81.3, 3, 0)) - 0.5;
                vec3 bent = p + warp * box_size.w * 1.1;
                float sum = 0.0;
                for (int i = 0; i < seed.w; i++) {
                    vec4 b = vec4(bent, 1.0);
                    vec3 q = vec3(dot(clouds[i].x, b), dot(clouds[i].y, b), dot(clouds[i].z, b));
                    float f = max(0.0, 1.0 - dot(q, q));
                    sum += f * clouds[i].weight.x;
                }
                float cover = 1.0 - exp(-2.2 * sum);

                float body = fbm(s * 2.1 + warp * 1.4, 5, 0);
                float strand = 1.0 - abs(2.0 * fbm(s * 2.7 + warp * 2.2 + 11.0, 4, 0) - 1.0);
                float n = smoothstep(0.24, 0.80, body * 0.62 + strand * strand * 0.38);
                // Little cover leaves only the peaks of the noise standing; full cover leaves holes in its valleys.
                float d = clamp((n - (1.0 - cover) * 0.92) / 0.62, 0.0, 1.0);
                d *= smoothstep(0.0, 0.25, cover);
                vec3 wall = smoothstep(vec3(0.0), vec3(0.06), uvw) * smoothstep(vec3(0.0), vec3(0.06), 1.0 - uvw);
                d *= wall.x * wall.y * wall.z;
                float tint = smoothstep(0.35, 0.65, fbm(s * 1.7 + 63.0, 3, 0));
                imageStore(result, at, vec4(d, 0.0, 0.0, tint));
            }
            """;

    // r density, g square root of the sunlight that gets through, b skylight, a which of the two tints
    public const string Light =
        "#version 450\n"
        + BakeInput
        + """

            layout(local_size_x = 8, local_size_y = 8, local_size_z = 8) in;
            layout(set = 0, binding = 1) uniform sampler3D density;
            layout(rgba8, set = 0, binding = 2) uniform restrict writeonly image3D result;

            float thickness(vec3 p, vec3 dir, float first, float growth, int steps) {
                float sum = 0.0, t = 0.0, dt = first;
                for (int i = 0; i < steps; i++) {
                    vec3 uvw = (p + dir * (t + dt * 0.5) - box_min.xyz) / box_size.xyz;
                    if (any(lessThan(uvw, vec3(0.0))) || any(greaterThan(uvw, vec3(1.0)))) break;
                    sum += textureLod(density, uvw, 0.0).r * dt;
                    t += dt;
                    dt *= growth;
                }
                return sum * box_min.w;
            }
            void main() {
                ivec3 at = ivec3(gl_GlobalInvocationID) + push.first.xyz;
                ivec3 dim = imageSize(result);
                if (any(greaterThanEqual(at, dim))) return;
                vec3 uvw = (vec3(at) + 0.5) / vec3(dim);
                vec3 p = box_min.xyz + uvw * box_size.xyz;
                float voxel = box_size.x / float(dim.x);
                vec4 d = texelFetch(density, at, 0);
                float sun = exp(-thickness(p, to_sun.xyz, voxel, 1.09, 30));
                float sky = 0.0;
                const vec3 dirs[6] = vec3[](vec3(0.8, 0.6, 0.0), vec3(-0.8, 0.6, 0.0), vec3(0.0, 0.6, 0.8),
                                            vec3(0.0, -0.6, -0.8), vec3(0.6, -0.8, 0.0), vec3(-0.6, -0.5, 0.62));
                for (int i = 0; i < 6; i++)
                    sky += exp(-thickness(p, dirs[i], voxel * 1.5, 1.8, 5));
                imageStore(result, at, vec4(d.r, sqrt(sun), sky / 6.0, d.a));
            }
            """;

    // The sector as March sees it; laid out by DustVolumes.PackLook.
    private const string LookInput = """
        layout(std140, set = 0, binding = 0) uniform Look {
            vec4 box_min;   // w: extinction per unit at full density
            vec4 box_size;
            vec4 to_sun;    // w: 1 when rocks cast shadows
            vec4 sun;       // rgb: sunlight
            vec4 sky;       // rgb: light from everywhere else
            vec4 warm;      // the dust's two tints
            vec4 cool;
            vec4 shadow_u;  // a world point's place on the shadow map: dot(xyz, p) + w
            vec4 shadow_v;
            vec4 shadow_d;  // and its distance down-sun
        };
        """;

    // The depth buffer of the picture under way. Under MSAA only the multisampled one is filled in this early,
    // so March and Composite exist twice, the second time with MSAA defined.
    public const string Multisampled = "#define MSAA\n";
    private const string FullDepth = """
        #ifdef MSAA
        #define DEPTH_TEXTURE sampler2DMS
        #else
        #define DEPTH_TEXTURE sampler2D
        #endif

        """;

    private const string View = """
        layout(push_constant, std430) uniform Push {
            vec4 eye;       // both w: the terms of the projection that make depth out of distance
            vec4 right;     // reaches the picture's right edge at distance 1
            vec4 up;
            vec4 ahead;
            ivec4 size;     // full, half
        } push;
        // Distance in front of the camera. Depth is reversed: 0 is the sky, which comes out at the far plane.
        float distance_of(float depth) { return push.eye.w / (depth + push.right.w); }
        """;

    // Without its #version line: see Multisampled.
    public const string March =
        FullDepth
        + LookInput
        + View
        + """

            layout(local_size_x = 8, local_size_y = 8) in;
            layout(set = 0, binding = 1) uniform sampler3D volume;
            layout(set = 0, binding = 2) uniform sampler3D detail;
            layout(set = 0, binding = 3) uniform sampler2D shadow_map;
            layout(set = 0, binding = 4) uniform DEPTH_TEXTURE depth_tex;
            layout(rgba16f, set = 0, binding = 5) uniform restrict writeonly image2D result;   // light added, share let through
            layout(r32f, set = 0, binding = 6) uniform restrict writeonly image2D result_depth;

            // 1 = scatters equally in all directions
            float lobe(float c, float g) { return (1.0 - g * g) / pow(1.0 + g * g - 2.0 * g * c, 1.5); }

            float rock_shadow(vec3 p) {
                vec2 uv = vec2(dot(shadow_u.xyz, p) + shadow_u.w, dot(shadow_v.xyz, p) + shadow_v.w);
                vec2 s = textureLod(shadow_map, uv, 0.0).rg; // how far down-sun the rock is, distance outside its outline
                float behind = dot(shadow_d.xyz, p) + shadow_d.w - s.r;
                if (behind <= 0.0) return 1.0;
                // A little wider than life: the dust is thin enough to see through a rock's true shadow without noticing it.
                float soft = 5.0 + behind * 0.016;
                float dark = 1.0 - smoothstep(-soft, soft, s.g - 4.0);
                return 1.0 - dark * exp(-behind / 1000.0);
            }

            void main() {
                ivec2 at = ivec2(gl_GlobalInvocationID.xy);
                if (any(greaterThanEqual(at, push.size.zw))) return;

                // Of the four pixels underneath keep the nearest or the farthest in turn, so that both sides of an
                // edge survive for Composite to pick from.
                ivec2 full = at * 2;
                float a = texelFetch(depth_tex, min(full, push.size.xy - 1), 0).r;
                float b = texelFetch(depth_tex, min(full + ivec2(1, 0), push.size.xy - 1), 0).r;
                float c = texelFetch(depth_tex, min(full + ivec2(0, 1), push.size.xy - 1), 0).r;
                float d = texelFetch(depth_tex, min(full + ivec2(1, 1), push.size.xy - 1), 0).r;
                float raw = ((at.x + at.y) & 1) == 0 ? max(max(a, b), max(c, d)) : min(min(a, b), min(c, d));
                float z = distance_of(raw);
                imageStore(result_depth, at, vec4(z));

                vec2 ndc = (vec2(full) + 1.0) / vec2(push.size.xy) * 2.0 - 1.0;
                vec3 ray = push.ahead.xyz + push.right.xyz * ndc.x - push.up.xyz * ndc.y;
                float stretch = length(ray);
                ray /= stretch;
                vec3 eye = push.eye.xyz;

                vec3 t0 = (box_min.xyz - eye) / ray, t1 = (box_min.xyz + box_size.xyz - eye) / ray;
                vec3 lo = min(t0, t1), hi = max(t0, t1);
                float t = max(max(lo.x, lo.y), max(lo.z, 0.0));
                float end = min(min(hi.x, hi.y), hi.z);
                if (raw > 0.0) end = min(end, z * stretch);

                float facing = dot(ray, to_sun.xyz);
                float direct = 0.62 * lobe(facing, 0.62) + 0.38 * lobe(facing, -0.2);
                float spread = 0.7 * lobe(facing, 0.3) + 0.3;

                // Each pixel of a 4x4 block starts elsewhere in its step; Denoise averages exactly one block.
                const int order[16] = int[](0, 8, 2, 10, 12, 4, 14, 6, 3, 11, 1, 9, 15, 7, 13, 5);
                float offset = (float(order[(at.x & 3) + (at.y & 3) * 4]) + 0.5) / 16.0;

                vec3 light = vec3(0.0);
                float through = 1.0;
                for (int i = 0; i < 80 && t < end; i++) {
                    float dt = 20.0 + t * 0.1;
                    vec3 p = eye + ray * (t + min(dt, end - t) * offset);
                    vec4 v = textureLod(volume, (p - box_min.xyz) / box_size.xyz, 0.0);
                    // No longer strides through empty space: rays that reach a cloud out of step with their neighbours
                    // cannot be averaged by Denoise, and its edges crawl as the camera moves.
                    if (v.r < 0.004) { t += dt; continue; }
                    dt = min(dt, end - t);

                    // The clouds' shape must not depend on the distance, or they change while one flies at them. Only
                    // detail that averages to nothing may fade in.
                    float near = 1.0 - smoothstep(100.0, 900.0, t);
                    float bite = 1.0 - textureLod(detail, p / 430.0, log2(dt * 0.12)).r;
                    if (near > 0.0)
                        bite += 0.35 * near * (textureLod(detail, p.zxy / 97.0, 4.0).r - textureLod(detail, p.zxy / 97.0, log2(dt * 0.12)).r);
                    bite *= 0.6;
                    float dens = clamp((v.r - bite * (1.0 - v.r * 0.55)) / (1.0 - bite * 0.7), 0.0, 1.0);
                    if (dens > 0.0) {
                        float sunlit = v.g * v.g;
                        float shade = to_sun.w > 0.0 ? rock_shadow(p) : 1.0;
                        // Light that bounced on its way in reaches deeper and forgets its direction.
                        vec3 lit = sun.rgb * (sunlit * shade * direct + 0.45 * v.g * mix(0.3, 1.0, shade) * spread)
                            + sky.rgb * v.b;
                        vec3 tint = mix(cool.rgb, warm.rgb, v.a);
                        float keep = exp(-dens * box_min.w * dt);
                        light += through * (1.0 - keep) * tint * lit;
                        through *= keep;
                        if (through < 0.012) { through = 0.0; break; }
                    }
                    t += dt;
                }
                imageStore(result, at, vec4(light, through));
            }
            """;

    public const string Denoise =
        "#version 450\n"
        + """
            layout(local_size_x = 8, local_size_y = 8) in;
            layout(set = 0, binding = 0) uniform sampler2D source;
            layout(set = 0, binding = 1) uniform sampler2D depth_half;
            layout(rgba16f, set = 0, binding = 2) uniform restrict writeonly image2D result;
            void main() {
                ivec2 at = ivec2(gl_GlobalInvocationID.xy), size = imageSize(result);
                if (any(greaterThanEqual(at, size))) return;
                float z = texelFetch(depth_half, at, 0).r;
                vec4 sum = vec4(0.0);
                float total = 0.0;
                for (int y = -2; y <= 1; y++) for (int x = -2; x <= 1; x++) {
                    ivec2 q = clamp(at + ivec2(x, y), ivec2(0), size - 1);
                    float w = 1.0 / (0.02 + abs(texelFetch(depth_half, q, 0).r - z) / z);
                    sum += texelFetch(source, q, 0) * w;
                    total += w;
                }
                imageStore(result, at, sum / total);
            }
            """;

    public const string CompositeVertex =
        "#version 450\n"
        + """
            void main() { gl_Position = vec4(vec2(gl_VertexIndex & 1, gl_VertexIndex >> 1) * 4.0 - 1.0, 0.0, 1.0); }
            """;

    // The dust over one pixel of the full picture, which becomes picture * a + rgb.
    private const string Upsample =
        FullDepth
        + View
        + """

            layout(set = 0, binding = 0) uniform sampler2D dust;
            layout(set = 0, binding = 1) uniform sampler2D depth_half;
            layout(set = 0, binding = 2) uniform DEPTH_TEXTURE depth_tex;
            vec4 dust_over(ivec2 at) {
                float z = distance_of(texelFetch(depth_tex, at, 0).r);
                vec2 h = (vec2(at) + 0.5) * 0.5 - 0.5;
                ivec2 base = ivec2(floor(h));
                vec2 f = h - vec2(base);
                vec4 sum = vec4(0.0);
                float total = 0.0;
                for (int i = 0; i < 4; i++) {
                    ivec2 o = ivec2(i & 1, i >> 1);
                    ivec2 q = clamp(base + o, ivec2(0), push.size.zw - 1);
                    vec2 w2 = mix(1.0 - f, f, vec2(o));
                    float w = (w2.x * w2.y + 0.001) / (0.01 + abs(texelFetch(depth_half, q, 0).r - z) / z);
                    sum += texelFetch(dust, q, 0) * w;
                    total += w;
                }
                return sum / total;
            }

            """;

    public const string Composite =
        Upsample
        + """
            layout(location = 0) out vec4 result;
            void main() { result = dust_over(ivec2(gl_FragCoord.xy)); }
            """;

    // Godot copies the picture for hint_screen_texture before any dust is drawn.
    public const string CoverCopy =
        Upsample
        + """
            layout(local_size_x = 8, local_size_y = 8) in;
            layout(rgba16f, set = 0, binding = 3) uniform restrict image2D picture;
            void main() {
                ivec2 at = ivec2(gl_GlobalInvocationID.xy);
                if (any(greaterThanEqual(at, push.size.xy))) return;
                vec4 under = imageLoad(picture, at), over = dust_over(at);
                imageStore(picture, at, vec4(under.rgb * over.a + over.rgb, under.a));
            }
            """;

    // For Godot's own shaders: how much of the light from infinitely far along "dir", or from a point, reaches
    // "from". Meant for vertex(), a few samples per frame. Feed it with DustVolumes.Sector.FeedTo.
    // March wears the clouds thinner with its fine detail; dust_left does the same with the detail's average.
    public const string Extinction = """
        uniform sampler3D dust_volume : filter_linear, repeat_disable;
        uniform vec3 dust_min;
        uniform vec3 dust_size = vec3(1.0);
        uniform float dust_extinction = 0.0;
        float dust_left(float density) {
        	const float bite = 0.6 * (1.0 - 0.601);
        	return clamp((density - bite * (1.0 - density * 0.55)) / (1.0 - bite * 0.7), 0.0, 1.0);
        }
        float through_dust_within(vec3 from, vec3 dir, float reach, int steps) {
        	if (dust_extinction <= 0.0) return 1.0;
        	vec3 t0 = (dust_min - from) / dir, t1 = (dust_min + dust_size - from) / dir;
        	vec3 lo = min(t0, t1), hi = max(t0, t1);
        	float start = max(max(lo.x, lo.y), max(lo.z, 0.0)), end = min(min(min(hi.x, hi.y), hi.z), reach);
        	if (end <= start) return 1.0;
        	float sum = 0.0;
        	for (int i = 0; i < steps; i++)
        		sum += dust_left(textureLod(dust_volume, (from + dir * mix(start, end, (float(i) + 0.5) / float(steps)) - dust_min) / dust_size, 0.0).r);
        	return exp(-sum / float(steps) * (end - start) * dust_extinction);
        }
        float through_dust(vec3 from, vec3 dir) { return through_dust_within(from, dir, 1e6, 40); }
        float through_dust_to(vec3 from, vec3 to) {
        	float reach = max(distance(from, to), 0.001);
        	return through_dust_within(from, (to - from) / reach, reach, 16);
        }
        """;
}
