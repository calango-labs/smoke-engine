#version 450
#extension GL_GOOGLE_include_directive : require
#include "rain-density.glsl"
// Dedicated GPU grass fragment shader inspired by Mithzzx/grass-flow (MIT) and Ghost of Tsushima:
// per-pixel tri-tone gradient, spherical normal rounding, wrapped diffuse + shadow softness,
// view-dependent backlit translucency (SSS), silky tip specular, and full Smoke scene lighting/fog/TAA.

layout(location = 0) in vec3 vWorldPosition;
layout(location = 1) in vec3 vRotNormalL;
layout(location = 2) in vec3 vRotNormalR;
layout(location = 3) in vec3 vDeformation;
layout(location = 4) in vec3 vGroundNormal;
layout(location = 5) in vec3 vRootColor;
layout(location = 6) in vec3 vMidColor;
layout(location = 7) in vec3 vTipColor;
layout(location = 8) in vec4 vBladeParams; // x: t, y: widthPercent, z: gust, w: farFactor
layout(location = 9) flat in vec2 vBlossomCloud; // x: blossom, y: cloudShadow
layout(location = 10) in vec3 vAmbientIrradiance;
layout(location = 0) out vec4 outColor;

layout(std140, set = 0, binding = 0) uniform GrassUniforms {
    mat4 hizWorldToClip;
    vec4 frustumPlanes[6];
    vec4 hiZParams;
    vec4 hiZExtent;
    vec4 eye;
    vec4 ring;
    vec4 heightInfo;
    vec4 sizes;
    vec4 blade;
    vec4 capacity;
    vec4 rootColor;        // rgb: root, w: viewSpaceThicken
    vec4 midColor;         // rgb: mid, w: normalRounding
    vec4 tipColor;         // rgb: tip, w: translucency
    vec4 dryColor;         // rgb: dry, w: specularStrength
    vec4 blossomColor;     // rgb: blossom, w: specularPower
    vec4 accentColor;      // rgb: accent, w: shadowSoftness
    vec4 windShading;      // x: aoStrength, y: windGustStrength, z: windFlutterStrength, w: unused
    vec4 interactors[8];
} field;

layout(set = 1, binding = 0) uniform sampler2DArrayShadow shadowMap;
layout(std140, set = 1, binding = 1) uniform SceneUniforms {
    mat4 sceneToShadow[4];
    vec4 wind;
    vec4 jitter;
    vec4 previousWind;
    vec4 wave[4];
    vec4 waveTime;
    vec4 ripple[4];
    vec4 splitDepths;
    vec4 texelSizes;
    vec4 parameters;
    vec4 fogColor;
    vec4 fogDistances;
    vec4 lightDirection;
    vec4 lightColor;
    vec4 skyAmbient;
    vec4 groundAmbient;
    vec4 atmosphereParams;
    vec4 localLightCount;
    vec4 localLightPosRange[4];
    vec4 localLightColor[4];
    vec4 localLightDirOuter[4];
    vec4 skySh[9];
    vec4 cloudShadow;
    vec4 rainRegion;
    vec4 rainWeather;
    vec4 rainCellMeta;
    vec4 rainCells[12];
} shadow;

struct GpuLocalLight {
    vec4 posRange;
    vec4 colorInner;
    vec4 dirOuter;
    vec4 shadowMeta;
    vec4 spotRight;
    vec4 spotUp;
};

layout(std430, set = 1, binding = 2) readonly buffer LocalLightBuffer {
    mat4 spotShadowMatrices[8];
    vec4 spotShadowAtlasRects[8];
    GpuLocalLight lights[256];
} localLightData;

layout(std430, set = 1, binding = 3) readonly buffer ClusterGridBuffer {
    mat4 viewMatrix;
    vec4 depthParams;
    uvec4 gridInfo;
    uvec4 cells[3456];
    uint indices[65536];
} clusterGrid;

layout(set = 1, binding = 4) uniform sampler2DShadow localShadowAtlas;

layout(push_constant) uniform SceneConstants {
    vec4 baseColor;
    float angle;
    float eyeX;
    float eyeY;
    float eyeZ;
    float shadowCascade;
    float modelScale;
    float modelCenterX;
    float modelCenterY;
    float modelCenterZ;
    float metallic;
    float roughness;
    float useVertexNormals;
    vec3 instancePosition;
    float instanceEnabled;
    vec4 instanceOrientation;
    vec4 instanceScale;
    vec4 projection;
} scene;

float interleavedGradientNoise(vec2 screenPos) {
    vec3 magic = vec3(0.06711056, 0.00583715, 52.9829189);
    return fract(magic.z * fract(dot(screenPos, magic.xy)));
}

float sampleCascade(int cascade, vec3 position, vec3 normal, float lightCosine, float farFactor) {
    const vec2 poisson4[4] = vec2[4](
        vec2(-0.613392,  0.617481),
        vec2( 0.751946,  0.453352),
        vec2( 0.170019, -0.788524),
        vec2(-0.695914, -0.357137)
    );
    float offset = shadow.texelSizes[cascade] * shadow.parameters.z * (1.0 - max(lightCosine, 0.0));
    vec4 projected = shadow.sceneToShadow[cascade] * vec4(position + normal * offset, 1.0);
    vec3 coordinate = vec3(projected.xy * 0.5 + 0.5, projected.z);
    if (coordinate.z >= 1.0 || any(lessThan(coordinate.xy, vec2(0.0))) || any(greaterThan(coordinate.xy, vec2(1.0))))
        return 1.0;
    float layer = float(cascade);
    // Hardware 2x2 PCF single tap on mid/far grass cuts shadow texture bandwidth by 4x without visible softening loss.
    if (cascade > 0 || farFactor > 0.35)
        return texture(shadowMap, vec4(coordinate.xy, layer, coordinate.z));
    float radius = shadow.parameters.w * 1.25;
    float angle = interleavedGradientNoise(gl_FragCoord.xy) * 6.28318530718;
    float s = sin(angle);
    float c = cos(angle);
    float lit = 0.0;
    for (int i = 0; i < 4; i++) {
        vec2 rotated = vec2(poisson4[i].x * c - poisson4[i].y * s,
                            poisson4[i].x * s + poisson4[i].y * c);
        lit += texture(shadowMap, vec4(coordinate.xy + rotated * radius, layer, coordinate.z));
    }
    return lit * 0.25;
}

float sampleShadow(vec3 position, vec3 normal, float lightCosine, float farFactor) {
    int cascadeCount = int(shadow.parameters.x + 0.5);
    if (cascadeCount <= 0)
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
    float lit = sampleCascade(cascade, position, normal, lightCosine, farFactor);
    if (cascade + 1 < cascadeCount) {
        float prevSplit = cascade == 0 ? 0.0 : shadow.splitDepths[cascade - 1];
        float splitEnd = shadow.splitDepths[cascade];
        float blendWidth = max((splitEnd - prevSplit) * 0.12, 0.35);
        if (viewDepth > splitEnd - blendWidth) {
            float blendFactor = smoothstep(splitEnd - blendWidth, splitEnd, viewDepth);
            lit = mix(lit, sampleCascade(cascade + 1, position, normal, lightCosine, farFactor), blendFactor);
        }
    }
    return lit;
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
    return texture(localShadowAtlas, vec3(centerUv, depth));
}

float temporalAlpha() {
    if (all(equal(vDeformation, vec3(0.0))))
        return 1.0;
    vec3 shift = vDeformation * gl_FragCoord.w;
    if (any(greaterThan(abs(shift), vec3(225.0 / 4096.0))))
        return -65504.0;
    uvec3 q = uvec3(round(sign(shift) * sqrt(abs(shift) * 4096.0)) + 15.0);
    return unpackHalf2x16(0x8400u + q.x + 31u * (q.y + 31u * q.z)).x;
}

void main() {
    float t = clamp(vBladeParams.x, 0.0, 1.0);
    float widthPercent = clamp(vBladeParams.y, 0.0, 1.0);
    float gust = vBladeParams.z;
    float farFactor = clamp(vBladeParams.w, 0.0, 1.0);

    float translucency = field.tipColor.w;
    float specularStrength = field.dryColor.w;
    float specularPower = field.blossomColor.w;
    float shadowSoftness = field.accentColor.w;
    float aoStrength = field.windShading.x;

    // 1. Tri-tone vertical gradient (Root -> Mid -> Tip), lifting roots/mids gently at distance so hills blend seamlessly.
    vec3 midTone = mix(vMidColor, vTipColor, 0.32 * farFactor);
    vec3 rootTone = mix(vRootColor, midTone, 0.65 * farFactor);
    vec3 baseColor;
    if (vBlossomCloud.x > 0.5) {
        vec3 stem = mix(rootTone, midTone, clamp(t * 1.5, 0.0, 1.0));
        baseColor = mix(stem, vTipColor, smoothstep(0.68, 0.86, t));
    } else if (t < 0.5) {
        baseColor = mix(rootTone, midTone, t * 2.0);
    } else {
        baseColor = mix(midTone, vTipColor, (t - 0.5) * 2.0);
    }
    // Subtle light/dark wave shimmer following the rolling macro gust front.
    baseColor *= mix(0.90, 1.16, gust * shadow.wind.w + (1.0 - shadow.wind.w) * 0.35);

    // 2. Per-pixel spherical normal rounding across blade width, converging to hill normal at distance.
    vec3 roundedNormal = normalize(mix(vRotNormalL, vRotNormalR, widthPercent));
    vec3 groundNormal = normalize(vGroundNormal);
    vec3 normal = normalize(mix(roundedNormal, groundNormal, mix(0.14, 0.78, farFactor)));

    vec3 inViewDirection = vec3(scene.eyeX, scene.eyeY, scene.eyeZ) - vWorldPosition;
    vec3 viewDirection = normalize(inViewDirection);
    vec3 lightDirection = normalize(shadow.lightDirection.xyz);
    vec3 lightColor = shadow.lightColor.rgb;
    vec3 trueWorldPos = vWorldPosition / max(scene.modelScale, 1e-4) + vec3(scene.modelCenterX, scene.modelCenterY, scene.modelCenterZ);

    // 3. Directional shadow + vertex-evaluated cloud shadow + GrassFlow root shadow softness.
    float lit = sampleShadow(vWorldPosition, groundNormal, dot(groundNormal, lightDirection), farFactor) * vBlossomCloud.y;
    lit = mix(lit, 1.0, shadowSoftness * (1.0 - t) * 0.60);

    // 4. GrassFlow lighting: wrapped Half-Lambert diffuse + backlit SSS + silky tip specular + sky SH ambient.
    float nDotL = dot(normal, lightDirection);
    float halfLambert = clamp(nDotL * 0.5 + 0.5, 0.0, 1.0);
    float diffuseFactor = mix(max(nDotL, 0.0), halfLambert, 0.72);
    // Keep energy aligned with PBR terrain (1 / PI scaling matches evaluateGgxDirect).
    vec3 diffuse = baseColor * (diffuseFactor * 0.31830989);

    vec3 backLightDir = normalize(-lightDirection + normal * 0.35);
    float vDotBack = clamp(dot(viewDirection, backLightDir), 0.0, 1.0);
    float sss = pow(vDotBack, 3.2) * translucency * smoothstep(0.08, 0.95, t);
    vec3 subsurface = baseColor * vec3(1.12, 1.18, 0.88) * (sss * 0.55);

    vec3 halfDir = normalize(lightDirection + viewDirection);
    float nDotH = clamp(dot(normal, halfDir), 0.0, 1.0);
    float specFade = 1.0 - 0.65 * farFactor;
    float spec = pow(nDotH, specularPower) * specularStrength * smoothstep(0.22, 1.0, t) * specFade;
    vec3 specular = mix(vec3(1.0), baseColor * 2.2, 0.35) * (spec * 0.25);

    vec3 directTerm = diffuse + subsurface + specular;

    vec3 ambient = baseColor * vAmbientIrradiance;
    if (shadow.skyAmbient.w > 0.5) {
        vec3 key = shadow.lightColor.rgb;
        float moonlit = smoothstep(0.03, 0.10, key.b - key.r) * (1.0 - smoothstep(0.45, 0.80, dot(key, vec3(0.2126, 0.7152, 0.0722))));
        vec3 shadeFloor = shadow.skyAmbient.rgb * 0.75 + vec3(0.028, 0.040, 0.064);
        ambient = mix(ambient, max(ambient, max(baseColor, vec3(0.085, 0.10, 0.065)) * shadeFloor), moonlit);
    }

    // Height-based root AO: seamless soil-blended falloff + unshadowed backlit grass translucency (Ghost of Tsushima / RDR2).
    float aoFade = aoStrength * (1.0 - 0.82 * farFactor);
    float aoCurve = smoothstep(0.0, 0.52, t);
    float directAo = mix(1.0, mix(0.64, 1.0, aoCurve), aoFade);
    float ambientAo = mix(1.0, mix(0.84, 1.0, aoCurve), aoFade);
    float ao = directAo;
    float sssLit = mix(0.36, 1.0, lit);
    vec3 shaded = ambient * ambientAo + ((diffuse + specular) * lit + subsurface * sssLit) * lightColor * directAo;

    // 5. Clustered local lights (headlights, campfires, flashlights).
    int localCount = min(int(shadow.localLightCount.x + 0.5), 256);
    if (localCount > 0) {
        uvec2 tile = uvec2(clamp(floor(gl_FragCoord.xy * clusterGrid.depthParams.zw),
            vec2(0.0), vec2(float(clusterGrid.gridInfo.x - 1u), float(clusterGrid.gridInfo.y - 1u))));
        float nearZ = max(clusterGrid.depthParams.x, 1e-4);
        float viewDepth = max(-(clusterGrid.viewMatrix * vec4(vWorldPosition, 1.0)).z, nearZ);
        uint sliceZ = uint(clamp(floor(log(viewDepth / nearZ) * clusterGrid.depthParams.y),
            0.0, float(clusterGrid.gridInfo.z - 1u)));
        uint clusterIndex = (sliceZ * clusterGrid.gridInfo.y + tile.y) * clusterGrid.gridInfo.x + tile.x;
        uvec4 cell = clusterGrid.cells[clusterIndex];
        uint count = cell.y;
        for (uint ci = 0u; ci < count; ci++) {
            uint lightIndex = clusterGrid.indices[cell.x + ci];
            GpuLocalLight light = localLightData.lights[lightIndex];
            vec3 toLight = light.posRange.xyz - vWorldPosition;
            float range = light.posRange.w;
            float dist2 = dot(toLight, toLight);
            if (dist2 <= 1e-6 || dist2 >= range * range)
                continue;
            float dist = sqrt(dist2);
            vec3 lDir = toLight / dist;
            float ratio = dist / range;
            float ratio2 = ratio * ratio;
            float window = clamp(1.0 - ratio2 * ratio2, 0.0, 1.0);
            float beamProfile = light.shadowMeta.y;
            float attenuation = beamProfile >= 1.5
                ? (window * window) / ((dist * 0.38 + 4.2) * (dist * 0.38 + 4.2))
                : (window * window) / (dist2 + 0.35);
            if (beamProfile < 0.5) {
                float outerCos = light.dirOuter.w;
                if (outerCos > -0.99) {
                    float innerCos = light.colorInner.w;
                    float spotDot = dot(-lDir, light.dirOuter.xyz);
                    attenuation *= smoothstep(outerCos, innerCos, spotDot);
                }
            } else {
                vec3 lightToFrag = -lDir;
                float vz = dot(lightToFrag, light.dirOuter.xyz);
                if (vz <= 1e-4) {
                    attenuation = 0.0;
                } else {
                    float vx = dot(lightToFrag, light.spotRight.xyz) / vz;
                    float vy = dot(lightToFrag, light.spotUp.xyz) / vz;
                    float tanInnerX = max(light.colorInner.w, 1e-4);
                    float tanOuterX = max(light.dirOuter.w, tanInnerX + 1e-4);
                    float tanInnerY = max(light.shadowMeta.z, 1e-4);
                    float tanOuterY = max(light.shadowMeta.w, tanInnerY + 1e-4);
                    if (beamProfile >= 1.5) {
                        float vertScaleOut = vy >= 0.0 ? min(tanOuterY, 0.16) : tanOuterY;
                        float vertScaleIn = vy >= 0.0 ? min(tanInnerY, 0.06) : tanInnerY;
                        float dOut = length(vec2(vx / tanOuterX, vy / vertScaleOut));
                        float dIn = length(vec2(vx / tanInnerX, vy / vertScaleIn));
                        float innerRatio = clamp(dOut / max(dIn, 1e-6), 0.0, 0.999);
                        float angular = 1.0 - smoothstep(innerRatio, 1.0, dOut);
                        float horizonCutoff = 1.0 - smoothstep(-0.015, 0.075, vy);
                        float nearSpillTaper = mix(0.26, 1.0, smoothstep(-tanOuterY * 0.85, -0.05, vy));
                        angular *= mix(0.14, 1.0, horizonCutoff) * nearSpillTaper;
                        attenuation *= angular;
                    } else {
                        float dOut = length(vec2(vx / tanOuterX, vy / tanOuterY));
                        float dIn = length(vec2(vx / tanInnerX, vy / tanInnerY));
                        float innerRatio = clamp(dOut / max(dIn, 1e-6), 0.0, 0.999);
                        float angular = 1.0 - smoothstep(innerRatio, 1.0, dOut);
                        attenuation *= angular;
                    }
                }
            }
            if (attenuation <= 1e-4)
                continue;
            if (light.shadowMeta.x >= -0.5) {
                int spotSlot = clamp(int(light.shadowMeta.x + 0.5), 0, 7);
                attenuation *= sampleLocalSpotShadow(spotSlot, vWorldPosition, groundNormal);
                if (attenuation <= 1e-4)
                    continue;
            }
            float lWrap = clamp(dot(normal, lDir) * 0.5 + 0.5, 0.0, 1.0);
            shaded += baseColor * (lWrap * 0.31830989 * ao) * light.colorInner.rgb * attenuation;
        }
    }

    // 6. Distance fog, height mist, sun inscattering and rain veils (matching viewport.frag).
    if (shadow.fogDistances.w > 0.5) {
        float distanceToEye = length(inViewDirection) * shadow.fogDistances.z;
        float fog = smoothstep(shadow.fogDistances.x, shadow.fogDistances.y, distanceToEye);
        if (shadow.atmosphereParams.x > 0.0) {
            float surfaceDepth = shadow.groundAmbient.w - vWorldPosition.y;
            float eyeDepth = surfaceDepth - inViewDirection.y;
            float positiveDepth = max(surfaceDepth, 0.0) + max(eyeDepth, 0.0);
            float span = abs(inViewDirection.y);
            float meanDepth = 0.5 * positiveDepth * min(1.0, positiveDepth / max(span, 1e-6));
            float opticalDepth = meanDepth * shadow.fogDistances.z * shadow.atmosphereParams.x;
            float heightMist = (1.0 - exp(-opticalDepth)) * smoothstep(2.0, max(shadow.fogDistances.y, 2.001), distanceToEye);
            fog = clamp(max(fog, heightMist * 0.75), 0.0, 1.0);
        }
        vec3 fogTint = shadow.fogColor.rgb;
        if (shadow.fogColor.w > 0.0) {
            float sunInscatter = pow(max(dot(-viewDirection, lightDirection), 0.0), 8.0);
            fogTint += lightColor * (sunInscatter * shadow.fogColor.w * 0.35);
        }
        shaded = mix(shaded, fogTint, fog);
        if (shadow.rainWeather.x > 0.0) {
            vec2 target = (trueWorldPos.xz - shadow.rainRegion.xy) / shadow.rainRegion.zw;
            float metres = rainOpticalLength(target, viewDirection.xz / shadow.rainRegion.zw, distanceToEye);
            float belowCloud = 1.0 - smoothstep(shadow.rainWeather.y - 50.0, shadow.rainWeather.y + 50.0, trueWorldPos.y);
            float veil = 1.0 - exp(-metres * shadow.rainWeather.x * belowCloud * 0.0026);
            vec3 veilTint = shadow.rainWeather.z * vec3(0.80, 0.88, 0.96);
            shaded = mix(shaded, veilTint, veil);
        }
        int extraRainCells = clamp(int(shadow.rainCellMeta.x + 0.5), 0, 12);
        if (extraRainCells > 0) {
            float cellCloudAlt = shadow.rainCellMeta.w;
            float belowExtraCloud = 1.0 - smoothstep(cellCloudAlt - 50.0, cellCloudAlt + 50.0, trueWorldPos.y);
            vec3 extraTint = max(shadow.rainCellMeta.z, 0.05) * vec3(0.80, 0.88, 0.96);
            for (int c = 0; c < extraRainCells; ++c) {
                vec4 cell = shadow.rainCells[c];
                if (cell.z <= 0.0 || cell.w <= 0.001)
                    continue;
                if (shadow.rainWeather.x > 0.0 && distance(cell.xy, shadow.rainRegion.xy) <= 5.0)
                    continue;
                vec2 invR = vec2(1.0 / max(cell.z, 1.0));
                vec2 target = (trueWorldPos.xz - cell.xy) * invR;
                float metres = rainOpticalLength(target, viewDirection.xz * invR, distanceToEye);
                float veil = 1.0 - exp(-metres * cell.w * belowExtraCloud * 0.0026);
                shaded = mix(shaded, extraTint, veil);
            }
        }
    }

    outColor = vec4(max(shaded, vec3(0.0)), temporalAlpha());
}
