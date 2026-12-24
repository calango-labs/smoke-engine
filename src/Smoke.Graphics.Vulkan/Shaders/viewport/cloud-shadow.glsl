// Shadow of a drifting cloud layer on the ground: the world position is carried along the sun direction up to the cloud
// altitude and the layer's noise is read there, so shadows lengthen and slide with the sun and the wind. Returns the factor
// applied to the direct sun (1 in the open, down to 1 - strength under a cloud).
float cloudShadowFactor(vec3 worldPos) {
    float strength = shadow.cloudShadow.x;
    float coverage = shadow.cloudShadow.w;
    if (shadow.cloudShadowMap.z <= 0.0 && (strength <= 0.0 || coverage <= 0.01))
        return 1.0;
    vec3 sunDir = normalize(shadow.lightDirection.xyz);
    vec3 p = worldPos / max(scene.modelScale, 1e-4) + vec3(scene.modelCenterX, scene.modelCenterY, scene.modelCenterZ);
    if (shadow.cloudShadowMap.z > 0.0) {
        // Volumetric clouds: follow the sun ray to the floor of the layer, where the map stores what is left of it.
        vec2 entry = p.xz + sunDir.xz * (shadow.cloudShadowMap.w - p.y) / max(sunDir.y, 0.05);
        vec2 uv = (entry - shadow.cloudShadowMap.xy) * shadow.cloudShadowMap.z + 0.5;
        float edge = min(min(uv.x, uv.y), min(1.0 - uv.x, 1.0 - uv.y));
        float light = mix(1.0, textureLod(cloudShadowTexture, uv, 0.0).r, smoothstep(0.0, 0.05, edge));
        return 1.0 - strength * (1.0 - light);
    }
    const float cloudAltitude = 1800.0;
    // A low sun would throw the lookup kilometres away; clamp the slant so the pattern stays coherent.
    float travel = max(cloudAltitude - p.y, 0.0) / max(sunDir.y, 0.15);
    vec2 field = p.xz + sunDir.xz * travel - shadow.cloudShadow.yz;
    float n = cloudField(field, shadow.wind.z);
    // The same threshold and soft ramp as the sky's clouds, so a shadow lies under the cloud that casts it and its edge is as
    // soft as the cloud's: a hard edge on a slope shows up as stripes.
    float threshold = cloudThreshold(coverage) + 0.02;
    float density = smoothstep(threshold - 0.05, threshold + 0.25, n);
    return 1.0 - strength * density;
}
