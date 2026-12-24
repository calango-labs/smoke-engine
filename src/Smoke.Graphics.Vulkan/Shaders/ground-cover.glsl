// Shared by the terrain splat and the grass placement, so bare soil shows exactly where the blades stop.
// GroundOpenings in Smoke.Graphics.Abstractions mirrors groundBareness for gameplay queries: change both together.

// Hash without sine (Hoskins): fract(sin(x) * big) loses precision on the GPU for the large lattice coordinates of a 5 km
// world (sin of arguments in the hundreds of thousands), and the noise built on it came out in flat, hard-edged blocks.
float splatHash(vec2 p) {
    vec3 p3 = fract(vec3(p.xyx) * 0.1031);
    p3 += dot(p3, p3.yzx + 33.33);
    return fract((p3.x + p3.y) * p3.z);
}

float splatValueNoise(vec2 p) {
    vec2 i = floor(p);
    vec2 f = fract(p);
    f = f * f * (3.0 - 2.0 * f);
    return mix(mix(splatHash(i), splatHash(i + vec2(1.0, 0.0)), f.x),
               mix(splatHash(i + vec2(0.0, 1.0)), splatHash(i + vec2(1.0, 1.0)), f.x), f.y);
}

// 0 where the grass closes over the ground, 1 in the openings where thin soil shows. share is roughly the part of the field
// that is open: broad clearings, broken up by gaps of a few metres and a ragged edge.
float groundBareness(vec2 worldXZ, float share) {
    if (share <= 0.0)
        return 0.0;
    vec2 turned = vec2(worldXZ.x * 0.8 - worldXZ.y * 0.6, worldXZ.x * 0.6 + worldXZ.y * 0.8);
    float n = splatValueNoise(worldXZ / 23.0 + vec2(5.3, 17.9)) * 0.46
            + splatValueNoise(turned / 6.7 + vec2(31.7, 2.1)) * 0.34
            + splatValueNoise(turned / 1.6 + vec2(8.4, 44.6)) * 0.20;
    float edge = mix(0.78, 0.22, share);
    return smoothstep(edge - 0.12, edge + 0.14, n);
}
