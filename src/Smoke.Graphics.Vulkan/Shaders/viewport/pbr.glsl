// Unified Cook-Torrance GGX microfacet BRDF terms and split-sum IBL reflection sampling.
float distributionGgx(float nDotH, float roughness) {
    float alpha = roughness * roughness;
    float alpha2 = alpha * alpha;
    float denom = nDotH * nDotH * (alpha2 - 1.0) + 1.0;
    return alpha2 / max(3.14159265 * denom * denom, 1e-6);
}

float geometrySmithGgx(float nDotV, float nDotL, float roughness) {
    float k = (roughness + 1.0) * (roughness + 1.0) * 0.125;
    float g1V = nDotV / (nDotV * (1.0 - k) + k);
    float g1L = nDotL / (nDotL * (1.0 - k) + k);
    return g1V * g1L;
}

vec3 fresnelSchlick(float cosTheta, vec3 f0) {
    float x = clamp(1.0 - cosTheta, 0.0, 1.0);
    float x2 = x * x;
    return f0 + (1.0 - f0) * (x2 * x2 * x);
}

vec3 fresnelSchlickRoughness(float cosTheta, vec3 f0, float roughness) {
    float x = clamp(1.0 - cosTheta, 0.0, 1.0);
    float x2 = x * x;
    return f0 + (max(vec3(1.0 - roughness), f0) - f0) * (x2 * x2 * x);
}

vec3 evaluateGgxDirectPrecomputed(
    vec3 normal, vec3 viewDir, vec3 lightDir, float nDotL, float nDotV,
    float alpha2, float k, float g1V, vec3 diffuseScale, vec3 f0) {
    vec3 halfDir = normalize(lightDir + viewDir);
    float nDotH = max(dot(normal, halfDir), 0.0);
    float vDotH = max(dot(viewDir, halfDir), 0.0);

    float denom = nDotH * nDotH * (alpha2 - 1.0) + 1.0;
    float d = alpha2 / max(3.14159265 * denom * denom, 1e-6);
    float g1L = nDotL / (nDotL * (1.0 - k) + k);
    vec3 f = fresnelSchlick(vDotH, f0);
    vec3 specular = (d * g1V * g1L * f) / max(4.0 * nDotV * nDotL, 1e-4);
    vec3 diffuse = (vec3(1.0) - f) * diffuseScale;
    return (diffuse + specular * 0.85) * nDotL;
}

vec3 evaluateGgxDirect(vec3 normal, vec3 viewDir, vec3 lightDir, vec3 baseColor, float metallic, float roughness, vec3 f0) {
    float nDotL = max(dot(normal, lightDir), 0.0);
    if (nDotL <= 0.0)
        return vec3(0.0);
    float nDotV = max(dot(normal, viewDir), 1e-4);
    vec3 halfDir = normalize(lightDir + viewDir);
    float nDotH = max(dot(normal, halfDir), 0.0);
    float vDotH = max(dot(viewDir, halfDir), 0.0);

    float d = distributionGgx(nDotH, roughness);
    float g = geometrySmithGgx(nDotV, nDotL, roughness);
    vec3 f = fresnelSchlick(vDotH, f0);
    vec3 specular = (d * g * f) / max(4.0 * nDotV * nDotL, 1e-4);
    vec3 kD = (vec3(1.0) - f) * (1.0 - metallic);
    vec3 diffuse = kD * baseColor;
    return (diffuse * 0.78 + specular * 0.85) * nDotL;
}

vec3 evaluateAnisotropicGgxDirect(
    vec3 normal, vec3 tangent, vec3 viewDir, vec3 lightDir,
    vec3 baseColor, float metallic, float roughness, vec3 f0, float anisotropy) {
    float nDotL = max(dot(normal, lightDir), 0.0);
    if (nDotL <= 0.0)
        return vec3(0.0);
    float nDotV = max(dot(normal, viewDir), 1e-4);
    vec3 halfDir = normalize(lightDir + viewDir);
    float nDotH = max(dot(normal, halfDir), 0.0);
    float vDotH = max(dot(viewDir, halfDir), 0.0);

    vec3 bitangent = normalize(cross(normal, tangent));
    float alpha = max(roughness * roughness, 0.002);
    float at = max(alpha * (1.0 + anisotropy), 0.002);
    float ab = max(alpha * (1.0 - anisotropy), 0.002);
    float tDotH = dot(tangent, halfDir);
    float bDotH = dot(bitangent, halfDir);
    float a2 = at * ab;
    vec3 v = vec3(ab * tDotH, at * bDotH, a2 * nDotH);
    float v2 = dot(v, v);
    float w2 = a2 / max(v2, 1e-6);
    float d = a2 * w2 * w2 / 3.14159265;

    float g = geometrySmithGgx(nDotV, nDotL, roughness);
    vec3 f = fresnelSchlick(vDotH, f0);
    vec3 specular = (d * g * f) / max(4.0 * nDotV * nDotL, 1e-4);
    vec3 kD = (vec3(1.0) - f) * (1.0 - metallic);
    return (kD * baseColor * 0.78 + specular * 0.85) * nDotL;
}

vec3 evaluateClearcoatDirect(vec3 normal, vec3 viewDir, vec3 lightDir, float clearcoatRoughness) {
    float nDotL = max(dot(normal, lightDir), 0.0);
    if (nDotL <= 0.0)
        return vec3(0.0);
    float nDotV = max(dot(normal, viewDir), 1e-4);
    vec3 halfDir = normalize(lightDir + viewDir);
    float nDotH = max(dot(normal, halfDir), 0.0);
    float vDotH = max(dot(viewDir, halfDir), 0.0);
    float d = distributionGgx(nDotH, clearcoatRoughness);
    float g = geometrySmithGgx(nDotV, nDotL, clearcoatRoughness);
    vec3 f = fresnelSchlick(vDotH, vec3(0.04));
    return (d * g * f) / max(4.0 * nDotV * nDotL, 1e-4) * nDotL;
}

vec3 sampleSpecularEnv(vec3 scenePos, vec3 reflDir, float roughness, float sunElevation, vec3 sunDir, vec3 sunColor, float lit) {
    float lod = clamp(roughness, 0.0, 1.0) * 4.0;
    vec3 skyEnv = textureLod(prefilteredSkyCube, reflDir, lod).rgb;
    float sunRefl = pow(max(dot(reflDir, sunDir), 0.0), mix(6.0, 48.0, 1.0 - roughness));
    skyEnv += sunColor * sunRefl * (0.18 * (1.0 - roughness) * lit * clamp(sunElevation, 0.0, 1.0));

    uint probeCount = min(reflectionProbes.probeInfo.x, 16u);
    if (probeCount == 0u)
        return skyEnv;

    vec3 probeAccum = vec3(0.0);
    float totalWeight = 0.0;
    for (uint i = 0u; i < probeCount; i++) {
        GpuReflectionProbe p = reflectionProbes.probes[i];
        vec3 boxMin = p.boxMinBlend.xyz;
        vec3 boxMax = p.boxMaxIntensity.xyz;
        float blendDist = max(p.boxMinBlend.w, 1e-4);
        vec3 dMin = (scenePos - boxMin) / blendDist;
        vec3 dMax = (boxMax - scenePos) / blendDist;
        float distInside = min(min(min(dMin.x, dMin.y), dMin.z), min(min(dMax.x, dMax.y), dMax.z));
        float weight = clamp(distInside, 0.0, 1.0);
        if (weight <= 0.0)
            continue;

        // Parallax box projection inside probe AABB
        vec3 safeDir = mix(vec3(1e-5), reflDir, greaterThan(abs(reflDir), vec3(1e-5)));
        vec3 invDir = 1.0 / safeDir;
        vec3 tMax = (boxMax - scenePos) * invDir;
        vec3 tMin = (boxMin - scenePos) * invDir;
        vec3 tFurthest = max(tMax, tMin);
        float tHit = max(min(tFurthest.x, min(tFurthest.y, tFurthest.z)), 0.0);
        vec3 hitDelta = (scenePos + reflDir * tHit) - p.positionRadius.xyz;
        vec3 projDir = dot(hitDelta, hitDelta) > 1e-8 ? normalize(hitDelta) : reflDir;
        vec3 probeEnv = textureLod(prefilteredSkyCube, projDir, lod).rgb * p.tintUnused.rgb * p.boxMaxIntensity.w;
        probeAccum += probeEnv * weight;
        totalWeight += weight;
    }
    if (totalWeight <= 1e-4)
        return skyEnv;
    return mix(skyEnv, probeAccum / totalWeight, clamp(totalWeight, 0.0, 1.0));
}
