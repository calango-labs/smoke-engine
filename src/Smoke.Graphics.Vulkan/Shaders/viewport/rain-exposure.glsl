// Resolves the power-of-two occlusion map resolution from the active uniform window extent and cell size.
int rainCoverResolution() {
    float cell = shadow.surfaceWetness.z;
    if (cell <= 0.0)
        return 1;
    return max(int(round(shadow.rainOcclusion.z / cell)), 1);
}

// Height of the highest static surface over a world cell of the rain occlusion map.
float rainCoverHeight(ivec2 cell, int res) {
    int mask = res - 1;
    return rainOcclusionHeights[(cell.y & mask) * res + (cell.x & mask)];
}

// Ground and roofs get a wider margin because drawn surfaces can sit below collision on a slope; walls and ceilings get a
// narrower margin so the top of a wall under a roof does not leak as open sky.
float coverLevel(float y, float up) {
    return y + mix(0.2, 0.6, smoothstep(0.35, 0.65, up));
}

// Bilinear share of the four cells around a fractional cell coordinate that sit at or below level. Unmeasured cells count as open.
float skyOpenAt(vec2 cellPosition, float level, int res) {
    vec2 p = cellPosition - 0.5;
    ivec2 base = ivec2(floor(p));
    vec2 f = p - vec2(base);
    vec4 open;
    for (int i = 0; i < 4; i++) {
        float height = rainCoverHeight(base + ivec2(i & 1, i >> 1), res);
        open[i] = (height > 1e29 || level >= height) ? 1.0 : 0.0;
    }
    return mix(mix(open.x, open.y, f.x), mix(open.z, open.w, f.x), f.y);
}

// Share of the sky's light that reaches a surface: 1 in the open. Under cover it falls to CoveredSkyLight, and rises again
// near open ground at the surface's height, such as a doorway, a window to the yard or the edge of a porch. Only covered
// surfaces pay for the two rings; the inner ring uses bilinear sampling while the outer ring uses single nearest taps.
float skyVisibility(vec3 worldPos, float up) {
    float cell = shadow.surfaceWetness.z;
    float covered = shadow.surfaceWetness.w;
    if (cell <= 0.0 || covered >= 1.0)
        return 1.0;
    float mapExtent = shadow.rainOcclusion.z;
    vec2 local = worldPos.xz - shadow.rainOcclusion.xy;
    float margin = min(4.0, mapExtent * 0.08);
    if (any(lessThan(local, vec2(margin))) || any(greaterThan(local, vec2(mapExtent - margin))))
        return 1.0;
    // Fade dimming out smoothly near the window border so no edge slides across buildings as the camera moves.
    float fadeEnd = min(24.0, mapExtent * 0.25);
    vec2 inside = min(local, mapExtent - local);
    float known = smoothstep(margin, fadeEnd, min(inside.x, inside.y));
    int res = rainCoverResolution();
    vec2 here = worldPos.xz / cell;
    float level = coverLevel(worldPos.y, up);
    float overhead = skyOpenAt(here, level, res);
    if (overhead >= 1.0)
        return 1.0;
    float open = 0.0;
    float innerReach = 1.5 / cell;
    float outerReach = 3.2 / cell;
    for (int i = 0; i < 8; i++) {
        float innerAngle = 0.785398 * (float(i) + 0.5);
        open += skyOpenAt(here + vec2(cos(innerAngle), sin(innerAngle)) * innerReach, level, res) * 1.5;

        float outerAngle = 0.785398 * float(i);
        ivec2 outerCell = ivec2(floor(here + vec2(cos(outerAngle), sin(outerAngle)) * outerReach));
        float outerHeight = rainCoverHeight(outerCell, res);
        open += ((outerHeight > 1e29 || level >= outerHeight) ? 1.0 : 0.0) * 0.5;
    }
    // The inner ring weighs three times the outer; all sixteen open adds up to 16.
    return mix(1.0, mix(mix(covered, 1.0, clamp(open / 16.0, 0.0, 1.0)), 1.0, overhead), known);
}

// 1 where rain reaches a surface, 0 under cover. Unmeasured cells (> 1e29) count as covered so nothing wets before it is known.
// Fades smoothly to 1 at the window border to avoid a hard transition on distant roofs.
float rainExposure(vec3 worldPos, float up) {
    float cell = shadow.surfaceWetness.z;
    if (cell <= 0.0)
        return 1.0;
    float mapExtent = shadow.rainOcclusion.z;
    vec2 local = worldPos.xz - shadow.rainOcclusion.xy;
    if (any(lessThan(local, vec2(cell))) || any(greaterThan(local, vec2(mapExtent - cell))))
        return 1.0;
    int res = rainCoverResolution();
    float level = coverLevel(worldPos.y, up);
    vec2 p = worldPos.xz / cell - 0.5;
    ivec2 base = ivec2(floor(p));
    vec2 f = p - vec2(base);
    vec4 open;
    for (int i = 0; i < 4; i++) {
        float height = rainCoverHeight(base + ivec2(i & 1, i >> 1), res);
        open[i] = (height <= 1e29 && level >= height) ? 1.0 : 0.0;
    }
    float exposure = mix(mix(open.x, open.y, f.x), mix(open.z, open.w, f.x), f.y);
    float fadeEnd = min(8.0, mapExtent * 0.125);
    vec2 inside = min(local, mapExtent - local);
    float known = smoothstep(cell, fadeEnd, min(inside.x, inside.y));
    return mix(1.0, exposure, known);
}

// Precision-safe hash (Dave Hoskins) avoiding sine banding at large world coordinates.
float rainHash12(vec2 p) {
    vec3 p3 = fract(vec3(p.xyx) * 0.1031);
    p3 += dot(p3, p3.yzx + 33.33);
    return fract((p3.x + p3.y) * p3.z);
}

// Horizontal tilt of a puddle's surface from the rings of falling drops: each 0.4 m cell takes a drop at a random point and
// time, whose ring spreads to 0.18 m and fades. Two layers offset by half a cell overlap the rings. Scales with the rain.
vec2 rainRipples(vec2 position, float time) {
    float rain = shadow.rainOcclusion.w;
    if (rain <= 0.0)
        return vec2(0.0);
    vec2 tilt = vec2(0.0);
    for (int layer = 0; layer < 2; layer++) {
        vec2 p = position / 0.4 + float(layer) * 0.5;
        vec2 id = floor(p);
        float h = rainHash12(id + vec2(float(layer) * 17.0, float(layer) * 31.0));
        vec2 toDrop = fract(p) - 0.5 - (vec2(fract(h * 13.7), fract(h * 7.3)) - 0.5) * 0.5;
        float age = fract(time * 1.3 + h);
        float radius = age * 0.45;
        float r = length(toDrop);
        float wave = sin((r - radius) * 70.0) * exp(-pow((r - radius) * 14.0, 2.0)) * (1.0 - age);
        tilt += toDrop / max(r, 1e-3) * wave;
    }
    return tilt * 0.18 * rain;
}
