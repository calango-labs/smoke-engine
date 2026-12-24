// Screen-space reflection of a smooth surface: rgb the radiance the mirror ray meets, a how far to trust it over the
// environment map. The ray marches in world metres and each point is projected into last frame's view, where the history
// holds colour and depth. A point that falls just behind the stored depth is a hit, refined by a binary search. Steps
// lengthen with distance, and the start moves with per-pixel noise that changes every frame, so temporal anti-aliasing
// smooths the banding. Rays that leave the screen, run out of length or pass behind a surface by more than its assumed
// thickness miss.
vec4 traceScreenReflection(vec3 origin, vec3 direction, float roughness) {
    int image = int(shadow.reflectionCenter.w);
    if (image < 0)
        return vec4(0.0);
    vec3 eye = shadow.reflectionEye.xyz;
    float scale = shadow.reflectionEye.w;
    vec3 forward = normalize(-eye);
    vec3 right = normalize(cross(forward, vec3(0.0, 1.0, 0.0)));
    vec3 up = cross(right, forward);
    vec2 focal = shadow.reflectionFocal.xy;
    vec2 uvScale = shadow.reflectionFocal.zw;
    vec2 size = vec2(textureSize(reflectionHistory[image], 0));
    ivec2 maxTexel = ivec2(size * uvScale) - 1;
    float noise = fract(interleavedGradientNoise(gl_FragCoord.xy) + shadow.jitter.x * 7919.0 + shadow.jitter.y * 3571.0);

    const int STEPS = 20;
    const float MAX_DISTANCE = 60.0;
    float previousT = 0.0;
    for (int i = 0; i < STEPS; i++) {
        float s = (float(i) + noise) / float(STEPS);
        float t = 0.08 + MAX_DISTANCE * s * s;
        vec3 relative = (origin + direction * t - shadow.reflectionCenter.xyz) * scale - eye;
        float depth = dot(relative, forward);
        if (depth <= 0.0)
            break;
        vec2 uv = vec2(dot(relative, right), -dot(relative, up)) * focal / depth * 0.5 + 0.5;
        if (any(lessThan(uv, vec2(0.0))) || any(greaterThan(uv, vec2(1.0))))
            break;
        float stored = texelFetch(reflectionHistory[image], min(ivec2(uv * uvScale * size), maxTexel), 0).a;
        float behind = depth - stored;
        // A surface is assumed as thick as the step that crossed it, and at least 0.3 m.
        float thickness = max(0.3, (t - previousT) * 1.5) * scale;
        if (behind > 0.0 && behind < thickness) {
            float low = previousT;
            float high = t;
            float gap = behind;
            for (int j = 0; j < 5; j++) {
                float mid = 0.5 * (low + high);
                vec3 r = (origin + direction * mid - shadow.reflectionCenter.xyz) * scale - eye;
                float d = dot(r, forward);
                vec2 u = vec2(dot(r, right), -dot(r, up)) * focal / max(d, 1e-4) * 0.5 + 0.5;
                float st = texelFetch(reflectionHistory[image], clamp(ivec2(u * uvScale * size), ivec2(0), maxTexel), 0).a;
                if (d > st) {
                    high = mid;
                    uv = u;
                    gap = d - st;
                } else {
                    low = mid;
                }
            }
            // A ray that passed behind something thin, a grass blade or a post, lands far behind its front face even after
            // the refinement: it keeps marching instead of picking up the blade as a speckle.
            float tolerance = max(0.12, 0.04 * high) * scale;
            if (gap > tolerance) {
                previousT = t;
                continue;
            }
            vec3 color = min(textureLod(reflectionHistory[image], uv * uvScale, 0.0).rgb, vec3(32.0));
            vec2 edge = min(uv, 1.0 - uv);
            float confidence = smoothstep(0.0, 0.08, min(edge.x, edge.y))
                * (1.0 - smoothstep(0.7 * MAX_DISTANCE, MAX_DISTANCE, high))
                * (1.0 - smoothstep(0.15, 0.35, roughness));
            return vec4(color, confidence);
        }
        previousT = t;
    }
    return vec4(0.0);
}
