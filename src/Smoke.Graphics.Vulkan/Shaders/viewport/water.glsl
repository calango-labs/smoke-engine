// Depth of the opaque hit behind this fragment, in metres along the camera axis.
float waterThickness(vec2 pixel) {
    float z = texelFetch(opaqueScene[1], ivec2(pixel), 0).r;
    float viewZ = scene.projection.w / min(z - scene.projection.z, -1e-6);
    return max(0.0, (viewZ - 1.0 / gl_FragCoord.w) * shadow.fogDistances.z);
}

vec3 transmittedScene(vec3 n, vec3 view, float thickness) {
    vec2 pixel = gl_FragCoord.xy;
    vec3 forward = normalize(-vec3(scene.eyeX, scene.eyeY, scene.eyeZ));
    vec3 right = normalize(cross(forward, vec3(0, 1, 0)));
    vec3 up = cross(right, forward);
    vec3 ray = refract(-view, n, 1.0 / 1.333);
    vec3 bend = ray / max(dot(ray, forward), 0.25) + view / max(dot(-view, forward), 0.25);
    vec2 offset = vec2(dot(bend, right), -dot(bend, up)) * scene.projection.xy;
    float distanceToSurface = shadow.fogDistances.z / gl_FragCoord.w;
    vec2 size = shadow.waveTime.zw;
    offset *= size * 0.5 * min(thickness, 0.38) / max(distanceToSurface + thickness, 0.01);
    offset *= min(1.0, 0.045 * size.y / max(length(offset), 0.01));
    vec2 samplePixel = clamp(pixel + offset, vec2(0.5), size - 0.5);
    // Reject foreground silhouettes at the displaced coordinate.
    float hit = waterThickness(samplePixel);
    float confidence = smoothstep(0.0, 0.06, hit) *
        (1.0 - smoothstep(0.12, 0.55, abs(hit - thickness)));
    samplePixel = mix(pixel, samplePixel, confidence);
    hit = mix(thickness, hit, confidence);
    vec3 source = textureLod(opaqueScene[0], samplePixel / vec2(textureSize(opaqueScene[0], 0)), 0.0).rgb;
    return source * exp(-vec3(0.35, 0.09, 0.055) * min(hit, 4.0));
}

// Screen-space glass refraction and Beer-Lambert volume attenuation against the opaque scene snapshot.
vec3 transmittedGlass(vec3 n, vec3 view, float ior, float thickness, vec3 attenuationColor) {
    vec2 pixel = gl_FragCoord.xy;
    vec2 size = max(shadow.waveTime.zw, vec2(1.0));
    float bgThickness = waterThickness(pixel);
    vec3 forward = normalize(-vec3(scene.eyeX, scene.eyeY, scene.eyeZ));
    vec3 refUp = abs(forward.y) < 0.99 ? vec3(0.0, 1.0, 0.0) : vec3(0.0, 0.0, 1.0);
    vec3 right = normalize(cross(forward, refUp));
    vec3 up = cross(right, forward);
    vec3 ray = refract(-view, n, 1.0 / clamp(ior, 1.0, 2.5));
    vec2 samplePixel = pixel;
    if (dot(ray, ray) > 1e-6) {
        vec3 bend = ray / max(dot(ray, forward), 0.25) + view / max(dot(-view, forward), 0.25);
        vec2 offset = vec2(dot(bend, right), -dot(bend, up)) * scene.projection.xy;
        float distanceToSurface = shadow.fogDistances.z / max(gl_FragCoord.w, 1e-5);
        float effThickness = thickness > 0.001 ? min(thickness, max(bgThickness, 0.02)) : 0.015;
        offset *= size * 0.5 * effThickness / max(distanceToSurface + effThickness, 0.01);
        offset *= min(1.0, 0.06 * size.y / max(length(offset), 0.01));
        vec2 candidate = clamp(pixel + offset, vec2(0.5), size - 0.5);
        float hit = waterThickness(candidate);
        float confidence = smoothstep(0.0, 0.04, hit);
        samplePixel = mix(pixel, candidate, confidence);
    }
    vec3 source = textureLod(opaqueScene[0], samplePixel / vec2(textureSize(opaqueScene[0], 0)), 0.0).rgb;
    vec3 safeTint = clamp(attenuationColor, vec3(0.001), vec3(1.0));
    vec3 volumeAttenuation = thickness > 0.001 ? pow(safeTint, vec3(min(thickness, 4.0))) : safeTint;
    return source * volumeAttenuation;
}

// Wind waves, 5.5 m down to 12 cm. Every octave splits the water into cells about two wavelengths wide and gives each its own
// heading around the wind and its own phase; neighbouring cells interfere, which leaves the short, broken crests of a lake
// instead of long parallel fronts. xy: surface slope. z: variance of the slope the pixel is too large to resolve, which the
// caller turns into roughness.
vec3 waterDetail(vec2 p, vec2 dx, vec2 dy, vec2 wind, vec2 across, float seconds, float steepness) {
    vec2 slope = vec2(0.0);
    float unresolved = 0.0;
    float waveLength = 5.5;
    // A pixel seen at a low angle is long but narrow. Octaves stop at its narrow side and each wave fades by the pixel's extent
    // along its own heading, so ripples running across the view stay sharp.
    float narrow = min(length(dx), length(dy));
    // Turned from one octave to the next so the cells never line up.
    mat2 grid = mat2(wind, across);
    for (int i = 0; i < 9; i++) {
        // The longest waves need more fetch than a lake gives them and stay gentle.
        float strength = steepness * min(1.35, 0.28 + 0.20 * float(i));
        float kept = 0.0;
        if (narrow < waveLength * 0.45) {
            float k = 6.2831853 / waveLength;
            float omega = sqrt(9.81 * k + 7.4e-5 * k * k * k);
            float cellSize = waveLength * 1.9;
            // Groups travel at half the speed of their waves.
            vec2 local = transpose(grid) * (p - wind * (0.5 * omega / k * seconds)) / cellSize + float(i) * 17.3;
            vec2 cell = floor(local);
            vec2 f = local - cell;
            f = f * f * (3.0 - 2.0 * f);
            vec2 sum = vec2(0.0);
            float power = 0.0;
            for (int j = 0; j < 4; j++) {
                vec2 corner = vec2(float(j & 1), float(j >> 1));
                vec2 id = cell + corner;
                vec2 w2 = mix(1.0 - f, f, corner);
                float w = w2.x * w2.y;
                float turn = splatHash(id + 3.7) * 2.0 - 1.0;
                float angle = turn * (0.55 + 0.75 * abs(turn));
                vec2 heading = wind * cos(angle) + across * sin(angle);
                float phase = k * dot(heading, p) - omega * seconds + splatHash(id + 41.3) * 6.2831853;
                float resolved = 1.0 - smoothstep(0.16, 0.45, length(vec2(dot(heading, dx), dot(heading, dy))) / waveLength);
                kept += w * resolved * resolved;
                // Crests narrower than troughs.
                sum += heading * (w * resolved * cos(phase) * (1.0 + 0.45 * sin(phase)));
                power += w * w;
            }
            slope += sum * (strength / sqrt(max(power, 0.05)));
        }
        unresolved += strength * strength * 0.5 * (1.0 - kept);
        grid = grid * mat2(0.8, 0.6, -0.6, 0.8);
        waveLength *= 0.62;
    }
    return vec3(slope, unresolved);
}

// Matches WaterRippleLayout.Resolution.
const int WATER_RIPPLE_RESOLUTION = 192;

// Slope (xy) and foam (z) that bodies left on the water, read with a cubic B-spline so the cells do not show in reflections.
vec3 waterRipples(vec2 p) {
    if (waterRippleWindow.w < 0.5)
        return vec3(0.0);
    vec2 cell = (p - waterRippleWindow.xy) / waterRippleWindow.z;
    if (any(lessThan(cell, vec2(1.0))) || any(greaterThanEqual(cell, vec2(float(WATER_RIPPLE_RESOLUTION) - 2.0))))
        return vec3(0.0);
    ivec2 base = ivec2(cell);
    vec2 f = cell - vec2(base);
    vec2 g = 1.0 - f;
    vec2 weight[4] = vec2[](g * g * g / 6.0, (4.0 - 6.0 * f * f + 3.0 * f * f * f) / 6.0,
                            (4.0 - 6.0 * g * g + 3.0 * g * g * g) / 6.0, f * f * f / 6.0);
    vec2 rate[4] = vec2[](-0.5 * g * g, 1.5 * f * f - 2.0 * f, 2.0 * g - 1.5 * g * g, 0.5 * f * f);
    vec3 result = vec3(0.0);
    for (int z = 0; z < 4; z++) {
        for (int x = 0; x < 4; x++) {
            vec2 value = unpackHalf2x16(waterRippleCells[(base.y + z - 1) * WATER_RIPPLE_RESOLUTION + base.x + x - 1]);
            result += vec3(value.x * rate[x].x * weight[z].y, value.x * weight[x].x * rate[z].y, value.y * weight[x].x * weight[z].y);
        }
    }
    return vec3(result.xy / waterRippleWindow.z, result.z);
}
