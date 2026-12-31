// Shader source for the planets in a sector's sky. PlanetBaker runs Bake ONCE per planet; the sky shader
// (NebulaShaders.Sky) then only lays the finished picture over the stars, and stirs its storms.
public static class PlanetShaders
{
    // One dispatch covers 64 x 64 texels. rgb = light, already multiplied by coverage; a = how much of the sky behind
    // it is hidden. The planet has radius 1 and the camera stands at the origin.
    public const string Bake =
        """
            #version 450
            layout(local_size_x = 8, local_size_y = 8, local_size_z = 1) in;
            layout(set = 0, binding = 0, std140) uniform Params {
            	ivec4 seed_type;    // xyz noise seed, w PlanetType
            	vec4 col_a;         // linear, w atmosphere 0..1
            	vec4 col_b;         // w: 1 = has rings, 2 = has rings that the sky shader draws
            	vec4 col_ring;      // w where they begin, in planet radii
            	vec4 right;         // the picture's axes; w half its width on the projection plane
            	vec4 up;            // w distance to the planet's middle
            	vec4 fwd;
            	vec4 pole;
            	vec4 sun;           // direction to it
            	vec4 sun_col;
            	vec4 storm[5];      // storms, cyclones or the great impact: direction from the planet's middle, w angular radius
            	ivec4 counts;       // x storms, y style
            	vec4 shade[3];      // moons and planets that may stand in the light: from the middle, w radius (0 = none)
            };
            layout(set = 0, binding = 1, rgba16f) uniform restrict writeonly image2D picture;
            layout(push_constant, std430) uniform Tile { ivec4 tile; }; // xy texel offset, z picture size
            #define seed3 (seed_type.xyz)
            #define air (col_a.w)

            """
        + NebulaShaders.Noise
        + """

            float sq(float v) { return v * v; }
            vec3 east, ahead; // with the pole, the planet's own axes
            vec3 to_own(vec3 v) { return vec3(dot(v, east), dot(v, pole.xyz), dot(v, ahead)); }

            """
        + RingDensity
        + """

            // Share of the sunlight that gets past the sector's other planets. The edge softens with the distance, because
            // the sun is a disc and not a point.
            float past_moons(vec3 p) {
            	float left = 1.0;
            	for (int i = 0; i < 3; i++) {
            		if (shade[i].w <= 0.0) continue;
            		vec3 to = shade[i].xyz - p;
            		float along = dot(to, sun.xyz);
            		if (along <= 0.0) continue;
            		float soft = max(0.03 * along, 0.004), aside = length(to - sun.xyz * along);
            		float most = min(sq(shade[i].w / soft), 1.0); // a small, far one hides only part of the sun
            		left *= 1.0 - most * smoothstep(shade[i].w + soft, abs(shade[i].w - soft), aside);
            	}
            	return left;
            }
            // Share of the sunlight that reaches a point (relative to the planet's middle) through the rings.
            float past_rings(vec3 p) {
            	if (col_b.w < 0.5) return 1.0;
            	float s = dot(sun.xyz, pole.xyz);
            	float t = -dot(p, pole.xyz) / (abs(s) < 1e-3 ? 1e-3 : s);
            	return t <= 0.0 ? 1.0 : 1.0 - 0.85 * ring_density(length(p + sun.xyz * t), col_ring.w, 0.0);
            }

            // One step upstream in a flow without sources, whose eddies are 1/f across. A few steps wind a pattern up into
            // curls, which no amount of added noise does.
            vec3 stir(vec3 q, float f, float amount) {
            	vec3 a = normalize(cross(q, abs(q.y) < 0.9 ? vec3(0.0, 1.0, 0.0) : vec3(1.0, 0.0, 0.0))), b = cross(q, a);
            	vec3 p = q * f + 5.3;
            	float h = gnoise(p), da = gnoise(p + a * 0.05) - h, db = gnoise(p + b * 0.05) - h;
            	return normalize(q + (a * db - b * da) * (amount / (0.05 * f)));
            }
            // Where q lies seen from a storm: x along the bands, y across them, in storm radii.
            vec2 from_storm(vec3 q, vec4 s, float stretch, out vec3 at, out vec3 e, out vec3 n) {
            	at = to_own(s.xyz);
            	e = normalize(cross(vec3(0.0, 1.0, 0.0), at)); n = cross(at, e);
            	return dot(q, at) < 0.2 ? vec2(1e3) : vec2(dot(q, e) / stretch, dot(q, n)) / s.w;
            }

            // ---- gas giant
            float belts(float l) { return 1.5 * gnoise(vec3(0.5, l * 4.6, 7.3)) + 0.8 * gnoise(vec3(3.5, l * 12.0, 1.7)); }
            vec3 gas_giant(vec3 q) {
            	bool stormy = counts.y == 1;
            	float eye = 0.0, collar = 0.0, spiral = 0.0, wake = 0.0;
            	bool big = false;
            	for (int i = 0; i < counts.x; i++) {
            		vec3 at, e, n;
            		vec2 v = from_storm(q, storm[i], 1.75, at, e, n);
            		float rho = length(v);
            		// the water behind a great storm is rough
            		if (i == 0 && stormy) wake = smoothstep(0.9, 2.0, v.x) * smoothstep(11.0, 3.0, v.x) * smoothstep(1.5, 0.5, abs(v.y));
            		if (rho > 6.0) continue;
            		float edge = rho * (1.0 + 0.07 * gnoise(q * 1.3 / storm[i].w));
            		float inside = 1.0 - smoothstep(0.82, 1.0, edge);
            		if (inside > eye) {
            			float turn = 9.0 * pow(1.0 - min(rho, 1.0), 0.7) * sign(at.y);
            			vec2 w = mat2(cos(turn), sin(turn), -sin(turn), cos(turn)) * v;
            			spiral = fbm(vec3(w * vec2(1.3, 4.2), float(i) * 7.0 + 2.5), 6);
            			eye = inside; big = i == 0 && stormy;
            		}
            		collar = max(collar, exp(-sq((edge - 1.12) / 0.13)) * (i == 0 ? 0.6 : 0.35));
            		// the bands part around it, as water does around a stone
            		float part = rho > 1.0 ? 1.0 / (rho * rho) * smoothstep(6.0, 2.5, rho) : 1.0;
            		q = normalize(q - n * (v.y * storm[i].w * part * 0.92));
            	}
            	// Curls grow where two bands rub against each other; inside a band the air runs straight.
            	float rub = smoothstep(0.10, 0.55, abs(belts(q.y + 0.018) - belts(q.y - 0.018)));
            	float rough = stormy ? 0.10 + 0.75 * rub + 0.6 * wake : 0.05 + 0.12 * rub;
            	rough = max(rough, (stormy ? 0.8 : 0.2) * smoothstep(0.74, 0.92, abs(q.y)));
            	for (int i = 0; i < 3; i++) q = stir(q, 8.0, 0.12 * rough);
            	for (int i = 0; i < 6; i++) q = stir(q, 21.0, 0.24 * rough);
            	for (int i = 0; i < 5; i++) q = stir(q, 52.0, 0.24 * rough);
            	float l = q.y + 0.010 * fbm(q * vec3(3.0, 9.0, 3.0), 4);
            	float streak = fbm(vec3(q.x * 2.0, l * 38.0, q.z * 2.0), 6);
            	float thread = fbm(vec3(q.x * 6.0, l * 130.0, q.z * 6.0) + 9.0, 4);
            	float t = clamp(0.5 + belts(l) + 0.32 * gnoise(vec3(9.1, l * 31.0, 4.4)) + 0.20 * streak + 0.10 * thread, 0.0, 1.0);
            	t = smoothstep(0.05, 0.95, t);
            	if (!stormy) t = 0.5 + (t - 0.5) * 0.7;
            	vec3 c = mix(col_b.rgb, col_a.rgb, t);
            	c *= 1.0 + (stormy ? 0.26 : 0.09) * streak + (stormy ? 0.16 : 0.05) * thread + 0.16 * gnoise(vec3(6.0, l * 7.0, 2.0));
            	vec3 grey = vec3(dot(col_a.rgb, vec3(0.33)));
            	c = mix(c, mix(c, grey * 0.8, 0.6), smoothstep(0.62, 0.95, abs(q.y))); // the poles are greyer
            	c = mix(c, mix(col_a.rgb, vec3(0.9), 0.25), 0.55 * collar * (1.0 - eye) * (0.8 + streak));
            	vec3 heart = big ? mix(col_b.rgb, vec3(0.36, 0.16, 0.09), 0.40) * mix(0.8, 1.35, smoothstep(0.2, 1.0, 1.0 - eye) + 0.35) : mix(col_a.rgb, vec3(0.88), 0.45);
            	return max(mix(c, heart * (1.0 + (big ? 0.9 : 0.35) * spiral), eye * (big ? 0.85 : 0.65)), vec3(0.0));
            }
            // ---- solid ground
            float craters(vec3 q, float scale, float share, int salt) {
            	vec3 p = q * scale; ivec3 cell = ivec3(floor(p));
            	float h = 0.0;
            	for (int x = -1; x <= 1; x++) for (int y = -1; y <= 1; y++) for (int z = -1; z <= 1; z++) {
            		ivec3 c = cell + ivec3(x, y, z);
            		vec3 middle = vec3(c) + hash01(c + salt);
            		float r0 = length(middle);
            		if (abs(r0 - scale) > 0.5) continue;      // each crater belongs to one cell near the surface
            		vec3 k = hash01(c + salt + 7001);
            		if (k.x > share) continue;
            		float r = mix(0.14, 0.46, k.y * k.y);
            		float d = length(p - middle / r0 * scale) / r;
            		if (d > 1.9) continue;
            		d *= 1.0 + 0.13 * gnoise(p / r + 3.0);    // no rim is a perfect circle
            		float bowl = min(d * d, 1.0) - 1.0;
            		float rim = exp(-sq((d - 1.0) / 0.17)) * 0.30 + 0.14 * exp(-max(d - 1.0, 0.0) * 4.0) * step(1.0, d);
            		float old = 0.10 + 0.90 * k.z * k.z * k.z; // most are worn nearly flat
            		h += (max(bowl, -0.62) + rim) * r * old * smoothstep(1.9, 1.4, d);
            	}
            	return h / scale;
            }
            // Bright dust thrown out by the few young craters.
            float rays(vec3 q, float scale, int salt) {
            	vec3 p = q * scale; ivec3 cell = ivec3(floor(p));
            	float v = 0.0;
            	for (int x = -1; x <= 1; x++) for (int y = -1; y <= 1; y++) for (int z = -1; z <= 1; z++) {
            		ivec3 c = cell + ivec3(x, y, z);
            		vec3 middle = vec3(c) + hash01(c + salt);
            		float r0 = length(middle);
            		vec3 k = hash01(c + salt + 7001);
            		if (abs(r0 - scale) > 0.5 || k.x > 0.22 || k.z < 0.72) continue;
            		vec3 away = p - middle / r0 * scale;
            		float far = length(away);
            		if (far > 0.98) continue;
            		float spoke = smoothstep(-0.05, 0.45, fbm(away / max(far, 1e-3) * 4.5 + vec3(c) * 3.1, 3));
            		v = max(v, smoothstep(0.98, 0.1, far) * (0.25 + 0.75 * spoke) * k.z);
            	}
            	return v;
            }
            // Old lava plains: dark, smooth, and too young for many craters.
            float plains(vec3 q) { return smoothstep(0.02, 0.22, fbm(q * 1.25 + 0.35 * warp3(q * 1.7, 2) + 60.0, 6)); }
            // How far q is from the middle of the great impact, in its radii.
            float from_basin(vec3 q) {
            	return length(q - to_own(storm[0].xyz)) / storm[0].w * (1.0 + 0.17 * fbm(q * 4.5 + 8.0, 7));
            }
            // Relief is kept low everywhere: rough ground makes a planet look like a boulder.
            float ground_rocky(vec3 q, int oct) {
            	float flat_ = plains(q), h = 0.0;
            	if (counts.y == 1) {
            		float d = from_basin(q);
            		flat_ = max(flat_ * smoothstep(1.0, 1.6, d), smoothstep(1.0, 0.9, d));
            		h += -0.010 * smoothstep(1.0, 0.8, d) + 0.0065 * exp(-sq((d - 1.04) / 0.09)) + 0.0022 * exp(-sq((d - 1.45) / 0.12));
            	}
            	float rough = 1.0 - 0.85 * flat_;
            	h += 0.014 * rough * fbm(q * 3.1 + 0.3 * warp3(q * 1.6, 2), oct);
            	h += (craters(q, 3.0, 0.22, 100) * 0.20 + craters(q, 8.0, 0.35, 200) * 0.32) * (0.25 + 0.75 * rough);
            	h += (craters(q, 19.0, 0.5, 300) * 0.42 + craters(q, 45.0, 0.6, 400) * 0.45) * (0.20 + 0.80 * rough);
            	return h;
            }
            float ground_terran(vec3 q, int oct) {
            	return fbm(q * 1.45 + 0.24 * warp3(q * 1.7 + 3.0, 2) + 0.02 * warp3(q * 9.0, 3), oct) + 0.10 * (ridged(q * 4.5, max(oct - 3, 2)) - 0.4);
            }
            // Clouds follow the climate: a broken belt at the equator, clear skies over the deserts, long fronts further out,
            // and a few cyclones.
            float clouds(vec3 q, int oct) {
            	float more = 0.0;
            	for (int i = 0; i < counts.x; i++) {
            		vec3 at, e, n;
            		vec2 v = from_storm(q, storm[i], 1.0, at, e, n);
            		float rho = length(v);
            		if (rho > 3.0) continue;
            		float turn = 3.4 * exp(-rho * 1.1) * sign(at.y), fade = smoothstep(3.0, 1.2, rho);
            		vec2 w = mat2(cos(turn), sin(turn), -sin(turn), cos(turn)) * v;
            		q = normalize(q + (e * (w.x - v.x) + n * (w.y - v.y)) * storm[i].w * fade);
            		float arm = cos(2.0 * atan(v.y, v.x) + sign(at.y) * 4.2 * log(rho + 0.12) + 2.0 * gnoise(q * 5.0));
            		more += fade * (0.34 * exp(-rho * rho * 0.9) + 0.22 * arm * exp(-rho * 0.8)) - 0.7 * exp(-sq(rho / 0.07));
            	}
            	float y = abs(q.y);
            	float climate = 0.20 * exp(-sq(q.y / 0.10)) - 0.24 * exp(-sq((y - 0.36) / 0.15)) + 0.12 * exp(-sq((y - 0.74) / 0.16));
            	vec3 still = q;
            	for (int i = 0; i < 2; i++) q = stir(q, 3.4, 0.10);
            	for (int i = 0; i < 3; i++) q = stir(q, 11.0, 0.13);
            	float sheet = fbm(q * vec3(2.6, 4.2, 2.6) + 21.0, oct), grain = fbm(mix(still, q, 0.4) * vec3(17.0, 24.0, 17.0) + 4.0, max(oct - 2, 2));
            	float puffs = ridged(still * 34.0, 3) - 0.35;
            	return smoothstep(0.04, 0.78, sheet + 0.50 * grain + 0.16 * puffs + climate + more + 0.10);
            }
            // Long cracks that run around the whole globe and cross each other. x = how much of one is here, y = its pale spine.
            // They are stains: the ice stays level.
            vec2 lines(vec3 q, float eps) {
            	vec3 p = q + 0.10 * warp3(q * 1.7, 2) + 0.012 * warp3(q * 9.0, 3);
            	vec2 v = vec2(0.0);
            	for (int i = 0; i < 34; i++) {
            		vec3 k = hash01(ivec3(i, 77, 5)), j = hash01(ivec3(i, 78, 5));
            		float wide = mix(0.0016, 0.013, k.z * k.z * k.z * k.z);
            		vec3 axis = normalize(hash01(ivec3(i, 79, 5)) * 2.0 - 1.0);
            		float d = abs(dot(p, axis) - (k.x - 0.5) * 1.1);
            		float w = max(wide, eps * 0.9);
            		if (d > w * 2.0) continue;
            		float here = smoothstep(-0.16, 0.10, gnoise(q * 1.1 + float(i) * 7.7)) * min(1.0, 0.35 + wide / w);
            		float line = smoothstep(w * 1.6, w * 0.5, d) * here * (0.45 + 0.55 * j.x);
            		if (line > v.x) v = vec2(line, smoothstep(w * 0.35, 0.0, d) * smoothstep(1.5, 4.0, wide / eps));
            	}
            	return v;
            }
            // Distance to the nearest edge of a net of irregular cells.
            float net(vec3 p) {
            	ivec3 cell = ivec3(floor(p));
            	float a = 9.0, b = 9.0;
            	for (int x = -1; x <= 1; x++) for (int y = -1; y <= 1; y++) for (int z = -1; z <= 1; z++) {
            		ivec3 c = cell + ivec3(x, y, z);
            		float d = length(vec3(c) + hash01(c + 900) - p);
            		if (d < a) { b = a; a = d; } else b = min(b, d);
            	}
            	return b - a;
            }
            float ground_ice(vec3 q, int oct) {
            	return 0.0030 * fbm(q * 3.0, oct) + 0.0010 * ridged(q * 11.0, 5) + craters(q, 9.0, 0.06, 500) * 0.12;
            }
            float ground_lava(vec3 q, int oct) {
            	return 0.013 * fbm(q * 3.2, oct) + 0.005 * ridged(q * 5.0 + 0.3 * warp3(q * 2.0, 3), max(oct - 1, 2)) + craters(q, 8.0, 0.2, 600) * 0.25;
            }
            float ground(vec3 q) {
            	if (seed_type.w == 1) return ground_rocky(q, 9);
            	if (seed_type.w == 2) return max(ground_terran(q, 9), 0.02) * 0.012;
            	if (seed_type.w == 3) return ground_ice(q, 8);
            	return ground_lava(q, 9);
            }
            // The normal of the ground in the planet's own axes.
            vec3 slope(vec3 q, float eps, float steep) {
            	vec3 a = normalize(cross(q, abs(q.y) < 0.9 ? vec3(0.0, 1.0, 0.0) : vec3(1.0, 0.0, 0.0))), b = cross(q, a);
            	float h = ground(q);
            	float da = ground(normalize(q + a * eps)) - h, db = ground(normalize(q + b * eps)) - h;
            	return normalize(q - (a * da + b * db) * steep / eps);
            }

            // Colour of the air itself.
            vec3 air_colour() {
            	if (seed_type.w == 0) return mix(col_a.rgb, vec3(0.8, 0.85, 0.95), 0.35);
            	if (seed_type.w == 1) return mix(col_a.rgb, vec3(0.6), 0.4);
            	if (seed_type.w == 2) return vec3(0.22, 0.48, 1.0);
            	if (seed_type.w == 3) return vec3(0.45, 0.70, 0.95);
            	return mix(col_b.rgb, vec3(0.42, 0.36, 0.33), 0.85);
            }

            // Light leaving the surface toward the viewer. n: normal of the sphere, view: toward the viewer, eps: how far
            // apart two texels are on the ground.
            vec3 surface(vec3 n, vec3 view, float eps) {
            	vec3 q = to_own(n), s = to_own(sun.xyz);
            	int type = seed_type.w;
            	float day = dot(n, sun.xyz), mu = max(dot(n, view), 0.0);
            	vec3 albedo, glow = vec3(0.0), shine = vec3(0.0);
            	float lit;
            	if (type == 0) {
            		albedo = gas_giant(q);
            		lit = smoothstep(-0.10, 1.0, day) * (0.45 + 0.55 * pow(mu, 0.45)); // clouds: a soft evening, darker edges
            	} else if (type == 2) {
            		float h = ground_terran(q, 9);
            		float cold = smoothstep(0.70, 0.92, abs(q.y) + 0.22 * fbm(q * 4.0, 5));
            		float y = abs(q.y);
            		float dry = smoothstep(-0.20, 0.35, 0.8 * fbm(q * 2.3 + 11.0, 6) + 0.34 * exp(-sq((y - 0.38) / 0.15)) - 0.26 * exp(-sq(y / 0.17)) - 0.22 * smoothstep(0.55, 0.75, y) - 0.14 * float(counts.y));
            		vec3 land = mix(col_a.rgb, mix(col_a.rgb, vec3(0.40, 0.29, 0.17), 0.85), dry);
            		land *= 0.85 + 0.5 * fbm(q * 12.0, 5);
            		land = mix(land, vec3(0.24, 0.21, 0.19), 0.7 * smoothstep(0.28, 0.62, h));
            		vec3 sea = mix(col_b.rgb * 0.55, mix(col_b.rgb, vec3(0.07, 0.30, 0.32), 0.6), smoothstep(-0.055, 0.0, h));
            		float dryland = smoothstep(-0.004, 0.012, h);
            		albedo = mix(sea, land, dryland);
            		albedo = mix(albedo, vec3(0.82, 0.88, 0.94), cold);
            		vec3 m = mix(q, slope(q, eps, 1.3), dryland);
            		lit = max(dot(m, s), 0.0) * smoothstep(-0.05, 0.12, day);
            		vec3 half_way = normalize(sun.xyz + view);
            		shine = vec3(1.0, 0.92, 0.8) * (1.0 - dryland) * (1.0 - cold) * 0.55 * pow(max(dot(n, half_way), 0.0), 70.0);
            		// weather and its shadows
            		float cloud = clouds(q, 8), shade = clouds(normalize(q + s * 0.012), 6);
            		albedo *= 1.0 - 0.45 * shade;
            		shine *= 1.0 - cloud;
            		albedo = mix(albedo, vec3(0.92), cloud * 0.92);
            		lit = mix(lit, smoothstep(-0.05, 1.0, day), cloud * 0.8);
            	} else {
            		vec3 m = slope(q, eps, type == 1 ? 1.4 : 1.5);
            		lit = max(dot(m, s), 0.0) * smoothstep(-0.05, 0.12, day);
            		if (type == 1) {
            			float dark = plains(q);
            			if (counts.y == 1) {
            				float d = from_basin(q);
            				dark = max(dark * smoothstep(1.0, 1.7, d), smoothstep(1.02, 0.90, d) * (0.9 + 0.5 * fbm(q * 6.0, 4)));
            			}
            			albedo = mix(col_a.rgb, col_b.rgb, clamp(dark, 0.0, 1.0)) * (0.92 + 0.30 * fbm(q * 7.0, 7));
            			albedo = mix(albedo, col_a.rgb * 1.45, 0.55 * rays(q, 3.0, 100));
            		} else if (type == 3) {
            			vec2 line = lines(q, eps);
            			float stain = smoothstep(0.02, 0.55, fbm(q * 1.7 + 0.3 * warp3(q * 2.6, 2) + 30.0, 7));
            			albedo = mix(col_a.rgb, mix(col_a.rgb, col_b.rgb, counts.y == 1 ? 0.12 : 0.50), stain) * (0.95 + 0.22 * fbm(q * 7.0, 6));
            			if (counts.y == 1) // frost at the poles
            				albedo = mix(albedo, col_b.rgb * 0.9, 0.8 * smoothstep(0.80, 1.05, abs(q.y) + 0.30 * fbm(q * 5.0, 6)));
            			albedo = mix(albedo, col_b.rgb * 0.95, line.x * (counts.y == 1 ? 0.75 : 0.85) * (1.0 - (counts.y == 1 ? 0.0 : 0.55) * line.y));
            			shine = vec3(counts.y == 1 ? 0.10 : 0.06) * (1.0 - line.x) * (0.6 + stain) * pow(max(dot(m, to_own(normalize(sun.xyz + view))), 0.0), 40.0);
            		} else {
            			float hot = smoothstep(-0.10, 0.32, fbm(q * 1.4 + 70.0, 4)); // some regions are quiet
            			albedo = col_a.rgb * (0.85 + 0.55 * fbm(q * 8.0, 6));
            			float heat;
            			if (counts.y == 1) {
            				// a net of thin cracks; far away they are drawn wider so the glow survives
            				vec3 lq = q + 0.05 * warp3(q * 5.0, 4) + 0.012 * warp3(q * 28.0, 3);
            				float w = max(0.022, eps * 7.0), w2 = max(0.030, eps * 16.0);
            				float seam = max(smoothstep(w * 1.6, 0.0, net(lq * 7.0)) * smoothstep(-0.25, 0.25, gnoise(q * 9.0)), 0.75 * smoothstep(w2 * 1.6, 0.0, net(lq * 16.0)) * smoothstep(0.25, 0.8, hot) * smoothstep(-0.2, 0.3, gnoise(q * 14.0 + 3.0)));
            				float strength = min(1.0, 0.35 + 0.018 / w);
            				heat = seam * smoothstep(0.0, 0.55, hot + 0.12) * (0.72 + 1.1 * fbm(q * 26.0, 4)) * strength;
            				albedo *= 1.0 - 0.45 * seam * hot;
            			} else {
            				vec3 lq = q * 2.7 + 0.42 * warp3(q * 2.2, 4);
            				float seam = smoothstep(0.045, 0.0, abs(gnoise(lq))) + 0.6 * smoothstep(0.045, 0.0, abs(gnoise(lq * 2.6 + 9.0))) + 0.35 * smoothstep(0.05, 0.0, abs(gnoise(lq * 6.0 - 4.0)));
            				float pool = 0.8 * smoothstep(0.62, 0.80, fbm(q * 4.6 + 15.0, 6) + 0.3 * hot);
            				heat = (seam * (0.08 + hot) + pool) * (0.75 + 0.8 * fbm(q * 22.0, 4));
            			}
            			heat = clamp(heat, 0.0, 1.3);
            			// sunlight drowns the glow, as it would for an eye or a camera
            			glow = mix(col_b.rgb * vec3(0.85, 0.7, 0.6), vec3(1.0, 0.66, 0.28), smoothstep(0.7, 1.3, heat)) * heat * heat * 0.8;
            			glow *= mix(1.0, counts.y == 1 ? 0.12 : 0.35, smoothstep(0.0, 0.55, day));
            		}
            	}
            	float moons = past_moons(n), sunlight = lit * past_rings(n) * moons;
            	vec3 c = (albedo + shine) * sun_col.rgb * sunlight * 1.25 + albedo * 0.006;
            	// Air in front of it: most toward the edge, and only where the day is. Low sun turns it warm.
            	float depth = air * (0.10 + 0.90 * pow(1.0 - mu, 2.6));
            	float dayair = smoothstep(-0.18, 0.45, day);
            	vec3 haze = mix(air_colour() * vec3(1.5, 0.75, 0.42), air_colour(), smoothstep(-0.05, 0.35, day)) * sun_col.rgb;
            	return mix(c, haze * dayair * 0.75 * (0.15 + 0.85 * moons), clamp(depth * (0.35 + 0.65 * dayair), 0.0, 0.92)) + glow * (1.0 - 0.6 * depth);
            }

            vec4 look(vec2 at) {
            	vec2 s = at * right.w;
            	float m = dot(s, s);
            	vec3 dir = (2.0 * (s.x * right.xyz + s.y * up.xyz) + (1.0 - m) * fwd.xyz) / (1.0 + m);
            	vec3 middle = fwd.xyz * up.w;
            	float b = dot(dir, middle);
            	float past = length(middle - dir * b); // how close the line of sight passes to the planet's middle
            	vec4 o = vec4(0.0);
            	float t_ground = 1e9;
            	if (past < 1.0 && b > 0.0) {
            		t_ground = b - sqrt(1.0 - past * past);
            		vec3 n = normalize(dir * t_ground - middle);
            		float texel = 4.0 * right.w / float(tile.z) * t_ground;
            		o = vec4(surface(n, -dir, max(texel, 0.0008)), 1.0);
            	} else if (air > 0.0 && b > 0.0) {
            		// the lit shell of air beyond the edge, brightest where the sun shines through it
            		float high = (past - 1.0) / (0.14 * air + 0.001);
            		if (high < 1.0) {
            			vec3 n = normalize(dir * b - middle);
            			float day = smoothstep(-0.25, 0.35, dot(n, sun.xyz));
            			float through = pow(max(dot(dir, sun.xyz), 0.0), 6.0);
            			float thick = exp(-high * 5.5) * (1.0 - high) * (0.35 + 0.65 * air);
            			vec3 c = mix(air_colour(), vec3(1.0, 0.8, 0.6), 0.5 * through) * sun_col.rgb;
            			o = vec4(c * thick * (0.62 * day + 1.1 * through), thick * 0.8);
            		}
            	}
            	if (col_b.w > 0.5 && col_b.w < 1.5) {
            		float facing = dot(dir, pole.xyz);
            		float t = dot(middle, pole.xyz) / (abs(facing) < 1e-4 ? 1e-4 : facing);
            		if (t > 0.0) {
            			vec3 p = dir * t - middle;
            			float dens = ring_density(length(p), col_ring.w, 0.0);
            			if (dens > 0.0) {
            				// the planet's shadow across them
            				float along = dot(p, sun.xyz);
            				float aside = length(p - sun.xyz * along);
            				float lit = (along > 0.0 ? 1.0 : smoothstep(0.985, 1.02, aside)) * past_moons(p);
            				// seen from the sun's side they shine, from the other only what gets through does
            				float same = dot(sun.xyz, pole.xyz) * -facing;
            				float bright = same > 0.0 ? 0.95 : 0.55 * (1.0 - 0.75 * dens);
            				float low = clamp(abs(dot(sun.xyz, pole.xyz)) * 3.0, 0.35, 1.0);
            				float r = length(p);
            				vec3 c = col_ring.rgb * (0.8 + 0.5 * gnoise(vec3(r * 9.0, 11.5, 3.5))) * sun_col.rgb * (bright * low * lit + 0.006);
            				vec4 ring = vec4(c * dens, dens);
            				o = t < t_ground ? ring + o * (1.0 - ring.a) : o + ring * (1.0 - o.a);
            			}
            		}
            	}
            	return o;
            }

            void main() {
            	east = normalize(cross(pole.xyz, abs(dot(pole.xyz, fwd.xyz)) > 0.95 ? right.xyz : fwd.xyz));
            	ahead = cross(east, pole.xyz);
            	ivec2 px = tile.xy + ivec2(gl_GlobalInvocationID.xy);
            	vec4 sum = vec4(0.0);
            	for (int i = 0; i < 4; i++) {
            		vec2 sub = vec2(float(i & 1), float(i >> 1)) * 0.5 + 0.25;
            		vec2 at = (vec2(px) + sub) / float(tile.z) * 2.0 - 1.0;
            		sum += look(vec2(at.x, -at.y));
            	}
            	imageStore(picture, px, sum * 0.25);
            }
            """;

    // Where rings end, in planet radii. In the bake and in the sky shader.
    private const string RingOut = "\nconst float RING_OUT = 2.22;\n";

    // Rings are a flat disc of fine grooves with a few gaps: how dense they are at `r` planet radii when they begin at
    // `from`. Finer grooves than `blur` radii are left out.
    private const string RingDensity =
        RingOut
        + """

            float ring_density(float r, float from, float blur) {
            	if (r < from || r > RING_OUT) return 0.0;
            	float x = (r - from) / (RING_OUT - from), b = blur / (RING_OUT - from);
            	float broad = 0.62 + 0.9 * gnoise(vec3(x * 5.0, 3.5, 8.5));
            	float fine = 0.75 + 0.55 * gnoise(vec3(x * 34.0, 1.5, 2.5)) * smoothstep(1.0, 0.3, b * 34.0) + 0.35 * gnoise(vec3(x * 110.0, 6.5, 4.5)) * smoothstep(1.0, 0.3, b * 110.0);
            	float g = (x - 0.66) / 0.022;
            	float gap = 1.0 - 0.94 * exp(-g * g);
            	return clamp(broad * fine * gap, 0.0, 0.96) * smoothstep(0.0, 0.05, x) * smoothstep(1.0, 0.965, x);
            }
            """;

    // Part of the sky shader: up to four planets, the farthest first.
    internal const string SkyUniforms = """
        uniform int planet_n = 0;
        uniform float planet_fade = 0.0;
        uniform sampler2D planet_0 : filter_linear, repeat_disable, hint_default_transparent;
        uniform sampler2D planet_1 : filter_linear, repeat_disable, hint_default_transparent;
        uniform sampler2D planet_2 : filter_linear, repeat_disable, hint_default_transparent;
        uniform sampler2D planet_3 : filter_linear, repeat_disable, hint_default_transparent;
        uniform vec4 planet_right[4];      // the picture's axes; w half its width on the projection plane
        uniform vec4 planet_up[4];         // w distance to the planet's middle, in its radii
        uniform vec4 planet_fwd[4];        // w how much its storms move
        uniform vec4 planet_pole[4];
        uniform vec3 planet_drowns[4];     // x how much of the sky around it its light drowns, y how far (1 = most of the view), z its radii in a world unit
        uniform float planet_roam = 0.0;   // how far from the middle of the sector the camera shifts them; 0 = not at all
        uniform vec4 planet_storm[12];     // three per planet: direction from its middle, w angular radius (0 = none)
        uniform int ring_planet = -1;      // the one the viewer is so close to that its rings reach all around
        uniform vec4 ring_light;           // their color in full sunlight; w where they begin, in planet radii
        uniform vec4 ring_eye;             // w planet radii in a world unit; 0 = the camera stays at xyz
        global uniform vec3 sky_eye;       // where the camera is in the sector
        global uniform float planet_churn; // 0 to 1 and around again: where the storms are in their cycle

        """;

    internal const string SkyFunctions =
        RingOut
        + """

            // From the camera to a planet's middle, in its radii: it shifts as the camera crosses the sector.
            vec3 planet_here(int i) {
            	vec3 to = planet_fwd[i].xyz * planet_up[i].w;
            	if (planet_roam <= 0.0) return to;
            	return to - sky_eye * (min(1.0, planet_roam / max(length(sky_eye), 1e-3)) * planet_drowns[i].z);
            }
            // Its picture was painted from the middle of the sector. Where in that view to look for what the camera sees at `dir`.
            float half_size(float far) { return 1.0 / (far + sqrt(max(far * far - 1.0, 0.0))); }
            vec3 as_painted(int i, vec3 dir) {
            	if (planet_roam <= 0.0) return dir;
            	vec3 to = planet_here(i);
            	float far = length(to);
            	vec3 f = to / far, r = normalize(cross(f, planet_up[i].xyz)), u = cross(r, f);
            	vec2 s = vec2(dot(dir, r), dot(dir, u)) / max(1.0 + dot(dir, f), 1e-4) * half_size(planet_up[i].w) / half_size(far);
            	float m = dot(s, s);
            	return (2.0 * (s.x * planet_right[i].xyz + s.y * planet_up[i].xyz) + (1.0 - m) * planet_fwd[i].xyz) / (1.0 + m);
            }
            vec2 planet_place(int i, vec3 dir) {
            	vec2 s = vec2(dot(dir, planet_right[i].xyz), dot(dir, planet_up[i].xyz)) / (1.0 + dot(dir, planet_fwd[i].xyz));
            	s /= planet_right[i].w;
            	return vec2(s.x, -s.y) * 0.5 + 0.5;
            }
            vec4 planet_read(int i, vec2 at) {
            	if (i == 0) return textureLod(planet_0, at, 0.0);
            	if (i == 1) return textureLod(planet_1, at, 0.0);
            	if (i == 2) return textureLod(planet_2, at, 0.0);
            	return textureLod(planet_3, at, 0.0);
            }
            // Storms turn without a new bake: the picture is read from a little further round. Two readings half a cycle
            // apart take turns, each fading out before it has wound up too far.
            vec4 planet_stir(int i, vec3 dir, vec2 at) {
            	vec3 middle = planet_fwd[i].xyz * planet_up[i].w;
            	float b = dot(dir, middle), c = b * b - dot(middle, middle) + 1.0;
            	if (c <= 0.0) return planet_read(i, at);
            	vec3 n = dir * (b - sqrt(c)) - middle;
            	for (int k = i * 3; k < i * 3 + 3; k++) {
            		vec4 storm = planet_storm[k];
            		if (storm.w <= 0.0 || dot(n, storm.xyz) < 0.5) continue;
            		vec3 e = normalize(cross(planet_pole[i].xyz, storm.xyz)), u = cross(storm.xyz, e);
            		vec2 v = vec2(dot(n, e) / 1.75, dot(n, u));
            		float rho = length(v) / storm.w;
            		if (rho >= 1.7) continue;
            		float spin = 1.5 * planet_fwd[i].w * smoothstep(1.7, 0.3, rho) * -sign(dot(storm.xyz, planet_pole[i].xyz));
            		vec4 sum = vec4(0.0);
            		for (int h = 0; h < 2; h++) {
            			float phase = fract(planet_churn + 0.5 * float(h));
            			float a = spin * (phase - 0.5);
            			vec2 w = vec2(v.x * cos(a) - v.y * sin(a), v.x * sin(a) + v.y * cos(a));
            			w.x *= 1.75;
            			vec3 from = storm.xyz * sqrt(max(1.0 - dot(w, w), 0.0)) + e * w.x + u * w.y;
            			sum += planet_read(i, planet_place(i, normalize(middle + from))) * (1.0 - abs(2.0 * phase - 1.0));
            		}
            		return sum;
            	}
            	return planet_read(i, at);
            }
            // Eyes set for a sunlit planet can't make out faint gas and stars. What is left of them at `dir`: nothing next to a
            // large or bright planet, day side or night side, and more of it the farther away.
            float beside_planets(vec3 dir) {
            	float left = 1.0;
            	for (int i = 0; i < planet_n; i++) {
            		vec3 to = planet_here(i);
            		float far = length(to);
            		float away = acos(clamp(dot(dir, to) / far, -1.0, 1.0)) - asin(min(1.0 / far, 1.0));
            		left *= 1.0 - planet_drowns[i].x * planet_fade * (1.0 - smoothstep(0.4, 1.7, away / planet_drowns[i].y));
            	}
            	return left;
            }
            // Rings seen from among them are a cloud thicker than the sector is wide, in lanes. Its chunks are the sector's own
            // asteroids and dust, so it is clear around the viewer. Drawn anew every frame, because it fills the sky and moves with the viewer.
            const float RING_THICK = 0.17; // half of it, in planet radii

            vec4 rings_around(int i, vec3 dir, vec3 sun) {
            	vec3 pole = planet_pole[i].xyz, middle = planet_fwd[i].xyz * planet_up[i].w;
            	vec3 eye = (ring_eye.w > 0.0 ? sky_eye * ring_eye.w : ring_eye.xyz) - middle;
            	// Nothing where the planet's picture will cover it; what hangs in front of the planet is too thin to see.
            	vec3 here = planet_here(i);
            	float along = dot(here, dir);
            	if (along > 0.0 && along * along - dot(here, here) + 1.0 > 0.04) return vec4(0.0);
            	// Up to where the line of sight leaves the cloud.
            	float up = dot(eye, pole), rise = dot(dir, pole);
            	float end = (RING_THICK * 1.5 - up * sign(rise)) / max(abs(rise), 1e-3);
            	vec3 flat_eye = eye - pole * up, flat_dir = dir - pole * rise;
            	float a = max(dot(flat_dir, flat_dir), 1e-5), b = dot(flat_eye, flat_dir), c = dot(flat_eye, flat_eye) - RING_OUT * RING_OUT;
            	end = min(end, (sqrt(max(b * b - a * c, 0.0)) - b) / a);
            	if (end < 0.25) return vec4(0.0); // clear so near, as straight up and down

            	// The haze, in steps that grow with the distance. It is brighter toward the sun, as backlit dust is.
            	const int STEPS = 18;
            	float ahead = max(dot(dir, sun), 0.0), glow = 0.8 + 0.9 * ahead * ahead * ahead;
            	vec4 sum = vec4(0.0);
            	float before = 0.0;
            	for (int n = 1; n <= STEPS; n++) {
            		float q = float(n) / float(STEPS), t = end * q * (0.4 + 0.6 * q), wide = t - before;
            		vec3 p = eye + dir * (before + wide * 0.5);
            		before = t;
            		float y = dot(p, pole) / RING_THICK, r = length(p - pole * dot(p, pole));
            		// Layers, which bend a little with the distance from the planet, and from afar run together into bands.
            		float at = y + 0.10 * sin(r * 9.0) + 0.04 * sin(r * 23.0 + 1.0);
            		float lanes = 0.5 + 0.34 * sin(at * 9.0 + 0.6) + 0.3 * sin(at * 21.0 + 2.0) * sin(at * 5.0 + 1.0) + 0.12 * sin(at * 43.0);
            		// Never quite empty: level with a gap, the line of sight stays in it and it would be a hard black line.
            		lanes = 0.24 + 0.76 * max(lanes, 0.0);
            		float g = (r - 1.83) / 0.03;
            		lanes *= 1.0 - 0.85 * exp(-g * g);
            		float dens = lanes * exp(-y * y * y * y) * smoothstep(0.25, 0.8, t) * smoothstep(ring_light.w, ring_light.w + 0.25, r) * smoothstep(RING_OUT, RING_OUT - 0.1, r);
            		float over = dot(p, sun);
            		float lit = over > 0.0 ? 1.0 : smoothstep(0.97, 1.03, length(p - sun * over)); // the planet's shadow
            		float take = (1.0 - exp(-3.0 * dens * wide)) * (1.0 - sum.a);
            		sum += vec4(ring_light.rgb * (glow * lit + 0.01), 1.0) * take;
            	}
            	return sum;
            }
            // The planets over what is behind them; `haze`: the rings around the viewer, from rings_around. `gain` scales their light.
            vec3 with_planets(vec3 color, vec3 dir, vec3 sun, float gain, vec4 haze) {
            	for (int i = 0; i < planet_n; i++) {
            		if (i == ring_planet) color = color * (1.0 - haze.a) + haze.rgb * gain;
            		vec3 seen = as_painted(i, dir);
            		vec2 at = planet_place(i, seen);
            		if (dot(seen, planet_fwd[i].xyz) > 0.0 && all(greaterThanEqual(at, vec2(0.0))) && all(lessThanEqual(at, vec2(1.0)))) {
            			vec4 p = (planet_fwd[i].w > 0.0 ? planet_stir(i, seen, at) : planet_read(i, at)) * planet_fade;
            			color = color * (1.0 - p.a) + p.rgb * gain;
            		}
            	}
            	return color;
            }
            """;
}
