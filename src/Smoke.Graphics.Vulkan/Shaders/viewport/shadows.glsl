float interleavedGradientNoise(vec2 screenPos) {
    vec3 magic = vec3(0.06711056, 0.00583715, 52.9829189);
    return fract(magic.z * fract(dot(screenPos, magic.xy)));
}

// Rotated Poisson PCF, 12 taps on the nearest cascade and 4 on the others, widened by the distance to the casters.
float sampleCascade(int cascade, vec3 position, vec3 normal, float lightCosine) {
    const vec2 poisson12[12] = vec2[12](
        vec2(-0.326212, -0.405810),
        vec2(-0.840144, -0.073580),
        vec2(-0.695914,  0.457137),
        vec2(-0.203345,  0.620716),
        vec2( 0.962340, -0.194983),
        vec2( 0.473434, -0.480026),
        vec2( 0.519456,  0.767022),
        vec2( 0.185461, -0.893124),
        vec2( 0.507431,  0.064425),
        vec2( 0.896420,  0.412458),
        vec2(-0.321940, -0.932615),
        vec2(-0.791559, -0.597710)
    );
    const vec2 poisson4[4] = vec2[4](
        vec2(-0.613392,  0.617481),
        vec2( 0.751946,  0.453352),
        vec2( 0.170019, -0.788524),
        vec2(-0.695914, -0.357137)
    );
    // Normal offset: move the lookup off the surface by up to the configured texels, most at grazing light.
    float offset = shadow.texelSizes[cascade] * shadow.parameters.z * (1.0 - lightCosine);
    vec4 projected = shadow.sceneToShadow[cascade] * vec4(position + normal * offset, 1.0);
    vec3 coordinate = vec3(projected.xy * 0.5 + 0.5, projected.z);
    // Receivers outside the light volume are lit; the fit covers the visible scene up to the shadow distance.
    if (coordinate.z >= 1.0 || any(lessThan(coordinate.xy, vec2(0.0))) || any(greaterThan(coordinate.xy, vec2(1.0))))
        return 1.0;
    float layer = float(cascade);
    // The jitter changes every frame under TAA, so the rotation does too and TAA averages the taps of a wide penumbra; without
    // TAA it is zero and the pattern holds still.
    float angle = interleavedGradientNoise(gl_FragCoord.xy + shadow.jitter.xy * 4096.0) * 6.28318530718;
    float s = sin(angle);
    float c = cos(angle);
    float radius = shadow.parameters.w * 1.25;
    if (shadow.parameters.y > 0.0) {
        // Contact-hardening penumbra (PCSS): find the mean depth of the casters around the receiver, then widen the filter by
        // the distance to them times the tangent of the light's angular radius. The shadow projection is orthographic, so a
        // row of the matrix gives its depth and texels per scene unit.
        mat4 toShadow = shadow.sceneToShadow[cascade];
        float depthPerScene = length(vec3(toShadow[0][2], toShadow[1][2], toShadow[2][2]));
        float uvPerScene = shadow.parameters.w / shadow.texelSizes[cascade];
        // At most 0.6 m wide, and 16 texels, so a far cascade does not spread its taps into blotches.
        float widest = min(0.6 / max(shadow.fogDistances.z, 1e-4) * uvPerScene, shadow.parameters.w * 16.0);
        float search = max(widest, radius);
        // Five gathers read 20 texels: the 2x2 under the receiver and four quads across the search disc.
        vec4 depths = textureGather(shadowDepth, vec3(coordinate.xy, layer), 0);
        vec4 blocked = vec4(lessThan(depths, vec4(coordinate.z)));
        float blockers = dot(blocked, vec4(1.0));
        float blockerDepth = dot(blocked, depths);
        for (int i = 0; i < 4; i++) {
            vec2 rotated = vec2(poisson4[i].x * s - poisson4[i].y * c, poisson4[i].x * c + poisson4[i].y * s);
            depths = textureGather(shadowDepth, vec3(coordinate.xy + rotated * search, layer), 0);
            blocked = vec4(lessThan(depths, vec4(coordinate.z)));
            blockers += dot(blocked, vec4(1.0));
            blockerDepth += dot(blocked, depths);
        }
        // Nothing casts within the widest penumbra: the receiver is lit, and the filter is skipped. Most of a sunlit frame
        // ends here, which pays for the search.
        if (blockers == 0.0)
            return 1.0;
        float gap = (coordinate.z - blockerDepth / blockers) / max(depthPerScene, 1e-8);
        radius = clamp(gap * shadow.parameters.y * uvPerScene, radius, max(widest, radius));
    }
    float lit = 0.0;
    if (cascade == 0) {
        for (int i = 0; i < 12; i++) {
            vec2 rotated = vec2(poisson12[i].x * c - poisson12[i].y * s,
                                poisson12[i].x * s + poisson12[i].y * c);
            lit += texture(shadowMap, vec4(coordinate.xy + rotated * radius, layer, coordinate.z));
        }
        return lit * (1.0 / 12.0);
    }
    for (int i = 0; i < 4; i++) {
        vec2 rotated = vec2(poisson4[i].x * c - poisson4[i].y * s,
                            poisson4[i].x * s + poisson4[i].y * c);
        lit += texture(shadowMap, vec4(coordinate.xy + rotated * radius, layer, coordinate.z));
    }
    return lit * 0.25;
}

float sampleShadow(vec3 position, vec3 normal, float lightCosine) {
    int cascadeCount = int(shadow.parameters.x + 0.5);
    if (cascadeCount <= 0 || lightCosine <= 0.0)
        return 1.0;
    vec3 eye = vec3(scene.eyeX, scene.eyeY, scene.eyeZ);
    float viewDepth = dot(position - eye, normalize(-eye));
    if (viewDepth > shadow.splitDepths[cascadeCount - 1])
        return 1.0;
    int cascade = cascadeCount - 1;
    for (int index = 0; index < cascadeCount; index++) {
        if (viewDepth <= shadow.splitDepths[index]) {
            cascade = index;
            break;
        }
    }
    float lit = sampleCascade(cascade, position, normal, lightCosine);
    if (cascade + 1 < cascadeCount) {
        float prevSplit = cascade == 0 ? 0.0 : shadow.splitDepths[cascade - 1];
        float splitEnd = shadow.splitDepths[cascade];
        float blendWidth = max((splitEnd - prevSplit) * 0.12, 0.35);
        if (viewDepth > splitEnd - blendWidth) {
            float blendFactor = smoothstep(splitEnd - blendWidth, splitEnd, viewDepth);
            float nextLit = sampleCascade(cascade + 1, position, normal, lightCosine);
            lit = mix(lit, nextLit, blendFactor);
        }
    }
    return lit;
}

float sampleSpotShadow(int layer, vec3 position, vec3 normal) {
    vec4 projected = shadow.sceneToShadow[layer] * vec4(position + normal * 0.03, 1.0);
    if (projected.w <= 1e-4)
        return 1.0;
    vec3 ndc = projected.xyz / projected.w;
    vec3 coord = vec3(ndc.xy * 0.5 + 0.5, ndc.z);
    if (coord.z <= 0.0 || coord.z >= 1.0 || any(lessThan(coord.xy, vec2(0.0))) || any(greaterThan(coord.xy, vec2(1.0))))
        return 1.0;
    const vec2 poisson4[4] = vec2[4](
        vec2(-0.613392,  0.617481),
        vec2( 0.751946,  0.453352),
        vec2( 0.170019, -0.788524),
        vec2(-0.695914, -0.357137)
    );
    float radius = shadow.parameters.w * 1.35;
    float angle = interleavedGradientNoise(gl_FragCoord.xy) * 6.28318530718;
    float s = sin(angle);
    float c = cos(angle);
    float lit = 0.0;
    for (int i = 0; i < 4; i++) {
        vec2 rotated = vec2(poisson4[i].x * c - poisson4[i].y * s,
                            poisson4[i].x * s + poisson4[i].y * c);
        lit += texture(shadowMap, vec4(coord.xy + rotated * radius, float(layer), coord.z));
    }
    return lit * 0.25;
}

float sampleLocalSpotShadow(int slot, vec3 position, vec3 normal) {
    vec4 projected = localLightData.spotShadowMatrices[slot] * vec4(position + normal * 0.03, 1.0);
    if (projected.w <= 1e-4)
        return 1.0;
    vec3 ndc = projected.xyz / projected.w;
    vec2 tileUv = ndc.xy * 0.5 + 0.5;
    float depth = ndc.z;
    if (depth <= 0.0 || depth >= 1.0 || any(lessThan(tileUv, vec2(0.0))) || any(greaterThan(tileUv, vec2(1.0))))
        return 1.0;
    vec4 rect = localLightData.spotShadowAtlasRects[slot];
    vec2 margin = vec2(1.5 / 2048.0);
    vec2 uvMin = rect.xy + margin;
    vec2 uvMax = rect.xy + rect.zw - margin;
    vec2 centerUv = clamp(rect.xy + tileUv * rect.zw, uvMin, uvMax);
    const vec2 poisson4[4] = vec2[4](
        vec2(-0.613392,  0.617481),
        vec2( 0.751946,  0.453352),
        vec2( 0.170019, -0.788524),
        vec2(-0.695914, -0.357137)
    );
    float radius = 1.35 / 2048.0;
    float angle = interleavedGradientNoise(gl_FragCoord.xy) * 6.28318530718;
    float s = sin(angle);
    float c = cos(angle);
    float lit = 0.0;
    for (int i = 0; i < 4; i++) {
        vec2 rotated = vec2(poisson4[i].x * c - poisson4[i].y * s,
                            poisson4[i].x * s + poisson4[i].y * c);
        vec2 sampleUv = clamp(centerUv + rotated * radius, uvMin, uvMax);
        lit += texture(localShadowAtlas, vec3(sampleUv, depth));
    }
    return lit * 0.25;
}
