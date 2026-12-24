vec3 sampleTangentNormal(vec2 uv, float normalScale, bool useBindless, uint normalTexIdx) {
    vec4 sampleVal = useBindless
        ? texture(bindlessTextures[nonuniformEXT(normalTexIdx)], uv)
        : texture(normalTexture, uv);
    vec2 xy = (sampleVal.xy * 2.0 - 1.0) * normalScale;
    float z = sqrt(max(1.0 - dot(xy, xy), 0.0));
    return normalize(vec3(xy, z));
}

vec3 perturbNormal(vec3 position, vec3 normal, vec2 uv, vec4 tangentAttr, vec3 tNormal);

// Octahedral impostor views (the same maths as applyImpostor in viewport.vert).
vec3 impostorFrameNormal(vec2 cell, float views) {
    vec2 e = cell / (views - 1.0) * 2.0 - 1.0;
    vec2 h = vec2(e.x + e.y, e.x - e.y) * 0.5;
    return normalize(vec3(h.x, max(1.0 - abs(h.x) - abs(h.y), 0.0), h.y));
}

vec3 impostorFrameTangent(vec3 normal) {
    return abs(normal.y) > 0.999 ? vec3(1.0, 0.0, 0.0) : normalize(cross(vec3(0.0, 1.0, 0.0), normal));
}

vec3 impostorWeights() {
    return vec3(impostorCellCWeights.zw, max(1.0 - impostorCellCWeights.z - impostorCellCWeights.w, 0.0));
}

vec4 sampleMaterialSlot(bool useBindless, uint index, int slot, vec2 uv) {
    if (useBindless)
        return texture(bindlessTextures[nonuniformEXT(index)], uv);
    if (slot == 0)
        return texture(baseColorTexture, uv);
    if (slot == 1)
        return texture(normalTexture, uv);
    if (slot == 2)
        return texture(metallicRoughnessTexture, uv);
    return texture(occlusionTexture, uv);
}

// Alpha to coverage for an impostor's bark, the same in viewport.depth.mask.frag: alpha picks how many of four samples
// are covered, rounded by noise fixed to the pixel, and the run starts at a sample of its own per pixel. The pattern
// repeats every four bits, so 8x MSAA reads it the same; without MSAA the one sample is covered alpha of the time.
int impostorBarkCoverage(float alpha) {
    float noise = interleavedGradientNoise(gl_FragCoord.xy);
    int count = clamp(int(alpha * 4.0 + noise), 0, 4);
    int start = int(fract(noise * 7.31) * 4.0);
    int run = (15 >> (4 - count)) << start;
    return int(uint((run | (run >> 4)) & 15) * 0x11111111u);
}

// Keeps a view's coordinate inside its own atlas cell (the quad's margin runs past it).
vec2 impostorCellUv(vec2 uv, vec2 cell) {
    float views = impostorEyeViews.w;
    return clamp(uv, (cell + 0.002) / views, (cell + 0.998) / views);
}

// One material texture blended across the three views around the camera.
vec4 sampleImpostor(bool useBindless, uint index, int slot) {
    vec3 w = impostorWeights();
    return sampleMaterialSlot(useBindless, index, slot, impostorCellUv(texCoord, impostorCellsAB.xy)) * w.x
        + sampleMaterialSlot(useBindless, index, slot, impostorCellUv(impostorUvBC.xy, impostorCellsAB.zw)) * w.y
        + sampleMaterialSlot(useBindless, index, slot, impostorCellUv(impostorUvBC.zw, impostorCellCWeights.xy)) * w.z;
}

// Each view's normal is in that view's basis; they blend in object space and return in the camera-facing quad's basis.
vec3 impostorTangentNormal(bool useBindless, uint index) {
    vec3 w = impostorWeights();
    float views = impostorEyeViews.w;
    vec2 cells[3] = vec2[3](impostorCellsAB.xy, impostorCellsAB.zw, impostorCellCWeights.xy);
    vec2 uvs[3] = vec2[3](impostorCellUv(texCoord, cells[0]), impostorCellUv(impostorUvBC.xy, cells[1]),
        impostorCellUv(impostorUvBC.zw, cells[2]));
    vec3 objectNormal = vec3(0.0);
    for (int i = 0; i < 3; i++) {
        vec2 xy = sampleMaterialSlot(useBindless, index, 1, uvs[i]).xy * 2.0 - 1.0;
        vec3 tn = vec3(xy, sqrt(max(1.0 - dot(xy, xy), 0.0)));
        vec3 n = impostorFrameNormal(cells[i], views);
        vec3 t = impostorFrameTangent(n);
        objectNormal += (t * tn.x + cross(n, t) * tn.y + n * tn.z) * w[i];
    }
    vec3 nb = normalize(impostorEyeViews.xyz);
    vec3 tb = impostorFrameTangent(nb);
    return normalize(vec3(dot(objectNormal, tb), dot(objectNormal, cross(nb, tb)), dot(objectNormal, nb)));
}

vec3 applyNormalMap(vec3 position, vec3 normal, vec2 uv, vec4 tangentAttr, float normalScale, bool useBindless, uint normalTexIdx) {
    return perturbNormal(position, normal, uv, tangentAttr, sampleTangentNormal(uv, normalScale, useBindless, normalTexIdx));
}
