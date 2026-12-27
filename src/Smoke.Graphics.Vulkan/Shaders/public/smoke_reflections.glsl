// Screen-space reflections against the temporal anti-aliasing history, shared by the scene shader and custom surfaces.
// The including shader declares the scene uniforms as `shadow` and the history images as `reflectionHistory`.

#ifndef SMOKE_REFLECTIONS_GLSL
#define SMOKE_REFLECTIONS_GLSL

float smokeReflectionNoise(vec2 pixel) {
    float gradient = fract(52.9829189 * fract(dot(pixel, vec2(0.06711056, 0.00583715))));
    return fract(gradient + shadow.jitter.x * 7919.0 + shadow.jitter.y * 3571.0);
}

// rgb the radiance the mirror ray meets, a how far to trust it over the environment map. The ray marches in world metres and
// each point is projected into last frame's view, where the history holds colour and depth. A point that falls just behind the
// stored depth is a hit, refined by a binary search. Steps lengthen with distance, and the start moves with per-pixel noise that
// changes every frame, so temporal anti-aliasing smooths the banding. Rougher surfaces spread their rays the same way. Rays
// that leave the screen, run out of length or pass behind a surface by more than its assumed thickness miss. A ray that meets
// nothing on its way to visible sky returns that sky, which holds the clouds the environment map does not have.
vec4 smokeTraceReflection(vec3 origin, vec3 direction, float roughness, float maxDistance) {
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
    float noise = smokeReflectionNoise(gl_FragCoord.xy);
    float trust = 1.0 - smoothstep(0.30, 0.50, roughness);

    float alpha = roughness * roughness;
    if (alpha > 0.01) {
        float turn = smokeReflectionNoise(gl_FragCoord.yx + 47.0) * 6.2831853;
        float spread = alpha * 0.45 * sqrt(noise);
        vec3 side = normalize(cross(direction, abs(direction.y) < 0.9 ? vec3(0.0, 1.0, 0.0) : vec3(1.0, 0.0, 0.0)));
        vec3 bent = normalize(direction + (side * cos(turn) + cross(side, direction) * sin(turn)) * spread);
        // Never below the surface it left.
        direction = bent.y * direction.y > 0.0 ? bent : direction;
    }

    bool far = maxDistance > 100.0;
    int steps = far ? 32 : 20;
    float previousT = 0.0;
    for (int i = 0; i < steps; i++) {
        float s = (float(i) + noise) / float(steps);
        float t = 0.08 + maxDistance * s * s * (far ? s : 1.0);
        vec3 relative = (origin + direction * t - shadow.reflectionCenter.xyz) * scale - eye;
        float depth = dot(relative, forward);
        if (depth <= 0.0)
            break;
        vec2 uv = vec2(dot(relative, right), -dot(relative, up)) * focal / depth * 0.5 + 0.5;
        // A lake mirrors distant hills up to the side of the screen: rays that waves push just past it repeat the last column.
        if (far && abs(uv.x - 0.5) < 0.6)
            uv.x = clamp(uv.x, 0.001, 0.999);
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
            uv.x = clamp(uv.x, 0.0, 1.0);
            vec2 edge = min(uv, 1.0 - uv);
            if (far)
                edge.x = 1.0;
            float confidence = smoothstep(0.0, 0.08, min(edge.x, edge.y))
                * (1.0 - smoothstep(0.7 * maxDistance, maxDistance, high));
            return vec4(color, confidence * trust);
        }
        previousT = t;
    }

    float ahead = dot(direction, forward);
    if (ahead <= 0.02)
        return vec4(0.0);
    vec2 skyUv = vec2(dot(direction, right), -dot(direction, up)) * focal / ahead * 0.5 + 0.5;
    if (far && abs(skyUv.x - 0.5) < 0.6)
        skyUv.x = clamp(skyUv.x, 0.001, 0.999);
    if (any(lessThan(skyUv, vec2(0.0))) || any(greaterThan(skyUv, vec2(1.0))))
        return vec4(0.0);
    if (texelFetch(reflectionHistory[image], min(ivec2(skyUv * uvScale * size), maxTexel), 0).a < 59999.0)
        return vec4(0.0);
    vec2 skyEdge = min(skyUv, 1.0 - skyUv);
    if (far)
        skyEdge.x = 1.0;
    return vec4(min(textureLod(reflectionHistory[image], skyUv * uvScale, 0.0).rgb, vec3(32.0)),
        smoothstep(0.0, 0.15, min(skyEdge.x, skyEdge.y)) * trust);
}

#endif
