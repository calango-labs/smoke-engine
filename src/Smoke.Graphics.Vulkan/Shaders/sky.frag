#version 450
#extension GL_GOOGLE_include_directive : require
#include "rain-density.glsl"
#include "public/smoke_atmosphere.glsl"

layout(early_fragment_tests) in;
layout(location = 0) in vec3 direction;
layout(location = 1) flat in vec3 horizonColor;
layout(location = 2) flat in vec3 zenithColor;
layout(location = 3) flat in vec4 sunDirection;
layout(location = 4) flat in vec4 sunColor;
layout(location = 5) in vec4 skyParams;
layout(location = 6) flat in vec4 cloudParams;
layout(location = 7) flat in vec4 rainRegion;
layout(location = 8) flat in vec3 rainParams;
layout(location = 0) out vec4 outColor;

layout(std140, set = 1, binding = 1) uniform SceneUniforms {
    mat4 sceneToShadow[4];
    vec4 wind;
    vec4 jitter;
    vec4 previousWind;
    vec4 wave[4];
    vec4 waveTime;
    vec4 ripple[4];
    vec4 splitDepths;
    vec4 texelSizes;
    vec4 parameters;
    vec4 fogColor;
    vec4 fogDistances;
    vec4 lightDirection;
    vec4 lightColor;
    vec4 skyAmbient;
    vec4 groundAmbient;
    vec4 atmosphereParams;
    vec4 localLightCount;
    vec4 localLightPosRange[4];
    vec4 localLightColor[4];
    vec4 localLightDirOuter[4];
    vec4 skySh[9];
    vec4 cloudShadow;
    vec4 rainRegion;
    vec4 rainWeather;
    vec4 rainCellMeta;
    vec4 rainCells[12];
    // z above 0 when the volumetric clouds draw: see viewport.frag.
    vec4 cloudShadowMap;
} shadow;

float hash2(vec2 p) {
    return fract(sin(dot(p, vec2(127.1, 311.7))) * 43758.5453);
}

float hash3(vec3 p) {
    return fract(sin(dot(p, vec3(127.1, 311.7, 74.7))) * 43758.5453);
}

float valueNoise(vec2 p) {
    vec2 i = floor(p);
    vec2 f = fract(p);
    f = f * f * (3.0 - 2.0 * f);
    return mix(mix(hash2(i), hash2(i + vec2(1.0, 0.0)), f.x),
               mix(hash2(i + vec2(0.0, 1.0)), hash2(i + vec2(1.0, 1.0)), f.x), f.y);
}

// Sine-free 2D hash gradient matching viewport.frag for fast sky/cloud rendering.
vec2 cloudGradient(vec2 cell) {
    vec3 p3 = fract(vec3(cell.xyx) * vec3(0.1031, 0.1030, 0.0973));
    p3 += dot(p3, p3.yzx + 33.33);
    return -1.0 + 2.0 * fract((p3.xx + p3.yz) * p3.zy);
}

float cloudGradientNoise(vec2 p) {
    vec2 i = floor(p);
    vec2 f = fract(p);
    vec2 u = f * f * f * (f * (f * 6.0 - 15.0) + 10.0);
    return mix(mix(dot(cloudGradient(i), f), dot(cloudGradient(i + vec2(1.0, 0.0)), f - vec2(1.0, 0.0)), u.x),
               mix(dot(cloudGradient(i + vec2(0.0, 1.0)), f - vec2(0.0, 1.0)), dot(cloudGradient(i + vec2(1.0, 1.0)), f - vec2(1.0, 1.0)), u.x),
               u.y);
}

// 0..1 with a mean of about 0.5; clouds are the part above a coverage-dependent threshold.
float cloudField(vec2 plane, float time) {
    // The clouds change shape as well as drift: each octave of the noise (and the domain warp) slides on a small circle of its own
    // in noise space, at its own speed, so the octaves move against each other and the pattern forms and dissolves. The loop is
    // 240 s and every octave runs a whole number of turns in it, so it closes (the atmosphere clock restarts every 3600 s).
    float phase = time * (6.28318530718 / 240.0);
    vec2 p = plane / 1150.0;
    vec2 warpShift = vec2(cos(phase), sin(phase)) * 0.55;
    p += vec2(cloudGradientNoise(p * 0.8 + vec2(5.2, 1.3) + warpShift), cloudGradientNoise(p * 0.8 + vec2(1.7, 9.2) - warpShift.yx)) * 0.5;
    const mat2 turn = mat2(0.8, -0.6, 0.6, 0.8);
    float n = 0.0;
    float amplitude = 0.5;
    for (int octave = 0; octave < 4; octave++) {
        float turns = float(octave + 1);
        vec2 shift = vec2(cos(phase * turns + turns * 1.7), sin(phase * turns + turns * 1.7)) * (0.22 + 0.10 * float(octave));
        n += amplitude * cloudGradientNoise(p + shift);
        p = turn * p * 2.03 + vec2(17.1, 3.7);
        amplitude *= 0.5;
    }
    // A very large-scale mask on top: it lifts the field into a few giant masses and drops it into open sky between them, so the
    // clouds come in groups of different sizes with clear gaps, not an even carpet of the same-sized blobs.
    float big = cloudGradientNoise(plane / 5200.0 + vec2(9.1, 2.7) + vec2(cos(phase), sin(phase)) * 0.12);
    float mid = cloudGradientNoise(plane / 2300.0 + vec2(3.3, 6.1));
    return clamp(n * 1.1 + 0.5 + big * 0.55 + mid * 0.18, 0.0, 1.0);
}

float cloudThreshold(float coverage) {
    return mix(0.72, 0.34, coverage);
}

vec3 rainCloudColor(vec3 skyColor, vec3 ray) {
    vec2 radii = rainRegion.zw;
    vec2 groundOrigin = (cloudParams.xy - rainRegion.xy) / radii;
    float storm = smoothstep(0.0, 0.19, rainParams.x);
    float severity = clamp(rainParams.x / 0.75, 0.0, 1.0);
    vec3 rainTint = rainParams.z * vec3(0.80, 0.88, 0.96);
    // Overhead haze uses the same wider falloff as RainRegion.SampleAtmosphere.
    float widerHaze = 1.0 - smoothstep(0.36, 2.02, dot(groundOrigin, groundOrigin));
    float localAtmosphere = mix(rainDensity(groundOrigin), widerHaze, 0.55);
    float altitude = max(ray.y, 0.0);
    vec2 hazeField = ray.xz * 5.0 + ray.y * vec2(2.1, -1.4) + groundOrigin * 1.6;
    float hazeBody = 0.74 * valueNoise(hazeField) + 0.26 * valueNoise(hazeField * 2.2 + 8.7);
    float cloudShade = mix(mix(0.76, 1.12, hazeBody), mix(0.39, 0.82, hazeBody), severity);
    vec3 underside = rainTint * mix(0.91, cloudShade, smoothstep(0.0, 0.28, altitude));
    float ceiling = mix(0.58, 1.0, smoothstep(0.20, 0.68, rainParams.x));
    skyColor = mix(skyColor, underside, storm * localAtmosphere * ceiling);

    // Fade with the length of the ray inside the rain. The chord shrinks to zero at the outer edge and transitions
    // continuously when the camera enters the footprint.
    float toCloud = ray.y > 0.0001 ? clamp(rainParams.y / ray.y, 0.0, 16000.0) : 16000.0;
    float rainMetres = rainOpticalLength(groundOrigin, ray.xz / radii, toCloud);
    if (rainMetres > 0.0) {
        float shaftNoise = valueNoise(ray.xz * 24.0 - cloudParams.zw * 0.0015);
        float veil = 1.0 - exp(-rainMetres * rainParams.x * mix(0.0012, 0.0024, shaftNoise));
        skyColor = mix(skyColor, rainTint, veil);
    }
    // The volumetric clouds draw the cloud over the rain themselves.
    if (shadow.cloudShadowMap.z > 0.0)
        return skyColor;

    // Optical length through a rounded cloud body. Texture changes the light transmitted through the mass, never
    // its coverage. The cloud extends beyond the surface footprint and forms a closed base over its raining core.
    float halfThickness = mix(160.0, 270.0, severity);
    float spread = mix(1.52, 1.77, severity);
    vec2 cloudRadii = radii * spread;
    vec3 origin = vec3(groundOrigin.x / spread, -(rainParams.y + halfThickness * 0.34) / halfThickness, groundOrigin.y / spread);
    vec3 directionInCloud = ray / vec3(cloudRadii.x, halfThickness, cloudRadii.y);
    float a = dot(directionInCloud, directionInCloud);
    float b = dot(origin, directionInCloud);
    float discriminant = b * b - a * (dot(origin, origin) - 1.96);
    if (discriminant <= 0.0)
        return skyColor;
    float root = sqrt(discriminant);
    float entry = max(0.0, (-b - root) / a);
    float exitDistance = (-b + root) / a;
    float thickness = max(0.0, exitDistance - entry);
    if (thickness <= 0.0)
        return skyColor;
    // The rough shell shapes the perimeter. Radius dominates the density so the opaque core stays connected.
    // Dithered per pixel: with a handful of fixed steps the shell showed concentric arcs and sharp wedges.
    const int samples = 12;
    float stepLength = thickness / float(samples);
    float dither = fract(52.9829189 * fract(dot(gl_FragCoord.xy, vec2(0.06711056, 0.00583715))));
    float opticalDepth = 0.0;
    float averageShade = 0.0;
    for (int i = 0; i < samples; ++i) {
        vec3 samplePoint = origin + directionInCloud * (entry + (float(i) + dither) * stepLength);
        vec2 p = samplePoint.xz * vec2(3.5, 4.1) + samplePoint.y * vec2(1.9, -2.2) - cloudParams.zw * 0.0006;
        float coarse = valueNoise(p);
        float fine = valueNoise(p * 2.5 + 4.7);
        float loft = valueNoise(p * 0.46 + 11.7);
        samplePoint.y += (loft - 0.5) * 0.34;
        float shell = length(samplePoint) + (coarse - 0.5) * 0.29 + (fine - 0.5) * 0.10;
        float density = 1.0 - smoothstep(0.57, 1.06, shell);
        averageShade += (0.76 * coarse + 0.24 * fine) * density;
        opticalDepth += density;
    }
    float opacity = storm * (1.0 - exp(-opticalDepth * stepLength * mix(0.011, 0.020, severity)));
    float shade = averageShade / max(opticalDepth, 0.001);
    vec3 cloudColor = rainTint * mix(mix(0.72, 0.92, shade), mix(0.32, 0.66, shade), severity);
    // The underside churns: ragged darker bellies and lighter gaps from the sky's own cloud field, at two sizes, read on the
    // cloud base and faded out toward the horizon where that plane stretches.
    vec2 belly = cloudParams.xy + ray.xz * (rainParams.y / max(ray.y, 0.10)) - cloudParams.zw * 2.2;
    float broad = cloudField(belly * 1.7, skyParams.w);
    float ragged = cloudField(belly.yx * 4.6 + vec2(731.0, 177.0), skyParams.w * 2.0);
    float churn = smoothstep(0.28, 0.78, broad * 0.68 + ragged * 0.32);
    float seen = smoothstep(0.04, 0.30, ray.y);
    cloudColor *= mix(1.0, mix(0.66, 1.42, churn), seen * mix(0.75, 1.0, severity));
    return mix(skyColor, cloudColor, opacity);
}

vec3 rainCellsColor(vec3 skyColor, vec3 ray) {
    int cellCount = clamp(int(shadow.rainCellMeta.x + 0.5), 0, 12);
    if (cellCount <= 0)
        return skyColor;
    float baseAlt = shadow.rainCellMeta.y;
    vec3 rainTint = max(shadow.rainCellMeta.z, 0.05) * vec3(0.80, 0.88, 0.96);
    float dither = fract(52.9829189 * fract(dot(gl_FragCoord.xy, vec2(0.06711056, 0.00583715))));
    for (int cellIndex = 0; cellIndex < cellCount; ++cellIndex) {
        vec4 cell = shadow.rainCells[cellIndex];
        if (cell.z <= 0.0 || cell.w <= 0.001)
            continue;
        if (rainParams.x > 0.0 && distance(cell.xy, rainRegion.xy) <= 5.0)
            continue;
        vec2 radii = vec2(cell.z);
        vec2 groundOrigin = (cloudParams.xy - cell.xy) / radii;
        float density = cell.w;
        float storm = smoothstep(0.0, 0.19, density);
        float severity = clamp(density / 0.75, 0.0, 1.0);
        float toCloud = ray.y > 0.0001 ? clamp(max(baseAlt, 1.0) / ray.y, 0.0, 16000.0) : 16000.0;
        float rainMetres = rainOpticalLength(groundOrigin, ray.xz / radii, toCloud);
        if (rainMetres > 0.0) {
            float shaftNoise = valueNoise(ray.xz * 24.0 - cloudParams.zw * 0.0015 + vec2(float(cellIndex) * 3.7, 0.0));
            float veil = 1.0 - exp(-rainMetres * density * mix(0.0012, 0.0024, shaftNoise));
            skyColor = mix(skyColor, rainTint, veil);
        }
        if (shadow.cloudShadowMap.z > 0.0)
            continue;
        float halfThickness = mix(160.0, 270.0, severity);
        float spread = mix(1.52, 1.77, severity);
        vec2 cloudRadii = radii * spread;
        vec3 origin = vec3(groundOrigin.x / spread, -(baseAlt + halfThickness * 0.34) / halfThickness, groundOrigin.y / spread);
        vec3 directionInCloud = ray / vec3(cloudRadii.x, halfThickness, cloudRadii.y);
        float a = dot(directionInCloud, directionInCloud);
        float b = dot(origin, directionInCloud);
        float discriminant = b * b - a * (dot(origin, origin) - 1.96);
        if (discriminant <= 0.0)
            continue;
        float root = sqrt(discriminant);
        float entry = max(0.0, (-b - root) / a);
        float exitDistance = (-b + root) / a;
        float thickness = max(0.0, exitDistance - entry);
        if (thickness <= 0.0)
            continue;
        const int samples = 8;
        float stepLength = thickness / float(samples);
        float opticalDepth = 0.0;
        float averageShade = 0.0;
        for (int s = 0; s < samples; ++s) {
            vec3 samplePoint = origin + directionInCloud * (entry + (float(s) + dither) * stepLength);
            vec2 p = samplePoint.xz * vec2(3.5, 4.1) + samplePoint.y * vec2(1.9, -2.2) - cloudParams.zw * 0.0006;
            float coarse = valueNoise(p);
            float fine = valueNoise(p * 2.5 + 4.7);
            float shell = length(samplePoint) + (coarse - 0.5) * 0.29 + (fine - 0.5) * 0.10;
            float cellDensity = 1.0 - smoothstep(0.57, 1.06, shell);
            averageShade += (0.76 * coarse + 0.24 * fine) * cellDensity;
            opticalDepth += cellDensity;
        }
        float opacity = storm * (1.0 - exp(-opticalDepth * stepLength * mix(0.011, 0.020, severity)));
        float shade = averageShade / max(opticalDepth, 0.001);
        vec3 cloudColor = rainTint * mix(mix(0.72, 0.92, shade), mix(0.32, 0.66, shade), severity);
        skyColor = mix(skyColor, cloudColor, opacity);
    }
    return skyColor;
}

void main() {
    vec3 ray = normalize(direction);
    float altitude = max(ray.y, 0.0);
    vec3 toSun = normalize(sunDirection.xyz);
    float sunDot = max(dot(ray, toSun), 0.0);
    // At near-total coverage the cloud field varies the thickness of a continuous deck.
    // The volumetric clouds replace the painted ones.
    float coverage = shadow.cloudShadowMap.z > 0.0 ? 0.0 : skyParams.z;
    float overcastDeck = smoothstep(0.86, 0.97, coverage);
    vec3 skyColor = mix(horizonColor, zenithColor, sqrt(altitude));
    // Daytime sky structure (Rayleigh-like, cheap): the zenith deepens to a saturated blue, the sky 90 degrees from the sun is
    // darker than the sky around it, and a pale haze band sits on the horizon. A flat two-colour gradient read as a backdrop.
    float day = smoothstep(-0.02, 0.25, toSun.y);
    if (day > 0.0) {
        float zenithShare = smoothstep(0.15, 0.95, altitude);
        float zenithLuma = dot(zenithColor, vec3(0.2126, 0.7152, 0.0722));
        vec3 deepZenith = mix(vec3(zenithLuma), zenithColor, 1.35) * 0.92;
        vec3 structured = mix(skyColor, max(deepZenith, vec3(0.0)), zenithShare * 0.6);
        float cosSun = dot(ray, toSun);
        structured *= 0.86 + 0.24 * cosSun * cosSun;
        float haze = pow(1.0 - altitude, 8.0);
        structured = mix(structured, horizonColor * 1.12 + vec3(0.02), haze * 0.55);
        skyColor = mix(skyColor, structured, day);
    }
    // Night is read from the palette (a very dark zenith): the day and the sunset keep their own look. The block below gives
    // the night sky its horizon band and deep blue overhead.
    float night = 1.0 - smoothstep(0.025, 0.060, dot(zenithColor, vec3(0.3, 0.6, 0.1)));
    if (night > 0.0) {
        vec3 shoulder = mix(zenithColor, horizonColor, 0.20) * 1.55 + vec3(0.003, 0.010, 0.026);
        vec3 dome = mix(horizonColor, shoulder, smoothstep(0.0, 0.17, altitude));
        dome = mix(dome, zenithColor, smoothstep(0.12, 0.85, altitude));
        float sunSide = pow(max(dot(normalize(ray.xz + vec2(1e-4)), normalize(toSun.xz + vec2(1e-4))), 0.0), 2.0);
        dome += horizonColor * 0.30 * sunSide * pow(1.0 - altitude, 6.0);
        skyColor = mix(skyColor, dome, night);
    }
    float cloudAlpha = 0.0;
    if (coverage > 0.01 && (ray.y > 0.04 || overcastDeck > 0.0)) {
        // The ray is carried to the cloud layer (1800 m up, the same plane the ground shadows are cast from) and the shared cloud
        // field is read there once, with the same drift as the shadows. The volume comes from the light: the thin rim and the
        // side toward the sun are bright, the thick body is grey-blue.
        const float cloudAltitude = 1800.0;
        vec2 plane = cloudParams.xy + ray.xz * (cloudAltitude / max(ray.y, 0.04)) - cloudParams.zw;
        float fbm = cloudField(plane, skyParams.w);
        float threshold = cloudThreshold(skyParams.z) - 0.09;
        float density = smoothstep(threshold - 0.04, threshold + 0.24, fbm);
        float thick = smoothstep(threshold + 0.03, threshold + 0.34, fbm);
        float fbmSun = cloudField(plane + normalize(toSun.xz + vec2(1e-4)) * 150.0, skyParams.w);
        float facing = clamp(0.45 + (fbm - fbmSun) * 3.4, 0.0, 1.0);
        vec3 cloudShadow = (zenithColor * 0.85 + horizonColor * 0.45) * 0.62;
        vec3 cloudLit = horizonColor * 0.78 + zenithColor * 0.20 + sunColor.rgb * 0.13;
        float lightLevel = clamp(mix(1.0, 0.30, thick) * (0.62 + 0.75 * facing), 0.0, 1.0);
        vec3 cloudBase = mix(cloudShadow, cloudLit, lightLevel);
        // Near the horizon the layer is seen edge-on and its detail stretches into streaks: it fades into the haze there.
        float horizonFade = smoothstep(mix(0.05, 0.18, night), mix(0.30, 0.50, night), ray.y);
        cloudAlpha = density * 0.93 * horizonFade * mix(1.0, 0.30, night);
        vec3 silverLining = sunColor.rgb * pow(sunDot, 6.0) * 0.30;
        cloudBase *= 0.92;
        // Only a broad, gentle variation inside the masses; finer noise reads as grain.
        cloudBase *= 1.0 + 0.16 * cloudGradientNoise(plane / 180.0) * thick;
        skyColor = mix(skyColor, (cloudBase + silverLining) * mix(1.0, 0.16, night), cloudAlpha);
        if (overcastDeck > 0.0) {
            vec3 deckBase = mix(horizonColor * 0.88, zenithColor, sqrt(altitude));
            vec3 deck = deckBase * mix(0.72, 1.25, smoothstep(0.20, 0.78, fbm));
            skyColor = mix(skyColor, mix(horizonColor, deck, smoothstep(0.0, 0.21, altitude)), overcastDeck);
            cloudAlpha = mix(cloudAlpha, 1.0, overcastDeck);
        }
    }
    if (sunColor.w > 0.0 && night > 0.0 && ray.y > 0.05) {
        // Crisp twinkling stars peeking between drifting night clouds.
        float nightFactor = night;
        // Milky Way: a soft diagonal band, mottled by noise, blue with a faint magenta dust lane.
        vec3 galaxyNormal = normalize(vec3(0.35, 0.80, 0.48));
        float offPlane = dot(ray, galaxyNormal);
        float band = exp(-offPlane * offPlane / 0.020);
        float mottle = 0.55 + 0.9 * cloudGradientNoise(ray.xz * 5.0 + ray.y * 3.0 + vec2(3.1, 7.7))
                           + 0.5 * cloudGradientNoise(ray.xz * 13.0 + ray.y * 8.0);
        vec3 galaxy = mix(vec3(0.022, 0.036, 0.085), vec3(0.050, 0.026, 0.060), clamp(mottle - 0.4, 0.0, 1.0)) * band * max(mottle, 0.0);
        skyColor += galaxy * nightFactor * smoothstep(0.02, 0.2, ray.y) * (1.0 - cloudAlpha * 0.8);
        const float starScale = 230.0;
        vec3 starCell = floor(ray * starScale);
        float starSeed = hash3(starCell);
        if (starSeed > 0.9975) {
            vec3 cellCenter = normalize(starCell + 0.5);
            float dist = length(ray - cellCenter) * starScale;
            float twinkle = 0.65 + 0.35 * sin(skyParams.w * (1.8 + fract(starSeed * 71.0) * 3.0) + starSeed * 62.8);
            float star = smoothstep(0.0, 1.0, 1.0 - dist / 0.55) * twinkle * smoothstep(0.05, 0.28, ray.y) * (1.0 - cloudAlpha);
            vec3 starTint = mix(vec3(0.78, 0.88, 1.0), vec3(1.0, 0.92, 0.76), fract(starSeed * 19.0));
            skyColor += starTint * star * nightFactor * 1.3;
        }
    }
    if (sunDirection.w > 0.0) {
        // Warm horizon atmospheric scatter, Mie halo and crisp solar/lunar disc above the horizon.
        float aboveHorizon = smoothstep(-0.05, 0.10, ray.y);
        float horizonBand = pow(1.0 - altitude, 5.0) * 0.22 * sunDirection.w;
        float halo = pow(sunDot, 10.0) * 0.35 + pow(sunDot, 64.0) * 0.65;
        float disc = smoothstep(0.9985, 0.9996, sunDot) * 2.2;
        float visibility = aboveHorizon * (1.0 - overcastDeck);
        skyColor += mix(horizonColor, sunColor.rgb, 0.35) * horizonBand * visibility;
        skyColor += sunColor.rgb * (halo + disc) * sunDirection.w * visibility;
    }
    // At and below the horizon the ray ends in the same air the far ground fades into, so the edge of the world leaves no line.
    if (shadow.fogDistances.w > 0.5) {
        vec3 air = smokeAirColor(shadow.fogColor, ray, normalize(shadow.lightDirection.xyz), shadow.lightColor.rgb);
        skyColor = mix(air, skyColor, smoothstep(-0.02, 0.10, ray.y));
    }
    if (rainParams.x > 0.0)
        skyColor = rainCloudColor(skyColor, ray);
    if (shadow.rainCellMeta.x > 0.5)
        skyColor = rainCellsColor(skyColor, ray);
    outColor = vec4(max(skyColor, vec3(0.0)), 1.0);
}
