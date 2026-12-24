// Sine-free 2D hash gradient for fast ground cloud shadows (avoids 32+ sin() calls per lit pixel).
vec2 cloudGradient(vec2 cell) {
    vec3 p3 = fract(vec3(cell.xyx) * vec3(0.1031, 0.1030, 0.0973));
    p3 += dot(p3, p3.yzx + 33.33);
    return -1.0 + 2.0 * fract((p3.xx + p3.yz) * p3.zy);
}

float cloudGradientNoise(vec2 p) {
    vec2 i = floor(p);
    vec2 f = fract(p);
    vec2 u = f * f * (3.0 - 2.0 * f);
    return mix(mix(dot(cloudGradient(i), f), dot(cloudGradient(i + vec2(1.0, 0.0)), f - vec2(1.0, 0.0)), u.x),
               mix(dot(cloudGradient(i + vec2(0.0, 1.0)), f - vec2(0.0, 1.0)), dot(cloudGradient(i + vec2(1.0, 1.0)), f - vec2(1.0, 1.0)), u.x),
               u.y);
}

// 0..1 with a mean of about 0.5; soft ground shadow approximation using 2 octaves + large/mid macro masks.
float cloudField(vec2 plane, float time) {
    float phase = time * (6.28318530718 / 240.0);
    vec2 cs1 = vec2(cos(phase), sin(phase));
    vec2 p = plane / 1150.0;
    const mat2 turn = mat2(0.8, -0.6, 0.6, 0.8);
    float n = 0.5 * cloudGradientNoise(p + cs1 * 0.22);
    p = turn * p * 2.03 + vec2(17.1, 3.7);
    vec2 cs2 = vec2(cos(phase * 2.0 + 3.4), sin(phase * 2.0 + 3.4));
    n += 0.25 * cloudGradientNoise(p + cs2 * 0.32);
    float big = cloudGradientNoise(plane / 5200.0 + vec2(9.1, 2.7) + cs1 * 0.12);
    float mid = cloudGradientNoise(plane / 2300.0 + vec2(3.3, 6.1));
    return clamp(n * 1.15 + 0.5 + big * 0.55 + mid * 0.18, 0.0, 1.0);
}

float cloudThreshold(float coverage) {
    return mix(0.72, 0.34, coverage);
}
