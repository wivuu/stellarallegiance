// Shader sources for the procedural sector sky (Starscape + NebulaBaker). The gas is marched ONCE per
// sector by the compute shader into a cubemap; the sky shader reads that cubemap every frame and draws
// the stars. Both share one integer-hash noise, because integer maths is exact on every GPU: a float
// hash gives a different sky on different graphics cards.
public static class NebulaShaders
{
    internal const string Noise = """
        // Integer-hash gradient noise. Integer maths is exact, so every GPU gets the same lattice.

        uvec3 pcg3d(uvec3 v) {
        	v = v * 1664525u + 1013904223u;
        	v.x += v.y * v.z; v.y += v.z * v.x; v.z += v.x * v.y;
        	v ^= v >> 16u;
        	v.x += v.y * v.z; v.y += v.z * v.x; v.z += v.x * v.y;
        	return v;
        }
        vec3 hash01(ivec3 i) { return vec3(pcg3d(uvec3(i + seed3)) >> 8u) / 16777216.0; }

        float g(ivec3 i, vec3 f, ivec3 o) { return dot(hash01(i + o) * 2.0 - 1.0, f - vec3(o)); }
        // about -0.7 .. 0.7
        float gnoise(vec3 p) {
        	vec3 fl = floor(p); ivec3 i = ivec3(fl); vec3 f = p - fl;
        	vec3 u = f * f * f * (f * (f * 6.0 - 15.0) + 10.0);
        	return mix(mix(mix(g(i, f, ivec3(0,0,0)), g(i, f, ivec3(1,0,0)), u.x),
        				   mix(g(i, f, ivec3(0,1,0)), g(i, f, ivec3(1,1,0)), u.x), u.y),
        			   mix(mix(g(i, f, ivec3(0,0,1)), g(i, f, ivec3(1,0,1)), u.x),
        				   mix(g(i, f, ivec3(0,1,1)), g(i, f, ivec3(1,1,1)), u.x), u.y), u.z);
        }
        const mat3 ROT = mat3(vec3(0.00, 0.80, 0.60), vec3(-0.80, 0.36, -0.48), vec3(-0.60, -0.48, 0.64));
        float fbm(vec3 p, int oct) {
        	float v = 0.0, a = 1.0;
        	for (int i = 0; i < oct; i++) { v += a * gnoise(p); p = ROT * p * 2.03 + 17.3; a *= 0.55; }
        	return v;
        }
        // sharp crests, about 0 .. 1
        float ridged(vec3 p, int oct) {
        	float v = 0.0, a = 0.5, w = 1.0;
        	for (int i = 0; i < oct; i++) {
        		float n = 1.0 - min(abs(gnoise(p)) * 2.4, 1.0); n *= n;
        		v += a * n * w; w = clamp(n * 1.6, 0.0, 1.0);
        		p = ROT * p * 2.07 + 9.1; a *= 0.55;
        	}
        	return v;
        }
        vec3 warp3(vec3 p, int oct) { return vec3(fbm(p, oct), fbm(p + 31.7, oct), fbm(p - 57.1, oct)); }
        """;

    // One dispatch covers 32 x 32 texels of one face. rgb = gas light, a = how much starlight gets through.
    public const string Bake =
        """
            #version 450
            layout(local_size_x = 8, local_size_y = 8, local_size_z = 1) in;
            layout(set = 0, binding = 0, std140) uniform Params {
            	ivec4 seed_look;    // xyz noise seed, w NebulaStyle
            	vec4 col_a;         // linear
            	vec4 col_b;
            	vec4 complex[3];    // cloud centres (camera at the origin), w radius
            	vec4 star[6];       // xyz position, w power
            	vec4 star_mix[6];   // x: 0 = colour A, 1 = colour B
            	vec4 band;          // normal of the band the dust follows
            	vec4 grain;         // direction the fine striations follow
            	ivec4 counts;       // x stars
            };
            layout(set = 0, binding = 1, rgba16f) uniform restrict writeonly image2D face_image;
            layout(push_constant, std430) uniform Tile { ivec4 tile; }; // xy texel offset, z face, w face size
            #define seed3 (seed_look.xyz)
            #define star_n (counts.x)

            """
        + Noise
        + """

            vec3 face_dir(vec2 uv, int face) {
            	vec2 q = uv * 2.0 - 1.0;
            	if (face == 0) return normalize(vec3(1.0, -q.y, -q.x));
            	if (face == 1) return normalize(vec3(-1.0, -q.y, q.x));
            	if (face == 2) return normalize(vec3(q.x, 1.0, q.y));
            	if (face == 3) return normalize(vec3(q.x, -1.0, -q.y));
            	if (face == 4) return normalize(vec3(q.x, -q.y, 1.0));
            	return normalize(vec3(-q.x, -q.y, -1.0));
            }

            // distance to the nearest cloud centre in units of its radius; clouds are flattened along band.xyz
            float envelope(vec3 p) {
            	float e = 9.0;
            	for (int i = 0; i < 3; i++) {
            		vec3 v = p - complex[i].xyz;
            		v += band.xyz * dot(v, band.xyz) * 0.9;
            		e = min(e, length(v) / complex[i].w);
            	}
            	return e;
            }
            // keep the core below the brightness that ships, bolts and markers need
            vec3 knee(vec3 c, float top) { float m = max(c.r, max(c.g, c.b)); return c / (1.0 + m / top); }
            vec3 soften(vec3 c, float k) { return mix(c, vec3(dot(c, vec3(0.30, 0.45, 0.25))), k); }

            // ---- 1: emission. Thick cloud with cavities blown out by the stars inside it
            float dens_emission(vec3 p, int oct) {
            	float e = envelope(p);
            	if (e > 2.3) return 0.0;
            	vec3 w = warp3(p * 1.7, 3);
            	vec3 q = p + 0.24 * w;
            	e = envelope(p + 0.30 * w);
            	float n = fbm(q * 3.4, oct);
            	float r = ridged(q * 2.5 + 5.0, max(oct - 1, 2));
            	float cav = 0.0;
            	for (int i = 0; i < star_n; i++) {
            		float d = length(p + 0.10 * w - star[i].xyz) / (0.20 * sqrt(star[i].w));
            		cav = max(cav, 1.0 - smoothstep(0.35, 1.25, d + 0.7 * n));
            	}
            	if (oct > 5) n += 0.55 * (ridged(q * 11.0 - 7.0, 5) - 0.42) + 0.16 * fbm(q * 34.0, 3);
            	// log-normal: a thin veil everywhere, a few very dense knots, nothing in between looks flat
            	float body = 0.95 - e + 1.25 * n + 1.0 * (r - 0.42);
            	float d = exp(clamp(body, -2.0, 0.75) * 5.2 - 2.1);
            	// open towards the viewer: we look into the lit bowl, past a few dark lanes left in front
            	float front = smoothstep(-0.02, 0.22, dot(star[0].xyz - p, normalize(complex[0].xyz)));
            	d *= mix(1.0, 0.07 + 2.4 * smoothstep(0.60, 0.80, r + 0.35 * n), front);
            	return max(d - 0.004, 0.0) * (1.0 - 0.96 * cav) * smoothstep(2.3, 1.2, e);
            }
            vec4 march_emission(vec3 dir, float jit) {
            	vec3 L = vec3(0.0); vec3 T = vec3(1.0);
            	const int N = 112; float t0 = 0.35, t1 = 1.85, dt = (t1 - t0) / float(N);
            	for (int k = 0; k < N; k++) {
            		vec3 p = dir * (t0 + (float(k) + jit) * dt);
            		float rho = dens_emission(p, 8);
            		if (rho < 0.002) continue;
            		vec3 j = vec3(0.0);
            		for (int i = 0; i < star_n; i++) {
            			vec3 d = star[i].xyz - p; float r2 = dot(d, d);
            			float tau = 0.0;
            			for (int m = 0; m < 5; m++) tau += min(dens_emission(p + d * (float(m) + 0.5) / 5.0 * 0.9, 4), 1.5);
            			tau *= sqrt(r2) / 5.0 * 5.0;
            			float flux = star[i].w * exp(-tau) * 0.03 / (r2 + 0.012);
            			// ionised gas: colour follows how hard it is lit, not a separate noise
            			float ion = smoothstep(0.10, 1.1, flux);
            			vec3 c = soften(mix(col_a.rgb, col_b.rgb, ion), 0.22 + 0.30 * ion);
            			j += c * flux * min(rho, 0.75);
            		}
            		// starlight scattered off the cold cloud, so silhouettes keep a little form
            		j += soften(col_a.rgb, 0.3) * 0.010 * min(rho, 1.0);
            		L += T * j * dt * 210.0;
            		T *= exp(-vec3(0.72, 1.0, 1.35) * min(rho, 3.0) * 9.0 * dt);
            		if (T.r < 0.004) break; // nothing behind this shows
            	}
            	return vec4(knee(L * 1.15, 4.6), T.g);
            }

            // ---- 2: reflection. A thin combed sheet of dust that only shines close to a star
            float dens_reflect(vec3 p, int oct) {
            	float e = envelope(p);
            	if (e > 2.4) return 0.0;
            	vec3 w = warp3(p * 1.5, 3);
            	vec3 q = p + 0.20 * w;
            	float n = fbm(q * 2.6, min(oct, 6));
            	// squash the noise along the grain so it draws out into parallel strands
            	vec3 s = q - grain.xyz * dot(q, grain.xyz) * 0.88;
            	float a = ridged(s * 6.0, oct);
            	float b = ridged(s * 15.0 + 40.0, max(oct - 2, 2));
            	vec3 c = normalize(complex[0].xyz);
            	float sheet = (dot(p - complex[0].xyz, c) + 0.30 * w.x + 0.10 * n) / 0.11;
            	float body = smoothstep(2.1, 0.3, e + 1.1 * n) * (0.10 + exp(-sheet * sheet));
            	return body * (0.02 + 1.9 * a * a * a + 1.9 * a * b * b + 0.30 * max(n, 0.0));
            }
            vec4 march_reflect(vec3 dir, float jit) {
            	vec3 L = vec3(0.0); vec3 T = vec3(1.0);
            	const int N = 96; float t0 = 0.4, t1 = 1.8, dt = (t1 - t0) / float(N);
            	for (int k = 0; k < N; k++) {
            		vec3 p = dir * (t0 + (float(k) + jit) * dt);
            		float rho = dens_reflect(p, 7);
            		if (rho < 0.002) continue;
            		vec3 j = vec3(0.0);
            		for (int i = 0; i < star_n; i++) {
            			vec3 d = star[i].xyz - p; float r2 = dot(d, d);
            			float tau = (dens_reflect(p + d * 0.3, 3) + dens_reflect(p + d * 0.7, 3)) * sqrt(r2) * 2.0;
            			float mu = dot(normalize(-d), -dir);
            			float phase = 0.45 + 0.55 * pow(0.5 + 0.5 * mu, 3.0);
            			vec3 c = soften(mix(col_a.rgb, col_b.rgb, star_mix[i].x), 0.20 + 0.35 * smoothstep(0.05, 0.0, r2));
            			j += c * star[i].w * phase * exp(-tau * vec3(0.8, 1.0, 1.3)) * 0.016 / (r2 + 0.010);
            		}
            		L += T * j * rho * dt * 230.0;
            		T *= exp(-vec3(0.72, 1.0, 1.35) * rho * 7.0 * dt);
            		if (T.r < 0.004) break; // nothing behind this shows
            	}
            	return vec4(knee(L * 1.35, 3.4), T.g);
            }

            // ---- 3: dark cloud. Far starlight, and cold dust in front of it
            float dens_dark(vec3 p, int oct) {
            	vec3 w = warp3(p * 1.6, 4);
            	vec3 q = p + 0.26 * w;
            	float n = fbm(q * 2.3, oct);
            	vec3 s = q - grain.xyz * dot(q, grain.xyz) * 0.45;
            	float r = ridged(s * 2.4 - 3.0, oct);
            	if (oct > 5) n += 0.34 * (ridged(q * 9.0 + 3.0, 5) - 0.42);
            	float b = dot(normalize(p + 0.2 * w), band.xyz);
            	float body = 0.62 * exp(-b * b * 9.0) + 0.85 * n + 1.25 * (r - 0.45) - 0.42;
            	return exp(clamp(body, -2.0, 0.8) * 5.5 - 1.2);
            }
            vec4 march_dark(vec3 dir, float jit) {
            	float b = dot(dir, band.xyz) + 0.16 * fbm(dir * 1.6 + 4.0, 4);
            	float glow = exp(-b * b * 14.0) * (0.8 + 0.9 * fbm(dir * 4.0, 7)) + 0.22 * exp(-b * b * 2.5);
            	glow = max(glow, 0.0);
            	vec3 back = soften(mix(col_a.rgb, col_b.rgb, clamp(0.5 + 1.3 * fbm(dir * 1.3 - 8.0, 3), 0.0, 1.0)), 0.38) * glow * 3.8;
            	vec3 L = vec3(0.0); vec3 T = vec3(1.0);
            	const int N = 56; float dt = 0.6 / float(N);
            	for (int k = 0; k < N; k++) {
            		vec3 p = dir * (0.7 + (float(k) + jit) * dt);
            		float rho = dens_dark(p, 8);
            		// starlight from outside only soaks into the skin of the cloud
            		vec3 c = soften(mix(col_a.rgb, col_b.rgb, clamp(0.5 + 1.4 * gnoise(p * 2.0), 0.0, 1.0)), 0.2);
            		L += T * c * rho * exp(-rho * 2.2) * (0.12 + glow) * dt * 22.0;
            		T *= exp(-vec3(0.70, 1.0, 1.45) * min(rho, 4.0) * 5.0 * dt);
            	}
            	return vec4(L + back * T, T.g);
            }

            void main() {
            	ivec2 px = tile.xy + ivec2(gl_GlobalInvocationID.xy);
            	vec3 dir = face_dir((vec2(px) + 0.5) / float(tile.w), tile.z);
            	float jit = 0.25 + 0.5 * hash01(ivec3(px, tile.z * 7 + 991)).x;
            	vec4 o;
            	if (seed_look.w == 0) o = march_emission(dir, jit);
            	else if (seed_look.w == 1) o = march_reflect(dir, jit);
            	else o = march_dark(dir, jit);
            	imageStore(face_image, px, o);
            }
            """;

    private const string Star = """

        vec3 star_layer(vec3 dir, float scale, float density, int salt, float steep, float px) {
        	vec3 p = dir * scale; vec3 fl = floor(p);
        	vec3 h = hash01(ivec3(fl) + salt), k = hash01(ivec3(fl) + salt + 5000);
        	if (k.x > density) return vec3(0.0);
        	float r = max(0.05, 1.15 * px * scale);
        	float d = length(p - fl - 0.5 - (h - 0.5) * (1.0 - 2.0 * min(r, 0.45)));
        	float mag = pow(k.y, steep);   // many faint, few bright
        	float x = max(1.0 - d / r, 0.0);
        	vec3 tint = mix(vec3(1.0, 0.72, 0.48), vec3(0.68, 0.82, 1.0), smoothstep(0.1, 0.75, k.z));
        	float spread = min(0.0009 / px, 1.0); // a star held up to pixel size on a small screen gets dimmer, not heavier
        	return tint * x * x * (3.0 - 2.0 * x) * mag * spread;
        }
        """;

    // Per frame: one or two cubemap reads, three star lookups (five for the dark cloud), a few hero stars, and
    // where a planet stands one read of its picture.
    public const string Sky =
        """
            shader_type sky;
            uniform ivec3 seed3 = ivec3(1, 2, 3);
            uniform samplerCube gas_low : filter_linear, repeat_disable, hint_default_black;
            uniform samplerCube gas_full : filter_linear, repeat_disable, hint_default_black;
            uniform float gas_fade = 0.0;      // 0 = no gas yet, stars only
            uniform float full_mix = 0.0;      // 0 = low-resolution gas, 1 = full resolution
            uniform float nebula_intensity = 0.08;
            uniform float star_gain = 1.0;
            uniform float faint_stars = 0.0;   // extra faint field, for the dark cloud
            uniform vec3 band_n = vec3(0.0, 1.0, 0.0);
            uniform vec4 hero[6];              // stars that light the gas: xyz direction, w power
            uniform vec3 hero_col[6];
            uniform int hero_n = 0;
            // Direction TO the sun and the colour of the haze it leaves in what hulls reflect.
            uniform vec3 sun_dir = vec3(0.0, 0.0, 1.0);
            uniform vec3 sun_glow_color : source_color = vec3(0.5, 0.4, 0.28);
            global uniform float sun_dazzle;   // SunGlare: how far the sun in view has closed the exposure
            const float PLANET_LIGHT = 0.32;   // keeps a sunlit planet below hulls, markers and HUD text

            """
        + PlanetShaders.SkyUniforms
        + Noise
        + Star
        + PlanetShaders.SkyFunctions
        + """

            void sky() {
            	vec3 dir = normalize(EYEDIR);
            	if (AT_HALF_RES_PASS) {
            		// Rings around the viewer are soft, and the dearest thing in the sky: a quarter of the pixels will do.
            		vec4 haze = rings_around(ring_planet, dir, sun_dir) * planet_fade;
            		COLOR = haze.rgb;
            		ALPHA = haze.a;
            	} else {
            		float px = max(length(dFdy(dir)), 0.0002); // radians per pixel, keeps stars at least a pixel wide
            		vec4 gas = vec4(0.0, 0.0, 0.0, 1.0);
            		if (gas_fade > 0.0)
            			gas = mix(gas, mix(textureLod(gas_low, dir, 0.0), textureLod(gas_full, dir, 0.0), full_mix), gas_fade);
            		vec3 color = vec3(0.0004, 0.0004, 0.0009);
            		if (AT_CUBEMAP_PASS) {
            			// What ships and rocks reflect: no stars (they would only sparkle), and dimmer gas so a
            			// strong nebula does not tint every hull.
            			color += gas.rgb * nebula_intensity * 0.4;
            			color = with_planets(color, dir, sun_dir, PLANET_LIGHT * 0.4, HALF_RES_COLOR);
            			float facing = dot(dir, sun_dir);
            			color = mix(color, sun_glow_color * 0.12, pow(smoothstep(-0.15, 1.0, facing), 2.0));
            			color += sun_glow_color * pow(max(facing, 0.0), 14.0) * 0.1;
            		} else {
            			vec3 through = pow(vec3(clamp(gas.a, 0.0, 1.0)), vec3(0.72, 1.0, 1.4)); // dust reddens what it hides
            			vec3 st = star_layer(dir, 70.0, 0.05, 0, 5.0, px) * 3.0
            					+ star_layer(dir, 130.0, 0.09, 111, 5.0, px) * 0.8
            					+ star_layer(dir, 200.0, 0.14, 222, 4.0, px) * 0.30;
            			if (faint_stars > 0.0) {
            				float b = dot(dir, band_n);
            				float near = 0.25 + 0.75 * exp(-b * b * 7.0);
            				st += (star_layer(dir, 260.0, 0.55 * near, 333, 4.0, px) * 0.22
            					 + star_layer(dir, 300.0, 0.75 * near, 444, 3.0, px) * 0.10) * faint_stars;
            			}
            			color += gas.rgb * nebula_intensity + st * through * star_gain;
            			for (int i = 0; i < hero_n; i++) {
            				float a = acos(clamp(dot(dir, hero[i].xyz), -1.0, 1.0));
            				float r = 1.1 * px * (0.7 + 0.6 * hero[i].w);
            				color += hero_col[i] * star_gain * (5.0 * exp(-a * a / (r * r)) + 0.10 * hero[i].w / pow(1.0 + a * a / (r * r * 9.0), 1.5));
            			}
            			color *= beside_planets(dir, sun_dir);
            			color = with_planets(color, dir, sun_dir, PLANET_LIGHT, HALF_RES_COLOR);
            			// With the sun in view the exposure is set for the sun: the sky fades everywhere in the
            			// picture, and most of all close to it.
            			float close = smoothstep(0.55, 1.0, dot(dir, sun_dir));
            			color *= 1.0 - sun_dazzle * mix(0.72, 0.97, close);
            		}
            		COLOR = color;
            	}
            }
            """;

    // The same sky with rings around the viewer: a pass of their own at half the resolution, which costs time even when empty.
    public static readonly string SkyAmongRings = Sky.Replace(
        "shader_type sky;",
        "shader_type sky;\nrender_mode use_half_res_pass;"
    );

    // Behind the main menu (MenuSky): the same gas and stars on a flat screen, with two skies to fade between.
    public const string Menu =
        """
            shader_type canvas_item;
            render_mode unshaded;
            const ivec3 seed3 = ivec3(417, 90, 2216);
            uniform samplerCube low_a : filter_linear, repeat_disable, hint_default_black;
            uniform samplerCube full_a : filter_linear, repeat_disable, hint_default_black;
            uniform samplerCube low_b : filter_linear, repeat_disable, hint_default_black;
            uniform samplerCube full_b : filter_linear, repeat_disable, hint_default_black;
            uniform vec3 show_a = vec3(0.0);   // how much of it is there, how much of that is the sharp one, its strength
            uniform vec3 show_b = vec3(0.0);
            uniform mat3 turn = mat3(1.0);     // where the view looks among the stars
            uniform mat3 place_a = mat3(1.0);  // and from there into each sky, so that its cloud passes the screen
            uniform mat3 place_b = mat3(1.0);
            uniform vec2 half_view = vec2(1.36, 0.77); // tangents of half the view
            uniform float right = 1.0;         // the light left at the right edge

            """
        + Noise
        + Star
        + """

            vec4 gas(samplerCube low, samplerCube full, vec3 dir, vec3 show) {
            	vec4 c = mix(textureLod(low, dir, 0.0), textureLod(full, dir, 0.0), show.y);
            	return vec4(c.rgb * show.z * show.x, mix(1.0, clamp(c.a, 0.0, 1.0), show.x));
            }

            void fragment() {
            	vec2 at = (UV * 2.0 - 1.0) * half_view;
            	vec3 dir = turn * normalize(vec3(at.x, -at.y, -1.0));
            	vec4 a = gas(low_a, full_a, place_a * dir, show_a);
            	vec4 b = gas(low_b, full_b, place_b * dir, show_b);
            	float px = max(length(dFdy(dir)), 0.0002);
            	vec3 stars = star_layer(dir, 70.0, 0.05, 0, 5.0, px) * 3.0
            			+ star_layer(dir, 130.0, 0.09, 111, 5.0, px) * 0.8
            			+ star_layer(dir, 200.0, 0.14, 222, 4.0, px) * 0.30;
            	vec3 light = a.rgb + b.rgb;
            	// More contrast than in flight, where bloom and the tone curve give it: dark lanes stay dark.
            	light *= sqrt(dot(light, vec3(0.3, 0.6, 0.1)));
            	light += stars * a.a * b.a * 0.6;
            	// Darker where the text is thickest: at the left, and along the top and the bottom.
            	light *= mix(0.45, 1.0, smoothstep(0.05, 0.6, UV.x)) * mix(0.5, 1.0, smoothstep(0.0, 0.25, 0.5 - abs(UV.y - 0.5)));
            	light *= mix(right, 1.0, smoothstep(0.05, 0.6, 1.0 - UV.x));
            	light = pow(1.0 - exp(-light), vec3(1.0 / 2.2));
            	// Half a step of noise, or the soft edges of the gas would show as bands.
            	light += (hash01(ivec3(ivec2(FRAGCOORD.xy), 0)) - 0.5) / 255.0;
            	COLOR.rgb = COLOR.rgb + light * (1.0 - COLOR.rgb);
            }
            """;
}
