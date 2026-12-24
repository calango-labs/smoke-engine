// Matches RainOcclusionLayout.Resolution.
const int RAIN_COVER_RESOLUTION = 128;

// Height of the highest static surface over a world cell of the rain occlusion map.
float rainCoverHeight(ivec2 cell) {
    return rainOcclusionHeights[(cell.y & (RAIN_COVER_RESOLUTION - 1)) * RAIN_COVER_RESOLUTION + (cell.x & (RAIN_COVER_RESOLUTION - 1))];
}

// Share of the sky's light that reaches a surface: 1 in the open. Under cover it falls to CoveredSkyLight, and rises again
// near open ground at the surface's height, such as a doorway, a window to the yard or the edge of a porch: two rings of
// eight cells 1.5 m and 3 m away count how much of the surroundings is open. Cells not measured yet count as open here.
float skyVisibility(vec3 worldPos) {
    float cell = shadow.surfaceWetness.z;
    float covered = shadow.surfaceWetness.w;
    if (cell <= 0.0 || covered >= 1.0)
        return 1.0;
    vec2 local = worldPos.xz - shadow.rainOcclusion.xy;
    if (any(lessThan(local, vec2(4.0))) || any(greaterThan(local, vec2(shadow.rainOcclusion.z - 4.0))))
        return 1.0;
    ivec2 here = ivec2(floor(worldPos.xz / cell));
    float height = rainCoverHeight(here);
    if (height > 1e29 || worldPos.y >= height - 0.6)
        return 1.0;
    float open = 0.0;
    for (int ring = 1; ring <= 2; ring++) {
        float reach = 1.5 * float(ring) / cell;
        for (int i = 0; i < 8; i++) {
            float angle = 0.785398 * (float(i) + 0.5 * float(ring));
            float around = rainCoverHeight(here + ivec2(round(vec2(cos(angle), sin(angle)) * reach)));
            open += (around > 1e29 || worldPos.y >= around - 0.6) ? (ring == 1 ? 1.5 : 0.5) : 0.0;
        }
    }
    // The inner ring weighs three times the outer; all sixteen open adds up to 16.
    return mix(covered, 1.0, clamp(open / 16.0, 0.0, 1.0));
}

// 1 where rain reaches a surface, 0 under cover. The rain occlusion map holds the height of the highest static surface over
// each cell; a surface at or above it is open to the sky. Each of the four nearest cells decides on its own and the answers
// blend, so the dry patch under a roof edge fades over a cell instead of following blocks of it.
float rainExposure(vec3 worldPos) {
    float cell = shadow.surfaceWetness.z;
    if (cell <= 0.0)
        return 1.0;
    vec2 local = worldPos.xz - shadow.rainOcclusion.xy;
    if (any(lessThan(local, vec2(cell))) || any(greaterThan(local, vec2(shadow.rainOcclusion.z - cell))))
        return 1.0;
    vec2 p = worldPos.xz / cell - 0.5;
    ivec2 base = ivec2(floor(p));
    vec2 f = p - vec2(base);
    vec4 open;
    for (int i = 0; i < 4; i++) {
        float height = rainCoverHeight(base + ivec2(i & 1, i >> 1));
        // The collision and the drawn surface differ a little, and a sloped cell is measured at its centre.
        open[i] = step(height - 0.6, worldPos.y);
    }
    return mix(mix(open.x, open.y, f.x), mix(open.z, open.w, f.x), f.y);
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
        float h = fract(sin(dot(id, vec2(127.1, 311.7)) + float(layer) * 17.0) * 43758.5453);
        vec2 toDrop = fract(p) - 0.5 - (vec2(fract(h * 13.7), fract(h * 7.3)) - 0.5) * 0.5;
        float age = fract(time * 1.3 + h);
        float radius = age * 0.45;
        float r = length(toDrop);
        float wave = sin((r - radius) * 70.0) * exp(-pow((r - radius) * 14.0, 2.0)) * (1.0 - age);
        tilt += toDrop / max(r, 1e-3) * wave;
    }
    return tilt * 0.18 * rain;
}
