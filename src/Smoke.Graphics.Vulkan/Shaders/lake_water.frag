#version 450
#extension GL_GOOGLE_include_directive : require
#include "public/smoke_surface.glsl"

// Lake water on Smoke's public surface contract: wind waves filtered to the pixel, reflections of the shore and the clouds,
// refraction and depth tint. Compiled without -O: optimising drops unused inputs and the interface stops matching the vertex shader.
// Material customParams layout (LakeWater packs it):
//   customParams[0]: x = wave scale, y = wave speed, z = refraction strength, w = caustic/shimmer intensity
//   customParams[1]: rgb = shallow water tint, w = depth absorption rate
//   customParams[2]: rgb = deep water tint, w = Fresnel exponent

float waterHash(vec2 p) {
    vec3 p3 = fract(vec3(p.xyx) * vec3(0.1031, 0.1030, 0.0973));
    p3 += dot(p3, p3.yzx + 33.33);
    return fract((p3.x + p3.y) * p3.z);
}

// Value noise: x the value, yz its gradient.
vec3 waterNoise(vec2 p) {
    vec2 cell = floor(p);
    vec2 f = p - cell;
    vec2 u = f * f * f * (f * (f * 6.0 - 15.0) + 10.0);
    vec2 du = 30.0 * f * f * (f * (f - 2.0) + 1.0);
    float a = waterHash(cell);
    float b = waterHash(cell + vec2(1.0, 0.0));
    float c = waterHash(cell + vec2(0.0, 1.0));
    float d = waterHash(cell + vec2(1.0, 1.0));
    float k = a - b - c + d;
    return vec3(a + (b - a) * u.x + (c - a) * u.y + k * u.x * u.y,
                du * vec2(b - a + k * u.y, c - a + k * u.x));
}

// Slope of the surface (xy) and the variance of the slope the pixel is too large to resolve (z).
vec3 waterSlope(vec2 p, float footprint, float t) {
    vec2 wind = length(shadow.wind.xy) > 1e-4 ? normalize(shadow.wind.xy) : vec2(0.8, 0.6);
    float strength = 0.030 + 0.035 * clamp(shadow.wind.w, 0.0, 1.0);
    // Broad calm and ruffled patches, as gusts leave them.
    float gust = 0.55 + 0.9 * waterNoise(p / 38.0 - wind * t * 0.04).x;
    vec2 slope = vec2(0.0);
    float hidden = 0.0;
    float waveLength = 4.2;
    mat2 turn = mat2(wind, vec2(-wind.y, wind.x));
    for (int i = 0; i < 6; i++) {
        float kept = 1.0 - smoothstep(0.18, 0.55, footprint / waveLength);
        // Crests are longer across the wind than along it.
        vec2 stretch = vec2(1.0, 0.45) / waveLength;
        float speed = 1.25 * sqrt(waveLength);
        if (kept > 0.0) {
            vec2 local = (transpose(turn) * p - vec2(speed * t, 0.0)) * stretch + float(i) * 19.7;
            vec2 g = waterNoise(local).yz * vec2(1.0, 0.45);
            slope += turn * g * (strength * kept);
        }
        hidden += strength * strength * (1.0 - kept * kept) * 0.6;
        turn = turn * mat2(0.88, 0.47, -0.47, 0.88);
        waveLength *= 0.52;
    }
    return vec3(slope * gust, hidden * gust * gust);
}

float waterCaustic(vec2 p, float t) {
    float a = waterNoise(p * 1.9 + vec2(t * 0.35, -t * 0.22)).x;
    float b = waterNoise(p * 2.3 - vec2(t * 0.27, t * 0.31) + 11.0).x;
    float ridge = 1.0 - abs(a + b - 1.0);
    return pow(clamp(ridge, 0.0, 1.0), 9.0);
}

void main() {
    float waveScale = max(material.customParams[0].x, 0.05);
    float waveSpeed = material.customParams[0].y;
    float refractStrength = max(material.customParams[0].z, 0.0);
    float causticStrength = max(material.customParams[0].w, 0.0);

    vec3 shallowTint = material.customParams[1].rgb;
    float absorptionRate = max(material.customParams[1].w, 0.05);
    vec3 deepTint = material.customParams[2].rgb;
    float fresnelPower = max(material.customParams[2].w, 1.0);

    float t = smokeTime() * waveSpeed;
    vec2 wp = smokeWorldPosition().xz * waveScale;
    vec2 dx = dFdx(wp);
    vec2 dy = dFdy(wp);
    // A pixel at a grazing angle is long and narrow: the geometric mean keeps ripples without letting them alias.
    float footprint = sqrt(length(dx) * length(dy));
    vec3 waves = waterSlope(wp, footprint, t);

    vec3 viewDir = smokeViewDirection();
    vec3 n = normalize(vec3(-waves.x, 1.0, -waves.y));
    // Waves that lean away from the viewer are hidden behind the ones in front.
    float grazing = 1.0 - clamp(viewDir.y * 4.0, 0.0, 1.0);
    n = normalize(mix(n, vec3(0.0, 1.0, 0.0), 0.65 * grazing));
    float ndotv = clamp(dot(n, viewDir), 0.0, 1.0);
    float roughness = clamp(sqrt(sqrt(0.00003 + 2.0 * waves.z)), 0.05, 0.38);
    float fresnel = 0.02 + (1.0 - roughness * 0.8 - 0.02) * pow(1.0 - ndotv, fresnelPower);

    vec2 screenUv = smokeScreenUv();
    float straight = smokeOpaqueThickness(screenUv);
    float waterDepth = texCoord.x > 0.001 ? texCoord.x : straight * max(viewDir.y, 0.05);
    vec2 bend = n.xz * refractStrength * 4.0 * clamp(straight, 0.0, 1.0);
    // What stands in front of the water must not bleed into it.
    if (smokeOpaqueThickness(screenUv + bend) <= 0.02)
        bend = vec2(0.0);
    vec3 sceneColor = smokeSampleOpaqueScene(screenUv + bend);

    // Light crosses the water down to the bottom and back along the view ray.
    float path = waterDepth * (1.0 + 1.0 / max(viewDir.y, 0.25));
    vec3 transmittance = exp(-path * absorptionRate * vec3(1.0, 0.42, 0.36));
    float depthFactor = 1.0 - exp(-path * absorptionRate);

    vec3 toSun = normalize(shadow.lightDirection.xyz);
    vec3 sun = shadow.lightColor.rgb;
    vec3 incoming = shadow.skyAmbient.rgb * 1.5 + sun * (0.30 * clamp(toSun.y, 0.0, 1.0));
    vec3 body = mix(shallowTint, deepTint, depthFactor) * incoming;

    float caustics = waterCaustic(wp, t) * exp(-waterDepth * 1.2) * smoothstep(0.02, 0.25, waterDepth) * causticStrength;
    sceneColor *= 1.0 + 1.6 * caustics * clamp(toSun.y * 2.0, 0.0, 1.0);
    vec3 transmitted = sceneColor * transmittance + body * depthFactor;
    // Sunlight through the crests, looking toward the sun.
    float toward = pow(max(dot(-viewDir, toSun), 0.0), 4.0);
    transmitted += vec3(0.02, 0.10, 0.075) * sun * (toward * clamp(length(waves.xy) * 3.0, 0.0, 1.0) * depthFactor);

    vec3 mirror = reflect(-viewDir, n);
    // A mirror ray that dips under the lake meets the next wave and leaves upward.
    mirror.y = max(abs(mirror.y), 0.004);
    mirror = normalize(mirror);
    vec3 reflected = smokeReflection(mirror, roughness, 700.0);

    // The glitter path of the sun: a GGX lobe as wide as the waves the pixel cannot show.
    vec3 h = normalize(toSun + viewDir);
    float ndoth = max(dot(n, h), 0.0);
    float glintAlpha = max(roughness * roughness, 0.006);
    float a2 = glintAlpha * glintAlpha;
    float lobe = ndoth * ndoth * (a2 - 1.0) + 1.0;
    float glint = a2 / (3.14159265 * lobe * lobe) * (0.02 + 0.98 * pow(1.0 - max(dot(viewDir, h), 0.0), 5.0)) * 0.25;
    vec3 sparkle = sun * min(glint, 12.0) * smoothstep(0.0, 0.08, toSun.y);

    vec3 finalColor = mix(transmitted, reflected, clamp(fresnel, 0.0, 1.0)) + sparkle;

    // A thin, broken line of foam where the water laps the shore.
    vec2 shore = smokeWorldPosition().xz;
    float lap = 0.05 + 0.04 * sin(t * 0.9 + waterNoise(shore * 0.16).x * 12.0);
    float foam = (1.0 - smoothstep(0.0, lap, waterDepth)) * smoothstep(0.45, 0.75, waterNoise(shore * 5.5 + t * 0.1).x);
    finalColor = mix(finalColor, vec3(0.80, 0.83, 0.80) * (shadow.skyAmbient.rgb + sun * 0.35 * max(toSun.y, 0.0)), foam * 0.6);

    finalColor = smokeSceneFog(finalColor, length(smokeCameraPosition() - worldPosition));
    // The refracted scene is already in the colour: only the waterline blends with what is behind it.
    outColor = vec4(max(finalColor, vec3(0.0)), smoothstep(0.0, 0.06, waterDepth));
}
