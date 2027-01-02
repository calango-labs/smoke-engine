#version 450
#extension GL_GOOGLE_include_directive : require
#extension GL_EXT_nonuniform_qualifier : require
#include "rain-density.glsl"
#include "ground-cover.glsl"

layout(constant_id = 0) const uint SMOKE_SIMPLE_POINT_LIGHTS_ONLY = 0u;

layout(location = 0) in vec4 color;
layout(location = 1) in vec3 worldPosition;
layout(location = 2) in vec3 worldNormal;
layout(location = 4) in vec2 texCoord;
layout(location = 5) in vec4 worldTangent;
layout(location = 6) in vec3 inInstanceTint;
layout(location = 7) flat in int inBindlessMaterialId;
layout(location = 8) flat in float motionIndex;
layout(location = 3) in vec3 deformation;
// Octahedral impostors (applyImpostor in viewport.vert): texCoord samples view A; B and C and their weights come here.
layout(location = 9) flat in vec4 impostorCellsAB;
layout(location = 10) flat in vec4 impostorCellCWeights;
layout(location = 11) in vec4 impostorUvBC;
layout(location = 12) flat in vec4 impostorEyeViews;
layout(location = 13) in vec4 inDeformLocal;
layout(location = 0) out vec4 outColor;

layout(set = 0, binding = 0) uniform sampler2D baseColorTexture;
layout(set = 0, binding = 1) uniform sampler2D normalTexture;
layout(set = 0, binding = 2) uniform sampler2D metallicRoughnessTexture;
layout(set = 0, binding = 3) uniform sampler2D occlusionTexture;
layout(set = 0, binding = 4) uniform sampler2D emissiveTexture;
layout(std140, set = 0, binding = 5) uniform MaterialUniforms {
    // rgb: glTF baseColorFactor, a: baseColor alpha factor.
    vec4 baseColorFactor;
    // rgb: linear emissiveFactor, a: alphaCutoff (>= 0 enables AlphaMode.Mask).
    vec4 emissiveAlpha;
    // x: metallicFactor, y: roughnessFactor, z: normalScale, w: occlusionStrength.
    vec4 pbrParams;
    // x: hasNormalTexture, y: hasEmissiveTexture, z: shaderPreset (0=PBR,1=FoliageWind,2=TerrainSplat,3=Water,4=UnlitEmissive,5=RainScattering), w: hasOcclusionTexture.
    vec4 pbrFlags;
    // x: breaks up tiling (terrain only): blends a second rotated sample and modulates color with world-space waves.
    // Atlases, trim sheets, walls and paving must not opt in. y: soft volume (blended, fades at its silhouette).
    // z: terrain splat: 1 = layer arrays weighted by a per-pixel control map (see MeshMaterial.TerrainSplat).
    // w: foliage card: back faces keep the vertex normal (see MeshMaterial.FoliageCard).
    vec4 surfaceFlags;
    // xy: control map world origin (XZ, metres), zw: control map world size (XZ, metres).
    vec4 splatControl;
    // Foliage gradient map (see FoliagePalette): shade A, light A, shade B, light B in rgb; [0].w is 1 when active.
    vec4 foliagePalette[4]; // [1].w: 1 to shade from the vertex colour instead of the texture
    // Terrain splat: tile size in metres of layers 0-3 and 4-7.
    vec4 splatMeters[2];
    // Extended surface shading: x = subsurface strength, y = clearcoat strength, z = clearcoat roughness, w = anisotropy.
    vec4 extendedSurface;
    // Game-defined custom material parameters (MeshMaterial.CustomParams0..3).
    vec4 customParams[4];
} material;

// Terrain splat arrays (bindings 6-8, only sampled when surfaceFlags.z is 1): albedo RGB + layer height in A; the normal
// array packed for BC3 (R roughness, G normal Y, A normal X); and the control map (R base layer, G overlay layer, B overlay
// weight).
layout(set = 0, binding = 6) uniform sampler2DArray splatAlbedoArray;
layout(set = 0, binding = 7) uniform sampler2DArray splatNormalArray;
layout(set = 0, binding = 8) uniform sampler2D splatControlMap;

struct GpuBindlessMaterial {
    vec4 baseColorFactor;
    vec4 emissiveAlpha;
    vec4 pbrParams;
    vec4 pbrFlags;
    vec4 surfaceFlags;
    vec4 extendedSurface;
    uvec4 tex0;
    uvec4 tex1;
};

layout(set = 3, binding = 0) uniform sampler2D bindlessTextures[];
layout(std430, set = 3, binding = 1) readonly buffer BindlessMaterialBuffer {
    GpuBindlessMaterial materials[];
} bindlessMaterials;

// Immutable comparison sampler: each fetch returns the fraction of filtered texels whose depth passes the test.
layout(set = 1, binding = 0) uniform sampler2DArrayShadow shadowMap;
// The same array read as raw depth for the blocker search of soft shadows.
layout(set = 1, binding = 10) uniform sampler2DArray shadowDepth;
// The shadow vertex shader uses the first member of this block.
layout(std140, set = 1, binding = 1) uniform SceneUniforms {
    mat4 sceneToShadow[4];
    // xy: wind direction on the ground (unit), z: looping clock in seconds, w: wind strength 0-1.
    vec4 wind;
    // xy: temporal anti-aliasing jitter in NDC (used by viewport.vert), z: 1 when the diffuse ambient comes from the sky SH
    // (skySh below), 0 for the hemisphere gradient. w enables distant terrain material simplification.
    vec4 jitter;
    vec4 previousWind;
    vec4 wave[4];
    vec4 waveTime;
    vec4 ripple[4];
    // Farthest view depth along the camera forward axis for each cascade split.
    vec4 splitDepths;
    // Shadow map texel size in scene units for each cascade.
    vec4 texelSizes;
    // x: active cascade count (0 when disabled, 1..4 when enabled), y: tangent of the light's angular radius (0: fixed filter),
    // z: normal offset in texels, w: 1 / resolution.
    vec4 parameters;
    // rgb: horizon fog color, w: sun glow inscattering intensity.
    vec4 fogColor;
    // x: near distance, y: far distance, z: world units per scene unit, w: fog enabled.
    vec4 fogDistances;
    // xyz: normalized direction toward the primary directional light.
    vec4 lightDirection;
    // xyz: linear RGB light color * intensity, w: ACES exposure (>0 enables tone mapping).
    vec4 lightColor;
    // rgb: upper hemisphere ambient fill, w: 1 when hemisphere ambient is active.
    vec4 skyAmbient;
    // rgb: lower hemisphere ground bounce, w: height fog base in scene units.
    vec4 groundAmbient;
    // x: height fog density (>0 enables low-lying mist), y: micro-bump strength, z: vignette intensity, w: danger pulse.
    vec4 atmosphereParams;
    // x: local light count, y: time, z: clustered lookup, w: specular lighting.
    vec4 localLightCount;
    // xyz: scene-space position, w: scene-space range.
    vec4 localLightPosRange[4];
    // rgb: linear color * intensity, w: inner cone cosine.
    vec4 localLightColor[4];
    // xyz: normalized spot direction, w: outer cone cosine (< -0.99 for point lights).
    vec4 localLightDirOuter[4];
    // Diffuse sky irradiance / pi as 9 real SH coefficients (rgb), cosine lobe already applied (see SkyIrradiance.cs).
    vec4 skySh[9];
    // x: cloud shadow strength (0 off), yz: cloud field drift in metres (XZ), w: cloud coverage 0-1.
    vec4 cloudShadow;
    // Rain cell center and radii in world XZ metres. Rain weather holds intensity, base altitude and haze luminance; its w is the
    // terrain relief in metres (0: flat).
    vec4 rainRegion;
    vec4 rainWeather;
    vec4 rainCellMeta;
    vec4 rainCells[12];
    // Volumetric cloud shadows: xy centre of the map in world XZ metres, z 1 / extent (0 when off), w floor of the cloud layer.
    vec4 cloudShadowMap;
    // x wetness 0-1, y puddles 0-1, z rain occlusion cell size in metres (0 without a map), w sky light left under full cover.
    vec4 surfaceWetness;
    // xy world XZ of the low corner of the rain occlusion window, z its width in metres, w rain intensity for puddle ripples.
    vec4 rainOcclusion;
    // Screen-space reflections against last frame: eye (xyz) and scale (w) of the history camera, its scene centre (xyz) and
    // history image (w, 0 or 1; -1 when off), its focal lengths (xy) and UV scale (zw).
    vec4 reflectionEye;
    vec4 reflectionCenter;
    vec4 reflectionFocal;
} shadow;

// Rain occlusion map: the height in world metres of the highest static surface over each cell, see RainOcclusionLayout.
layout(std430, set = 1, binding = 11) readonly buffer RainOcclusionBuffer {
    float rainOcclusionHeights[];
};
// Wakes and foam bodies leave on the water, see WaterRippleLayout. Window: xy low corner in world metres, z cell size, w 1 when set.
layout(std430, set = 1, binding = 14) readonly buffer WaterRippleBuffer {
    vec4 waterRippleWindow;
    uint waterRippleCells[];
};

// The temporal anti-aliasing history images: last frame's resolved colour in rgb and its view depth in scene units in alpha
// (60000 for the sky). Screen-space reflections march against them.
layout(set = 1, binding = 12) uniform sampler2D reflectionHistory[2];
layout(set = 1, binding = 13) uniform sampler2D opaqueScene[2];

struct GpuPointLight {
    vec4 posRangeSq;
    vec4 colorInvRangeSq;
};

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
    GpuPointLight pointLights[256];
    GpuLocalLight lights[256];
} localLightData;

layout(std430, set = 1, binding = 3) readonly buffer ClusterGridBuffer {
    mat4 viewMatrix;
    vec4 depthParams;
    uvec4 gridInfo;
    uvec2 cells[3456];
    uint indices[65536];
} clusterGrid;

layout(set = 1, binding = 4) uniform sampler2DShadow localShadowAtlas;
layout(set = 1, binding = 5) uniform sampler2D brdfLut;
// Sunlight left under the volumetric clouds, see cloudShadowMap.
layout(set = 1, binding = 9) uniform sampler2D cloudShadowTexture;
layout(set = 1, binding = 6) uniform samplerCube prefilteredSkyCube;

struct GpuReflectionProbe {
    vec4 positionRadius;
    vec4 boxMinBlend;
    vec4 boxMaxIntensity;
    vec4 tintUnused;
};

layout(std430, set = 1, binding = 7) readonly buffer ReflectionProbeBuffer {
    uvec4 probeInfo;
    GpuReflectionProbe probes[16];
} reflectionProbes;

#ifndef SMOKE_LEAN_OPAQUE
struct GpuLightProbeSh {
    vec4 c[9];
};

// Optional 3D light probe volume for diffuse GI (see LightProbeVolume.cs).
// gridInfo.w == 0 when inactive (zero sampling cost).
layout(std430, set = 1, binding = 15) readonly buffer LightProbeVolumeBuffer {
    vec4 boundsMinIntensity;
    vec4 boundsMaxBlend;
    uvec4 gridInfo;
    GpuLightProbeSh probes[];
} lightProbeVolume;
#endif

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

#include "viewport/shadows.glsl"
#include "viewport/material-sampling.glsl"
#include "viewport/stochastic-fade.glsl"
#include "viewport/terrain-splat.glsl"
#include "viewport/normal-mapping.glsl"
#include "viewport/pbr.glsl"
#include "viewport/cloud-noise.glsl"
#include "public/smoke_atmosphere.glsl"
#include "public/smoke_reflections.glsl"
#include "viewport/rain-exposure.glsl"
#include "viewport/cloud-shadow.glsl"
// Sky irradiance / pi for a unit world-space normal: the colour a uniform sky of that colour would give.
vec3 skyIrradiance(vec3 n) {
    vec3 e = shadow.skySh[0].rgb * 0.282095
           + shadow.skySh[1].rgb * (0.488603 * n.y)
           + shadow.skySh[2].rgb * (0.488603 * n.z)
           + shadow.skySh[3].rgb * (0.488603 * n.x)
           + shadow.skySh[4].rgb * (1.092548 * n.x * n.y)
           + shadow.skySh[5].rgb * (1.092548 * n.y * n.z)
           + shadow.skySh[6].rgb * (0.315392 * (3.0 * n.z * n.z - 1.0))
           + shadow.skySh[7].rgb * (1.092548 * n.x * n.z)
           + shadow.skySh[8].rgb * (0.546274 * (n.x * n.x - n.y * n.y));
    return max(e, vec3(0.0));
}

#ifndef SMOKE_LEAN_OPAQUE
vec3 evalLightProbeCorner(uint idx, float b0, float b1, float b2, float b3, float b4, float b5, float b6, float b7, float b8) {
    return lightProbeVolume.probes[idx].c[0].rgb * b0
         + lightProbeVolume.probes[idx].c[1].rgb * b1
         + lightProbeVolume.probes[idx].c[2].rgb * b2
         + lightProbeVolume.probes[idx].c[3].rgb * b3
         + lightProbeVolume.probes[idx].c[4].rgb * b4
         + lightProbeVolume.probes[idx].c[5].rgb * b5
         + lightProbeVolume.probes[idx].c[6].rgb * b6
         + lightProbeVolume.probes[idx].c[7].rgb * b7
         + lightProbeVolume.probes[idx].c[8].rgb * b8;
}

// Trilinearly samples the active L2 SH light probe volume at worldPos for unit normal n.
// Returns rgb = diffuse irradiance / pi scaled by intensity, a = smooth box blend weight in [0, 1].
vec4 sampleLightProbeVolume(vec3 worldPos, vec3 n) {
    vec3 bMin = lightProbeVolume.boundsMinIntensity.xyz;
    vec3 bMax = lightProbeVolume.boundsMaxBlend.xyz;
    float blendDist = lightProbeVolume.boundsMaxBlend.w;
    float weight;
    if (blendDist <= 1e-4) {
        bool inside = all(greaterThanEqual(worldPos, bMin)) && all(lessThanEqual(worldPos, bMax));
        weight = inside ? 1.0 : 0.0;
    } else {
        float invBlend = 1.0 / blendDist;
        vec3 dMin = (worldPos - bMin) * invBlend;
        vec3 dMax = (bMax - worldPos) * invBlend;
        float minDist = min(min(dMin.x, dMin.y), min(dMin.z, min(dMax.x, min(dMax.y, dMax.z))));
        weight = clamp(minDist, 0.0, 1.0);
    }
    if (weight <= 0.0)
        return vec4(0.0);

    uvec3 counts = max(lightProbeVolume.gridInfo.xyz, uvec3(1u));
    vec3 extent = max(bMax - bMin, vec3(1e-5));
    vec3 uvw = clamp((worldPos - bMin) / extent, vec3(0.0), vec3(1.0));
    vec3 gridCoord = uvw * vec3(counts - uvec3(1u));
    uvec3 i0 = uvec3(floor(gridCoord));
    uvec3 i1 = min(i0 + uvec3(1u), counts - uvec3(1u));
    vec3 f = fract(gridCoord);

    float b0 = 0.282095;
    float b1 = 0.488603 * n.y;
    float b2 = 0.488603 * n.z;
    float b3 = 0.488603 * n.x;
    float b4 = 1.092548 * n.x * n.y;
    float b5 = 1.092548 * n.y * n.z;
    float b6 = 0.315392 * (3.0 * n.z * n.z - 1.0);
    float b7 = 1.092548 * n.x * n.z;
    float b8 = 0.546274 * (n.x * n.x - n.y * n.y);

    uint cx = counts.x;
    uint cxy = counts.x * counts.y;
    uint idx000 = i0.x + cx * i0.y + cxy * i0.z;
    uint idx100 = i1.x + cx * i0.y + cxy * i0.z;
    uint idx010 = i0.x + cx * i1.y + cxy * i0.z;
    uint idx110 = i1.x + cx * i1.y + cxy * i0.z;
    uint idx001 = i0.x + cx * i0.y + cxy * i1.z;
    uint idx101 = i1.x + cx * i0.y + cxy * i1.z;
    uint idx011 = i0.x + cx * i1.y + cxy * i1.z;
    uint idx111 = i1.x + cx * i1.y + cxy * i1.z;

    vec3 c00 = mix(
        evalLightProbeCorner(idx000, b0, b1, b2, b3, b4, b5, b6, b7, b8),
        evalLightProbeCorner(idx100, b0, b1, b2, b3, b4, b5, b6, b7, b8),
        f.x);
    vec3 c10 = mix(
        evalLightProbeCorner(idx010, b0, b1, b2, b3, b4, b5, b6, b7, b8),
        evalLightProbeCorner(idx110, b0, b1, b2, b3, b4, b5, b6, b7, b8),
        f.x);
    vec3 c01 = mix(
        evalLightProbeCorner(idx001, b0, b1, b2, b3, b4, b5, b6, b7, b8),
        evalLightProbeCorner(idx101, b0, b1, b2, b3, b4, b5, b6, b7, b8),
        f.x);
    vec3 c11 = mix(
        evalLightProbeCorner(idx011, b0, b1, b2, b3, b4, b5, b6, b7, b8),
        evalLightProbeCorner(idx111, b0, b1, b2, b3, b4, b5, b6, b7, b8),
        f.x);
    vec3 c0 = mix(c00, c10, f.y);
    vec3 c1 = mix(c01, c11, f.y);
    vec3 irradiance = max(mix(c0, c1, f.z), vec3(0.0)) * lightProbeVolume.boundsMinIntensity.w;
    return vec4(irradiance, weight);
}
#endif

// Negative finite normal half values carry 31 signed levels per axis, with finer
// steps near rest. The largest magnitude is reserved for invalid history.
float temporalAlpha() {
    if (motionIndex > 1.0 || (motionIndex == 1.0 && all(equal(deformation, vec3(0.0)))))
        return motionIndex;
    vec3 shift = deformation * gl_FragCoord.w;
    if (motionIndex < -1.0 || any(greaterThan(abs(shift), vec3(225.0 / 4096.0))))
        return -65504.0;
    uvec3 q = uvec3(round(sign(shift) * sqrt(abs(shift) * 4096.0)) + 15.0);
    return unpackHalf2x16(0x8400u + q.x + 31u * (q.y + 31u * q.z)).x;
}

#ifndef SMOKE_LEAN_OPAQUE
#include "viewport/water.glsl"

// World-space depth fade for soft particles against the opaque scene depth buffer.
float softParticleFade(float fadeDistanceMeters) {
    if (fadeDistanceMeters <= 0.0 || shadow.waveTime.y <= 1.5)
        return 1.0;
    float z = texelFetch(opaqueScene[1], ivec2(gl_FragCoord.xy), 0).r;
    float sceneViewZ = scene.projection.w / min(z - scene.projection.z, -1e-6);
    float fragViewZ = 1.0 / max(gl_FragCoord.w, 1e-6);
    float depthDeltaMeters = max(0.0, (sceneViewZ - fragViewZ) / max(scene.modelScale, 1e-4));
    return smoothstep(0.0, fadeDistanceMeters, depthDeltaMeters);
}
#endif
#include "viewport/local-lights.glsl"

const float minimumLocalAttenuation = 1e-4;

void scatterRain(vec3 incident, vec3 lDir, vec3 viewDirection, vec3 baseColor,
                 inout vec3 shaded, inout float rainGlint) {
    // Droplets transmit and scatter light. The billboard normal describes its orientation to the camera only.
    float forwardScatter = pow(max(dot(viewDirection, -lDir), 0.0), 3.0);
    float incidentLuma = dot(incident, vec3(0.2126, 0.7152, 0.0722));
    float scatter = (1.15 + 1.2 * forwardScatter) / (1.0 + 0.25 * incidentLuma);
    shaded += mix(baseColor, vec3(1.0), 0.60) * incident * scatter;
    rainGlint += incidentLuma;
}

void main() {
#ifndef SMOKE_LEAN_OPAQUE
    // Every sample, unless an impostor's bark narrows it (impostorBarkCoverage).
    gl_SampleMask[0] = -1;
#endif
    vec3 inViewDirection = vec3(scene.eyeX, scene.eyeY, scene.eyeZ) - worldPosition;
    bool useBindless = inBindlessMaterialId >= 0;
    GpuBindlessMaterial bMat;
    if (useBindless)
        bMat = bindlessMaterials.materials[nonuniformEXT(inBindlessMaterialId)];
    vec4 matBaseColorFactor = useBindless ? bMat.baseColorFactor : material.baseColorFactor;
    vec4 matEmissiveAlpha = useBindless ? bMat.emissiveAlpha : material.emissiveAlpha;
    vec4 matPbrParams = useBindless ? bMat.pbrParams : material.pbrParams;
    vec4 matPbrFlags = useBindless ? bMat.pbrFlags : material.pbrFlags;
#ifndef SMOKE_LEAN_OPAQUE
    vec4 matSurfaceFlags = useBindless ? bMat.surfaceFlags : material.surfaceFlags;
    vec4 matExtendedSurface = useBindless ? bMat.extendedSurface : material.extendedSurface;
    // Built-in profiles reuse the optional uniform tail. Custom shaders own their own tail.
    vec4 matSubsurfaceProfile = vec4(1.0, 1.0, 1.0, 0.0);
    vec4 matTransmissionProfile = vec4(1.0, 1.0, 1.0, 0.0);
    vec4 matTransmissionParams = vec4(1.5, 0.0, 0.0, 0.0);
    if (!useBindless && matSurfaceFlags.x >= 2.0) {
        matSurfaceFlags.x -= 2.0;
        matSubsurfaceProfile = material.customParams[0];
        matTransmissionProfile = material.customParams[1];
        matTransmissionParams = material.customParams[2];
    }
#else
    // The upload classifier and frame state guarantee these constants. glslc -O
    // removes the unreachable material paths while retaining the shared lighting code.
    vec4 matSurfaceFlags = vec4(useBindless ? bMat.surfaceFlags.x : material.surfaceFlags.x, 0.0, 0.0, 0.0);
    const vec4 matExtendedSurface = vec4(0.0);
    const vec4 matSubsurfaceProfile = vec4(1.0, 1.0, 1.0, 0.5);
    const vec4 matTransmissionProfile = vec4(1.0, 1.0, 1.0, 0.0);
    const vec4 matTransmissionParams = vec4(1.5, 0.0, 0.0, 0.0);
#endif
    uint baseTexIdx = useBindless ? bMat.tex0.x : 0u;
    uint normTexIdx = useBindless ? bMat.tex0.y : 0u;
    uint mrTexIdx = useBindless ? bMat.tex0.z : 0u;
    uint aoTexIdx = useBindless ? bMat.tex0.w : 0u;
    uint emTexIdx = useBindless ? bMat.tex1.x : 0u;

    vec3 geomNormal;
    if (scene.useVertexNormals > 0.5) {
        geomNormal = normalize(worldNormal);
    } else {
        // Vulkan framebuffer +Y points down while clip-space Y is negated in viewport.vert, so dFdy × dFdx points outward.
        vec3 faceNormal = cross(dFdy(worldPosition), dFdx(worldPosition));
        float faceLength = length(faceNormal);
        geomNormal = faceLength > 1e-6 ? faceNormal / faceLength : vec3(0.0, 1.0, 0.0);
    }
    if (!gl_FrontFacing && matSurfaceFlags.w < 0.5)
        geomNormal = -geomNormal;

    // Octahedral impostors (applyImpostor in viewport.vert) keep their baked depth in the occlusion slot. Lights and shadows use
    // the crown's surface, so a neighbour's shadow or the tree's own shadow quad does not cut a straight line across it.
    vec3 surfacePosition = worldPosition;
    vec4 surfaceTangent = worldTangent;
#ifndef SMOKE_LEAN_OPAQUE
    bool impostor = worldTangent.w > 1.5;
    if (impostor) {
        float bakedDepth = sampleImpostor(useBindless, aoTexIdx, 3).r;
        surfacePosition += geomNormal * ((bakedDepth * 2.0 - 1.0) * (worldTangent.w - 2.0));
        surfaceTangent.w = 1.0;
    }
#else
    const bool impostor = false;
#endif

    // Terrain materials that repeat past 0..1 blend a second rotated, rescaled sample to hide tiling.
    float tileWeight = matSurfaceFlags.x > 0.5 ? smoothstep(1.0, 2.5, max(abs(texCoord.x), abs(texCoord.y))) : 0.0;
    bool tiled = tileWeight > 0.0;
    vec2 uv2 = vec2(texCoord.x * 0.8 - texCoord.y * 0.6, texCoord.x * 0.6 + texCoord.y * 0.8) * 0.37 + vec2(0.31, 0.73);
    float tileMix = 0.0;
    if (tiled) {
        vec3 wp = worldPosition / max(scene.modelScale, 1e-4);
        tileMix = clamp(0.5 + 0.5 * sin(wp.x * 0.11 + sin(wp.z * 0.17) * 1.7) * cos(wp.z * 0.13 + sin(wp.x * 0.09) * 1.3), 0.0, 1.0);
        tileMix = smoothstep(0.2, 0.8, tileMix) * 0.65 * tileWeight;
    }
    bool splat = matSurfaceFlags.z > 0.5;
    float splatHeight = 0.5;
    float reliefSunlit = 1.0;
    float shoreHeight = 1.0;
    float splatViewMeters = length(inViewDirection) / max(scene.modelScale, 1e-4);
    vec4 baseTex;
    vec4 mrTex;
    vec3 normal;
    if (splat) {
        // Evaluate gradients before the distance split where neighbouring fragments can take different paths.
        vec3 scenePos = worldPosition / max(scene.modelScale, 1e-4);
        vec3 sceneDx = dFdx(scenePos);
        vec3 sceneDy = dFdy(scenePos);
        // Terrain UVs are world XZ. The vertex stores them as 16-bit floats, which step by 2 m past 2048 m and 4 m past 4096 m and
        // smear the ground into stripes, so take them from the position.
        vec2 groundUv = scenePos.xz + vec2(scene.modelCenterX, scene.modelCenterZ);
        float slopeNoise = (splatValueNoise(groundUv * 0.075 + vec2(5.1, 2.7)) - 0.5) * 0.11;
        float rockSlope = smoothstep(0.85 + slopeNoise, 0.63 + slopeNoise, geomNormal.y);
        float distantWeight = shadow.jitter.w > 0.5
            ? smoothstep(90.0, 150.0, splatViewMeters)
            : 0.0;
        float weights[SPLAT_ARRAY_LAYERS];
        splatLayerWeights(groundUv, rockSlope, weights, shoreHeight);
        vec2 dx = sceneDx.xz;
        vec2 dy = sceneDy.xz;
        vec3 worldDx = dFdx(worldPosition);
        vec3 worldDy = dFdy(worldPosition);
        vec3 albedo;
        float arrayRoughness = 1.0;
        normal = geomNormal;
        if (distantWeight < 1.0) {
            // Relief fades out before the hex tiling ends, and on slopes, which other projections texture.
            float reliefNear = shadow.rainWeather.w > 0.0
                ? (1.0 - smoothstep(10.0, 24.0, splatViewMeters)) * smoothstep(0.78, 0.92, geomNormal.y) : 0.0;
            vec2 reliefOffset = vec2(0.0);
            if (reliefNear > 0.0) {
                vec3 relief = traceSplatRelief(groundUv, dx, dy, weights, geomNormal, normalize(inViewDirection),
                    normalize(shadow.lightDirection.xyz), shadow.rainWeather.w * reliefNear, smokeReflectionNoise(gl_FragCoord.xy));
                reliefOffset = relief.xy;
                reliefSunlit = mix(1.0, relief.z, reliefNear);
            }
            vec3 tNormal;
            float sideRock;
            vec3 sideRockNormal;
            float broad = shadow.rainWeather.w > 0.0 ? 1.0 - smoothstep(30.0, 80.0, splatViewMeters) : 0.0;
            sampleSplatArrays(groundUv, dx, dy, reliefOffset, broad, scenePos, sceneDx, sceneDy, geomNormal, weights,
                              matPbrParams.z, splatViewMeters, albedo, arrayRoughness, tNormal, sideRock, sideRockNormal, splatHeight);
            // Add tactile close-up micro-grain normal relief on earth, paths and rock.
            float microFade = 1.0 - smoothstep(5.0, 19.0, splatViewMeters);
            if (microFade > 0.01) {
                vec2 micro = proceduralGroundMicroNormal(groundUv) * (0.18 * microFade);
                tNormal = normalize(tNormal + vec3(micro.x, micro.y, 0.0));
            }
            normal = perturbNormalFromGradients(geomNormal, worldTangent, tNormal, worldDx, worldDy, dx, dy);
            normal = normalize(mix(normal, sideRockNormal, sideRock));
            if (distantWeight > 0.0) {
                albedo = mix(albedo, sampleDistantSplat(groundUv, dx, dy, weights), distantWeight);
                arrayRoughness = mix(arrayRoughness, 1.0, distantWeight);
                normal = normalize(mix(normal, geomNormal, distantWeight));
                splatHeight = mix(splatHeight, 0.5, distantWeight);
            }
        } else {
            albedo = sampleDistantSplat(groundUv, dx, dy, weights);
        }
        // Sculpt medium-to-far ridges and erosion gullies without extra texture fetches.
        float hillReliefFade = smoothstep(22.0, 85.0, splatViewMeters) * (1.0 - smoothstep(320.0, 680.0, splatViewMeters));
        if (hillReliefFade > 0.01) {
            vec2 macroN = proceduralTerrainMacroNormal(groundUv) * (0.36 * hillReliefFade);
            normal = normalize(normal + vec3(macroN.x, 0.0, macroN.y));
        }
        baseTex = vec4(albedo, 1.0);
        mrTex = vec4(1.0, arrayRoughness, 0.0, 1.0);
    } else {
        baseTex = impostor ? sampleImpostor(useBindless, baseTexIdx, 0)
            : useBindless ? texture(bindlessTextures[nonuniformEXT(baseTexIdx)], texCoord) : texture(baseColorTexture, texCoord);
#ifndef SMOKE_LEAN_OPAQUE
        if (!impostor && impostorUvBC.z > 0.001) {
            vec4 nextBaseTex = useBindless
                ? texture(bindlessTextures[nonuniformEXT(baseTexIdx)], impostorUvBC.xy)
                : texture(baseColorTexture, impostorUvBC.xy);
            baseTex = mix(baseTex, nextBaseTex, impostorUvBC.z);
        }
#endif
        mrTex = impostor ? sampleImpostor(useBindless, mrTexIdx, 2)
            : useBindless ? texture(bindlessTextures[nonuniformEXT(mrTexIdx)], texCoord) : texture(metallicRoughnessTexture, texCoord);
        if (!useBindless && matSurfaceFlags.w > 0.5 && material.foliagePalette[0].w > 0.5) {
            // Gradient map: the card's brightness picks shade to light, world-space noise picks palette A or B, so a field
            // drifts between colours in patches and the texture only has to supply the blade shading.
            vec3 foliageWorld = worldPosition / max(scene.modelScale, 1e-4) + vec3(scene.modelCenterX, scene.modelCenterY, scene.modelCenterZ);
            float paletteMix = smoothstep(0.30, 0.70, splatValueNoise(foliageWorld.xz / 23.0) * 0.7 + splatValueNoise(foliageWorld.xz / 7.0 + 4.7) * 0.3);
            // Textured cards read their brightness from the texture; textureless blades from the vertex colour (root to tip).
            bool vertexShading = material.foliagePalette[1].w > 0.5;
            float brightness = vertexShading
                ? smoothstep(0.58, 0.98, dot(color.rgb, vec3(0.299, 0.587, 0.114)))
                : smoothstep(0.01, 0.12, dot(baseTex.rgb, vec3(0.299, 0.587, 0.114)));
            // Gusts: the same scrolling noise that bends the blades brightens and darkens the field, so light and dark waves
            // travel across it with the wind (the illusion of more complex shading, without extra geometry).
            float gust = splatValueNoise(foliageWorld.xz * 0.035 - shadow.wind.xy * shadow.wind.z * 0.9);
            // Rolling waves of light and dark, as in the reference: strong enough to read from a distance.
            brightness = clamp(brightness + (gust - 0.5) * (0.45 + 0.5 * shadow.wind.w), 0.0, 1.0);
            vec3 shadeColor = mix(material.foliagePalette[0].rgb, material.foliagePalette[2].rgb, paletteMix);
            vec3 lightColor = mix(material.foliagePalette[1].rgb, material.foliagePalette[3].rgb, paletteMix);
            baseTex.rgb = mix(shadeColor, lightColor, brightness);
        }
        if (tiled) {
            baseTex = mix(baseTex, useBindless ? texture(bindlessTextures[nonuniformEXT(baseTexIdx)], uv2) : texture(baseColorTexture, uv2), tileMix);
            mrTex = mix(mrTex, useBindless ? texture(bindlessTextures[nonuniformEXT(mrTexIdx)], uv2) : texture(metallicRoughnessTexture, uv2), tileMix);
        }
        // Foliage keeps its authored normal: the micro-bump reads screen-space derivatives, which are meaningless on geometry
        // one or two pixels wide (grass blades) and show up as black and white specks.
        normal = impostor && matPbrFlags.x > 0.5
            ? perturbNormal(worldPosition, geomNormal, texCoord, surfaceTangent, impostorTangentNormal(useBindless, normTexIdx))
            : matPbrFlags.x > 0.5
            ? applyNormalMap(worldPosition, geomNormal, texCoord, surfaceTangent, matPbrParams.z, useBindless, normTexIdx)
            : (matSurfaceFlags.w > 0.5 ? geomNormal : applyMicroBump(worldPosition, geomNormal, baseTex.rgb, shadow.atmosphereParams.y));
    }
    if (!splat && tiled && matPbrFlags.x > 0.5) {
        vec3 normal2 = applyNormalMap(worldPosition, geomNormal, uv2, worldTangent, matPbrParams.z, useBindless, normTexIdx);
        normal = normalize(mix(normal, normal2, tileMix));
    }

#ifdef SMOKE_LEAN_OPAQUE
    const int shaderPreset = 0;
#else
    int shaderPreset = int(matPbrFlags.z + 0.5);
#endif
    // An impostor's bark keeps the bark's shading: the baker marks foliage in the red channel of its metallic-roughness map.
    bool isTreeFoliage = shaderPreset == 1 || (matSurfaceFlags.w > 0.5 && (!impostor || mrTex.r > 0.5));
    float baseAlpha = baseTex.a * matBaseColorFactor.a;
    // Impostor atlases keep their coverage in every mip (CookedTexture) and blend soft view edges, which this would dilate.
    if (isTreeFoliage && !splat && !impostor && matEmissiveAlpha.w >= 0.0) {
        // Mipmap coverage preservation (Ben Golus / The Witness): keeps foliage canopies solid at mid/far distance
        // without thinning out as mipmaps average leaf edges down toward the alpha cutoff.
        vec2 uvGrad = max(abs(dFdx(texCoord)), abs(dFdy(texCoord)));
        float mipApprox = clamp(log2(max(max(uvGrad.x, uvGrad.y) * 1024.0, 1.0)), 0.0, 4.0);
        baseAlpha = clamp(baseAlpha * (1.0 + mipApprox * 0.16), 0.0, 1.0);
    }
#ifndef SMOKE_LEAN_OPAQUE
    bool isAlphaBlend = matEmissiveAlpha.w < -1.5;
    float softParticleDistance = isAlphaBlend ? max(0.0, -matEmissiveAlpha.w - 2.0) : 0.0;
    // An impostor's bark keeps its antialiased coverage: twigs thinner than a texel would break into dots under a fixed
    // cutoff, so it covers as many MSAA samples as its alpha says, as the mesh's twigs do. viewport.depth.mask.frag
    // repeats this exactly.
    if (impostor && !isTreeFoliage && matEmissiveAlpha.w >= 0.0) {
        int coverage = impostorBarkCoverage(baseAlpha);
        if (coverage == 0)
            discard;
        gl_SampleMask[0] = coverage;
    } else if (matEmissiveAlpha.w >= 0.0 && baseAlpha < matEmissiveAlpha.w) {
        discard;
    }
#else
    const bool isAlphaBlend = false;
    if (matEmissiveAlpha.w >= 0.0 && baseAlpha < matEmissiveAlpha.w)
        discard;
#endif
    if (!isAlphaBlend && color.a < 0.999) {
        if (color.a <= stochasticFadeThreshold(ivec2(gl_FragCoord.xy), shadow.jitter.x, shadow.waveTime.z))
            discard;
    }

    float elapsedTime = shadow.waveTime.y > 0.5 && abs(texCoord.y + 4096.0) < 0.25
        ? shadow.waveTime.x : shadow.localLightCount.y;
    vec3 lightDirection = normalize(shadow.lightDirection.xyz);
    // Impostor foliage: a texel stands for many leaves facing different ways, whose summed light is softer than its average
    // normal's. The baker stores how much they disagree in blue (the material's metallic factor is 0).
    if (impostor && isTreeFoliage)
        normal = normalize(normal + lightDirection * mrTex.b);
    vec3 lightColor = shadow.lightColor.rgb;
    vec3 viewDirection = normalize(inViewDirection);
    float roughness = clamp(matPbrParams.y * mrTex.g, 0.04, 1.0);
    // Ground cover scatters light; scanned roughness maps read as a polished floor on a flat terrain mesh.
    if (splat)
        roughness = max(roughness, 0.9);
    float metallic = clamp(matPbrParams.x * mrTex.b, 0.0, 1.0);
    vec3 baseColor = color.rgb * matBaseColorFactor.rgb * baseTex.rgb;

    // MaterialShaderPreset surface response:
    // 1 = FoliageWind (subtle wind normal flutter + lush sunlit variation)
    // 2 = TerrainSplat (multi-layer grass / red-ochre soil / cliff rock by slope)
    // 3 = Water (terrain depth in UV.x, wind ripples and Fresnel reflection)
    // 4 = UnlitEmissive (bypasses lighting/shadows)
    vec3 trueWorldPos = worldPosition / max(scene.modelScale, 1e-4) + vec3(scene.modelCenterX, scene.modelCenterY, scene.modelCenterZ);
    float deformScrape = inDeformLocal.w;
    if (!splat && shaderPreset == 0 && !isAlphaBlend && baseAlpha > 0.95 && deformScrape > 0.02) {
        vec3 localRef = inDeformLocal.xyz;
        float scratchNoise = splatValueNoise(vec2(localRef.z * 9.5 + localRef.x * 3.0, localRef.y * 28.0));
        float scratchFine = splatValueNoise(vec2(localRef.x * 16.0 - localRef.z * 11.0, localRef.y * 42.0 + 4.7));
        float streak = pow(scratchNoise, 2.2);
        float fineStreak = pow(scratchFine, 2.4);
        float scrapeMask = smoothstep(0.18, 0.78, deformScrape * (0.45 + 0.95 * streak));
        float bareMetal = smoothstep(0.45, 0.90, deformScrape * (0.35 + 1.05 * fineStreak));
        baseColor *= 1.0 - 0.08 * smoothstep(0.20, 0.85, deformScrape);
        baseColor = mix(baseColor, vec3(0.16, 0.15, 0.14), scrapeMask * 0.42);
        baseColor = mix(baseColor, vec3(0.48, 0.47, 0.45), bareMetal * 0.55);
        metallic = mix(metallic, 0.68, bareMetal * 0.60);
        roughness = mix(roughness, mix(0.80, 0.40, bareMetal), scrapeMask * 0.65);
        vec3 crease = vec3(scratchFine - 0.5, 0.0, scratchNoise - 0.5) * (0.14 * smoothstep(0.12, 0.80, deformScrape));
        normal = normalize(normal + crease);
    }
    // ViewportSwell.BedTag: procedural caustics on the submerged bed only.
    if (shadow.waveTime.y > 0.5 && abs(texCoord.y + 4094.0) < 0.25 && texCoord.x > 0.0) {
        float depth = texCoord.x;
        float t = shadow.waveTime.x;
        vec2 p = trueWorldPos.xz * 3.2 + lightDirection.xz * depth;
        p += 0.58 * sin(p.yx * 1.7 + vec2(t, -t * 0.7));
        float folds = sin(p.x + t * 0.9) + cos(p.y - t * 0.74) + sin(dot(p, vec2(0.83, 1.13)) + t * 0.46);
        float focus = 1.0 - smoothstep(0.0, 0.22 + fwidth(folds), abs(folds));
        float visibility = smoothstep(0.0, 0.24, depth) * exp(-0.38 * depth);
        baseColor *= mix(vec3(1.0), vec3(0.42, 0.84, 0.88), smoothstep(0.0, 1.8, depth));
        baseColor += vec3(0.27, 0.39, 0.31) * focus * visibility * max(lightDirection.y, 0.0);
    }
    float waterDepth = 0.0;
    float waterFresnel = 0.0;
    float waterOpacity = 1.0;
    float foamCoverage = 0.0;
    if (shaderPreset == 1) {
        float sway = sin(elapsedTime * 2.4 + trueWorldPos.x * 0.9 + trueWorldPos.z * 0.7);
        float flutter = sin(elapsedTime * 6.2 + trueWorldPos.x * 3.1 - trueWorldPos.z * 2.7);
        normal = normalize(normal + vec3((sway * 0.08 + flutter * 0.03), 0.0, (cos(elapsedTime * 1.9 + trueWorldPos.z) * 0.08 + flutter * 0.03)));
    }
    if (isTreeFoliage && !splat) {
        // Ghost-of-Tsushima canopy softening: lift normals gently skyward to remove hard faceted leaf clusters,
        // and inject organic canopy depth/sun-dapple variation across crowns and shrubs.
        normal = normalize(mix(normal, vec3(0.0, 1.0, 0.0), 0.22));
        float crownNoise = splatValueNoise(trueWorldPos.xz * 0.42 + vec2(trueWorldPos.y * 0.38, -trueWorldPos.y * 0.27));
        float leafDapple = splatValueNoise(trueWorldPos.xz * 1.85 + vec2(trueWorldPos.y * 1.4, 5.3));
        vec3 crownWarm = vec3(1.09, 1.05, 0.90);
        vec3 crownCool = vec3(0.86, 0.93, 0.88);
        baseColor *= mix(crownCool, crownWarm, clamp(crownNoise * 0.65 + leafDapple * 0.35, 0.0, 1.0));
    } else if (!splat && shaderPreset == 0 && metallic < 0.12 && roughness > 0.55) {
        // Subtle procedural weathering/grime modulation on walls, concrete, bark and masonry.
        float grimeMacro = splatValueNoise(trueWorldPos.xz * 0.34 + vec2(trueWorldPos.y * 0.52, -trueWorldPos.y * 0.31));
        float grimeFine = splatValueNoise(trueWorldPos.xz * 1.75 + vec2(trueWorldPos.y * 2.1, 9.7));
        float verticalMask = 1.0 - smoothstep(0.35, 0.85, abs(geomNormal.y));
        float weather = (grimeMacro * 0.65 + grimeFine * 0.35) - 0.5;
        baseColor *= 1.0 + weather * mix(0.09, 0.18, verticalMask);
        roughness = clamp(roughness + weather * 0.09, 0.04, 1.0);
    }
#ifndef SMOKE_LEAN_OPAQUE
    if (shaderPreset == 2) {
        float macro = sin(trueWorldPos.x * 0.19 + cos(trueWorldPos.z * 0.17)) * cos(trueWorldPos.z * 0.21);
        float slope = 1.0 - clamp(geomNormal.y, 0.0, 1.0);
        vec3 rockColor = vec3(0.30, 0.28, 0.25) * (0.9 + 0.1 * macro);
        vec3 soilColor = vec3(0.42, 0.24, 0.14) * (0.92 + 0.08 * macro);
        float rockWeight = smoothstep(0.20, 0.42, slope);
        float soilWeight = smoothstep(0.08, 0.24, slope) * (1.0 - rockWeight);
        baseColor = mix(baseColor, soilColor, soilWeight * 0.65);
        baseColor = mix(baseColor, rockColor, rockWeight * 0.80);
        roughness = mix(roughness, 0.92, rockWeight * 0.5);
    } else if (shaderPreset == 3) {
        waterDepth = max(texCoord.x, 0.0);
        vec2 p = trueWorldPos.xz;
        vec2 wind = normalize(shadow.wind.xy + vec2(0.15, 0.1));
        vec2 across = vec2(-wind.y, wind.x);
        float footprint = length(fwidth(p));
        float seaState = clamp(shadow.wind.w, 0.0, 1.0);
        // Gusts darken patches of the lake with ripples and leave others smooth.
        float gust = splatValueNoise((p - wind * elapsedTime * 0.65) * 0.085) * 0.65 + splatValueNoise((p - wind * elapsedTime * 0.5) * 0.031) * 0.35;
        float steepness = mix(0.035, 0.13, seaState) * mix(0.40, 1.35, smoothstep(0.2, 0.8, gust));
        vec3 detail = waterDetail(p, dFdx(p), dFdy(p), wind, across, elapsedTime, steepness);
        vec2 waveNormal = detail.xy;
        waveNormal *= smoothstep(0.0, 0.32, waterDepth);
        vec3 wake = waterRipples(p);
        waveNormal -= wake.xy * smoothstep(0.0, 0.10, waterDepth);
        normal = normalize(geomNormal + vec3(waveNormal.x, 0.0, waveNormal.y));

        if (!gl_FrontFacing) {
            // Looking up through water shows a bright window toward the sky and scattered light at grazing angles.
            float skyWindow = smoothstep(0.61, 0.79, max(dot(normal, viewDirection), 0.0));
            float distanceInWater = length(inViewDirection) * shadow.fogDistances.z;
            float transmission = exp(-distanceInWater * 0.16);
            vec3 scatter = max(shadow.fogColor.rgb, vec3(0.012, 0.043, 0.042));
            vec3 skyWindowColor = vec3(0.25, 0.48, 0.43) * (0.24 + 0.76 * clamp(lightDirection.y * 2.0, 0.0, 1.0));
            vec3 underside = mix(scatter, skyWindowColor, transmission * (0.18 + 0.82 * skyWindow));
            outColor = vec4(underside, smoothstep(0.0, 0.18, waterDepth));
            return;
        }

        float nDotV = clamp(dot(normal, viewDirection), 0.0, 1.0);
        waterFresnel = fresnelSchlick(nDotV, vec3(0.02)).r;
        float opticalDepth = waterDepth / max(sqrt(nDotV), 0.48);
        float absorption = 1.0 - exp(-opticalDepth * 0.90);
        waterOpacity = mix(absorption, 1.0, waterFresnel) * smoothstep(0.0, 0.13, waterDepth);
        baseColor = mix(vec3(0.12, 0.16, 0.092), baseColor, 1.0 - exp(-opticalDepth * 0.55));
        // The waves too small for the pixel still spread the reflection of the sun.
        roughness = min(sqrt(sqrt(pow(0.075, 4.0) + 2.0 * detail.z)), 0.42);

        // Shoreline: small waves run up the ground and drain back, so the waterline wanders instead of following the straight
        // edges of the terrain triangles. Each run-up carries a thin line of bubbles and leaves lace behind it.
        float windiness = seaState;
        float shoreNoise = splatValueNoise(p * 0.9 + across * elapsedTime * 0.05) * 0.6 + splatValueNoise(p * 3.1 - wind * elapsedTime * 0.08) * 0.4;
        float swash = 0.5 + 0.5 * sin(elapsedTime * (0.9 + 0.5 * windiness) + splatValueNoise(p * 0.16) * 12.0);
        float runUp = 0.004 + (0.055 + 0.06 * windiness) * (0.35 + 0.65 * swash) * shoreNoise * shoreNoise;
        float film = waterDepth - runUp;
        float covered = smoothstep(0.0, 0.012, film);
        float foam = 0.0;
        float laceReach = 0.05 + 0.15 * windiness;
        if (film < laceReach) {
            // Bubble walls: thin bright lines where two octaves of noise cross their middle, finer toward the front.
            vec2 bubbleUv = p + vec2(shoreNoise, -shoreNoise) * 0.35;
            float cellsA = 1.0 - abs(splatValueNoise(bubbleUv * 6.0 + wind * elapsedTime * 0.10) * 2.0 - 1.0);
            float cellsB = 1.0 - abs(splatValueNoise(bubbleUv * 15.0 - across * elapsedTime * 0.14) * 2.0 - 1.0);
            // Beyond the size of a bubble the lines average into a faint veil.
            float resolved = 1.0 - smoothstep(0.02, 0.10, footprint);
            float lace = mix(0.30, smoothstep(0.55, 1.0, cellsA) * 0.45 + smoothstep(0.60, 1.0, cellsB) * 0.45, resolved);
            // Foam gathers in stretches of the shore and leaves others bare.
            float gathered = smoothstep(0.35, 0.75, splatValueNoise(p * 0.55 + across * elapsedTime * 0.03));
            float front = exp(-film * film / (0.00010 + 0.0006 * windiness)) * splatValueNoise(p * 11.0) * (0.25 + 0.75 * gathered);
            float trail = (1.0 - smoothstep(0.0, laceReach, film)) * lace * gathered * smoothstep(0.25, 0.75, shoreNoise + swash * 0.25);
            foam = clamp(front * 1.15 + trail * 0.55, 0.0, 0.8) * covered;
        }
        // Wake foam: thick where it is fresh, torn into threads as it thins.
        if (wake.z > 0.01) {
            float lace = splatValueNoise(p * 6.5 + wake.xy) * 0.40 + splatValueNoise(p * 15.0 - wake.xy * 2.0) * 0.35 + splatValueNoise(p * 34.0) * 0.25;
            foam = max(foam, smoothstep(1.0 - wake.z, 1.55 - wake.z, lace + 0.24) * smoothstep(0.0, 0.25, wake.z) * 0.8);
        }
        baseColor = mix(baseColor, vec3(0.84, 0.87, 0.83), foam);
        roughness = mix(roughness, 0.78, foam);
        foamCoverage = foam;
        waterOpacity = max(waterOpacity * covered, foam * 0.92);
    }
    if (shaderPreset == 4) {
        vec3 emTex = matPbrFlags.y > 0.5
            ? (useBindless ? texture(bindlessTextures[nonuniformEXT(emTexIdx)], texCoord).rgb : texture(emissiveTexture, texCoord).rgb)
            : color.rgb;
        vec3 unlitEmissive = emTex * matEmissiveAlpha.rgb;
        vec3 unlitColor = baseColor + unlitEmissive;
        float outAlphaUnlit = isAlphaBlend ? clamp(baseAlpha * color.a, 0.0, 1.0) * softParticleFade(softParticleDistance) : 1.0;
        outColor = vec4(max(unlitColor, vec3(0.0)), isAlphaBlend ? outAlphaUnlit : temporalAlpha());
        return;
    }
#endif
    if (shadow.skyAmbient.w > 0.5 && (matSurfaceFlags.x > 0.5 || splat) && shaderPreset != 2 && roughness > 0.78 &&
        metallic < 0.05) {
        // Dual-tone landscape macro variation (after Terrain3D) + crevice AO + distant grass/wind continuity.
        vec2 rotXZ = vec2(trueWorldPos.x * 0.8 - trueWorldPos.z * 0.6, trueWorldPos.x * 0.6 + trueWorldPos.z * 0.8);
        float macroLarge = splatValueNoise(trueWorldPos.xz / 68.0) - 0.5;
        float macroMid = splatValueNoise(rotXZ / 21.0 + vec2(7.3, 3.1)) - 0.5;
        float macro = clamp(macroLarge * 1.45 + macroMid * 0.95, -1.0, 1.0);
        float upFactor = smoothstep(0.75, 0.96, geomNormal.y);

        // Warm red-ochre soil patches vs cool mossy/olive hollows break up 5 km hills organically.
        vec3 macroTint = mix(vec3(0.90, 0.99, 0.92), vec3(1.10, 1.00, 0.87), macro * 0.5 + 0.5);
        baseColor *= mix(vec3(1.0), macroTint, 0.82) * (1.0 + macro * 0.12);

        if (splat) {
            // Height-driven crevice AO grounds pebbles, ruts and grass roots.
            float creviceFade = 1.0 - smoothstep(18.0, 56.0, splatViewMeters);
            float creviceAo = mix(1.0, 0.72 + 0.28 * smoothstep(0.05, 0.78, splatHeight), creviceFade);
            baseColor *= creviceAo;
        }

        // Far away scanned detail averages out: two clump scales + subtle synced wind-wave shimmer bridge distant hills to 3D grass.
        float farClump = smoothstep(18.0, 72.0, splatViewMeters);
        float clump = (splatValueNoise(trueWorldPos.xz / 2.4 + 3.1) - 0.5) * 0.85
                    + (splatValueNoise(trueWorldPos.xz / 7.0 + 11.7) - 0.5) * 0.65;
        baseColor *= 1.0 + clump * 0.55 * farClump * upFactor;

        if (shadow.wind.w > 0.02 && farClump > 0.01) {
            vec2 wDir = length(shadow.wind.xy) > 1e-4 ? normalize(shadow.wind.xy) : vec2(0.8, -0.6);
            vec2 wAcross = vec2(-wDir.y, wDir.x);
            vec2 wp = vec2(dot(trueWorldPos.xz, wDir) * 0.055 - shadow.wind.z * 0.45, dot(trueWorldPos.xz, wAcross) * 0.024);
            float windWave = splatValueNoise(wp) * 0.7 + splatValueNoise(wp * 2.5 + 17.0) * 0.3;
            baseColor *= 1.0 + (windWave - 0.5) * 0.16 * shadow.wind.w * farClump * upFactor;
        }
    }
    if (shoreHeight < 0.45) {
        // Ground beside water: soaked and glossy at the edge, damp where it climbs away, along a line the soil breaks up.
        float rise = shoreHeight + (splatValueNoise(trueWorldPos.xz * 1.7) - 0.5) * 0.10 + (splatValueNoise(trueWorldPos.xz * 7.0) - 0.5) * 0.035;
        float soaked = 1.0 - smoothstep(0.02, 0.10, rise);
        float damp = 1.0 - smoothstep(0.08, 0.30, rise);
        baseColor *= mix(1.0, 0.66, damp) * mix(1.0, 0.64, soaked);
        roughness = mix(roughness, 0.42, soaked);
    }
    float puddleMask = 0.0;
    // The cover map is read 0.35 m out along the surface: the face of an outside wall then looks up through open cells
    // instead of the cell of the wall's own top, while the inside of a room stays under its roof.
    vec3 coverPoint = trueWorldPos + geomNormal * 0.35;
#ifndef SMOKE_LEAN_OPAQUE
    if (shadow.surfaceWetness.x > 0.0 && shaderPreset != 3 && shaderPreset != 5) {
        float exposure = rainExposure(coverPoint, geomNormal.y);
        // Floors catch the most rain, walls less, and the undersides of things almost none.
        float facing = clamp(geomNormal.y * 0.5 + 0.6, 0.0, 1.0);
        float wetness = shadow.surfaceWetness.x * exposure * facing;
        // Lagarde (Water drop 3b) roughness-derived porosity: porous surfaces darken and saturate, smooth/metallic ones keep albedo.
        float porosity = clamp((roughness - 0.2) / 0.5, 0.0, 1.0) * (1.0 - metallic);
        vec3 wetAlbedo = mix(baseColor * 0.55, baseColor * baseColor * 0.85, 0.35);
        baseColor = mix(baseColor, wetAlbedo, wetness * porosity);
        // Wet grass and soil stay matte far away: a film of water over them made distant fields mirror the horizon. Near the
        // camera the hollows between the stones of a level soil hold that film, and shine between matte grains.
        float level = smoothstep(0.93, 0.985, geomNormal.y);
        float near = splat ? 1.0 - smoothstep(14.0, 45.0, splatViewMeters) : 0.0;
        float film = near * level * smoothstep(0.62, 0.30, splatHeight) * smoothstep(0.35, 0.9, wetness);
        roughness = mix(roughness, splat ? mix(max(roughness * 0.75, 0.6), 0.26, film) : roughness * 0.45, wetness);
        normal = normalize(mix(normal, geomNormal, film * 0.65));
        // Standing water on flat open ground, in patches that spread as the puddles grow: a dark, smooth mirror over the
        // surface, flat whatever the surface's normal map says.
        if (shadow.surfaceWetness.y > 0.0 && level > 0.0) {
            float patches = splatValueNoise(trueWorldPos.xz / 3.7 + 17.0) * 0.7 + splatValueNoise(trueWorldPos.xz / 1.1 + 5.0) * 0.3;
            // The relief of the soil breaks the outline: water fills the hollows first and stones stand out of it.
            patches += (0.5 - splatHeight) * 0.22 * near;
            // At their widest about a sixth of the ground: more turned open fields into lakes of mirrored sky. Up close, where
            // they mirror the scene instead, about a quarter.
            float edge = 1.0 - (0.3 + 0.08 * near) * shadow.surfaceWetness.y;
            float puddle = smoothstep(edge, edge + 0.05, patches) * level * exposure;
            puddleMask = puddle;
            // A darker band of soaked ground rings each puddle.
            float rim = smoothstep(edge - 0.08, edge, patches) * level * exposure * (1.0 - puddle);
            baseColor *= mix(1.0, 0.75, rim) * mix(1.0, 0.6, puddle);
            roughness = mix(roughness, 0.06, puddle);
            metallic *= 1.0 - puddle;
            float rippleFade = 1.0 - smoothstep(14.0, 32.0, splatViewMeters);
            normal = normalize(mix(normal, geomNormal + vec3(rainRipples(trueWorldPos.xz, elapsedTime) * rippleFade, 0.0).xzy, puddle));
        }
    }
#endif
    // Specular anti-aliasing: normals that turn within a pixel widen the highlight instead of making it flicker (Tokuyoshi and
    // Kaplanyan 2019). The water filters its own waves.
    vec3 normalDx = dFdx(normal);
    vec3 normalDy = dFdy(normal);
    if (shaderPreset != 3 && puddleMask <= 0.0) {
        float alpha = roughness * roughness;
        float spread = min(0.5 * (dot(normalDx, normalDx) + dot(normalDy, normalDy)), 0.18);
        roughness = sqrt(sqrt(min(alpha * alpha + spread, 1.0)));
    }
    float dielectricF0 = shaderPreset == 3 ? 0.02 : 0.04;
#ifndef SMOKE_LEAN_OPAQUE
    if (shaderPreset != 3 && abs(matTransmissionParams.x - 1.5) > 0.001) {
        float iorClamped = clamp(matTransmissionParams.x, 1.0, 2.5);
        float eta = (iorClamped - 1.0) / (iorClamped + 1.0);
        dielectricF0 = eta * eta;
    }
#endif
    vec3 f0 = mix(vec3(dielectricF0), baseColor, metallic);
    float lit = sampleShadow(surfacePosition, geomNormal, dot(geomNormal, lightDirection)) * cloudShadowFactor(worldPosition) * reliefSunlit;
    vec3 directTerm;
    vec3 ambient;
    bool specularEnabled = shadow.localLightCount.w > 0.5;
    vec3 foliageTransmission = vec3(0.0);
    if (shadow.skyAmbient.w > 0.5) {
        float sunElevation = clamp(lightDirection.y * 2.5, 0.0, 1.0);
        vec3 ambientIrradiance;
        if (shadow.jitter.z > 0.5) {
            // Sky dome, ground bounce, the sun's side of the horizon and the sun lobe, as spherical harmonics.
            ambientIrradiance = skyIrradiance(normal);
        } else {
            float hemisphere = normal.y * 0.5 + 0.5;
            ambientIrradiance = mix(shadow.groundAmbient.rgb, shadow.skyAmbient.rgb, hemisphere);
            // Sun-side sky brightening: a low-order directional lobe so shaded faces look lit by a real sky dome.
            float sunSide = dot(normal, lightDirection) * 0.5 + 0.5;
            ambientIrradiance += lightColor * (0.045 * sunElevation) * sunSide * sunSide * smoothstep(-0.2, 0.6, normal.y);
        }
        // Under a roof the sky reaches only through the openings: interiors fall dim, and their floors stop mirroring the sky.
        float sky = skyVisibility(coverPoint, geomNormal.y);
        ambientIrradiance *= sky;
#ifndef SMOKE_LEAN_OPAQUE
        if (lightProbeVolume.probes.length() > 0) {
            vec4 probeGi = sampleLightProbeVolume(trueWorldPos, normal);
            ambientIrradiance = mix(ambientIrradiance, probeGi.rgb, probeGi.a);
        }
#endif
        float nDotV = clamp(dot(normal, viewDirection), 1e-4, 1.0);
        if (!specularEnabled) {
            ambient = baseColor * ambientIrradiance;
            directTerm = baseColor * max(dot(normal, lightDirection), 0.0) * 0.78;
        } else {
            vec3 reflDir = reflect(-viewDirection, normal);
            // A mirror ray that dips under the lake meets the next wave and leaves upward.
            if (shaderPreset == 3)
                reflDir.y = abs(reflDir.y);
            vec3 envColor = sampleSpecularEnv(worldPosition, reflDir, roughness, sunElevation, lightDirection, lightColor, lit) * sky;
            // A puddle mirrors what stands around it near the horizon, walls, trees and hills, darker than the sky the environment
            // map holds there. Without it puddles read as flat sheets of the bright horizon.
            envColor *= mix(1.0, 0.3 + 0.7 * smoothstep(0.0, 0.45, reflDir.y), puddleMask);
            // What the mirror ray meets on screen replaces the environment map, and is not dimmed by the surface's own shadow.
            float traced = 0.0;
#ifndef SMOKE_LEAN_OPAQUE
            if (roughness < 0.5 && shadow.reflectionCenter.w >= 0.0) {
                vec4 reflection = smokeTraceReflection(trueWorldPos + geomNormal * 0.05, reflDir, roughness,
                    shaderPreset == 3 ? 600.0 : 60.0);
                envColor = mix(envColor, reflection.rgb, reflection.a);
                traced = reflection.a;
            }
#endif
            vec3 fEnv = fresnelSchlickRoughness(nDotV, f0, roughness);
            // Sample pre-integrated 2D FP16 BRDF LUT (scale, bias) for energy-conserving split-sum IBL.
            vec2 brdfSample = texture(brdfLut, vec2(nDotV, clamp(roughness, 0.0, 1.0))).rg;
            vec3 envBrdf = f0 * brdfSample.x + vec3(brdfSample.y);
            // Light that bounces more than once between microfacets, which the lookup leaves out: rough metals keep their energy.
            envBrdf *= 1.0 + f0 * (1.0 / max(brdfSample.x + brdfSample.y, 0.1) - 1.0);
            // Specular occlusion: reflections are suppressed in shadow and when the mirror ray dips into the surface.
            float specOcc = mix(clamp(0.35 + 0.65 * lit, 0.0, 1.0), 1.0, traced) * (shaderPreset == 3 ? 1.0 : smoothstep(-0.25, 0.15, dot(reflDir, geomNormal)));
            vec3 envSpec = envColor * envBrdf * specOcc;
            vec3 kDEnv = (vec3(1.0) - fEnv) * (1.0 - metallic);
            float transmissionFactor = shaderPreset != 3 ? clamp(matTransmissionProfile.w, 0.0, 1.0) * (1.0 - metallic) : 0.0;
            vec3 diffuseBaseColor = baseColor * (1.0 - transmissionFactor);
            ambient = diffuseBaseColor * ambientIrradiance * kDEnv + envSpec;
            if (shaderPreset == 3)
                ambient = baseColor * ambientIrradiance * (1.0 - waterFresnel) + envColor * waterFresnel * specOcc;
            if (abs(matExtendedSurface.w) > 0.001) {
                vec3 anisoT = worldTangent.xyz - normal * dot(normal, worldTangent.xyz);
                if (dot(anisoT, anisoT) <= 1e-6) {
                    vec3 refAxis = abs(normal.y) < 0.99 ? vec3(0.0, 1.0, 0.0) : vec3(1.0, 0.0, 0.0);
                    anisoT = cross(refAxis, normal);
                }
                anisoT = normalize(anisoT);
                directTerm = evaluateAnisotropicGgxDirect(normal, anisoT, viewDirection, lightDirection, diffuseBaseColor, metallic, roughness, f0, matExtendedSurface.w);
            } else {
                directTerm = evaluateGgxDirect(normal, viewDirection, lightDirection, diffuseBaseColor, metallic, roughness, f0);
            }
            if (matExtendedSurface.x > 0.001) {
                float sssWrap = clamp(matSubsurfaceProfile.w, 0.0, 1.0);
                vec3 sssTint = baseColor * clamp(matSubsurfaceProfile.rgb, vec3(0.0), vec3(1.0));
                float wrapNdotL = clamp((dot(normal, lightDirection) + sssWrap) / ((1.0 + sssWrap) * (1.0 + sssWrap)), 0.0, 1.0);
                vec3 backLight = normalize(-lightDirection + normal * (0.25 + 0.35 * sssWrap));
                float sssView = pow(clamp(dot(viewDirection, backLight), 0.0, 1.0), 3.0);
                directTerm += sssTint * (wrapNdotL * 0.45 + sssView * 0.65) * matExtendedSurface.x * (1.0 - metallic);
            }
            if (matExtendedSurface.y > 0.001) {
                float ccStrength = matExtendedSurface.y;
                float ccRough = clamp(matExtendedSurface.z, 0.04, 1.0);
                float ccNDotV = clamp(dot(geomNormal, viewDirection), 1e-4, 1.0);
                float ccF = fresnelSchlick(ccNDotV, vec3(0.04)).r * ccStrength;
                ambient *= (1.0 - ccF * 0.65);
                directTerm *= (1.0 - ccF * 0.65);
                vec3 ccReflDir = reflect(-viewDirection, geomNormal);
                vec3 ccEnv = sampleSpecularEnv(worldPosition, ccReflDir, ccRough, sunElevation, lightDirection, lightColor, lit) * sky;
                ambient += ccEnv * ccF * specOcc;
                directTerm += evaluateClearcoatDirect(geomNormal, viewDirection, lightDirection, ccRough) * ccStrength;
            }
        }
        // AAA Two-Sided Foliage (Unreal Engine TwoSidedFoliage / RDR2 / Ghost of Tsushima):
        // Decouple backlit subsurface transmission from hard binary self-shadowing so shaded canopy shells
        // glow with warm living chlorophyll translucency while deep baked canopy AO (color.r) preserves mass.
        vec3 backLightDir = normalize(-lightDirection + normal * 0.42);
        float backScatter = pow(clamp(dot(viewDirection, backLightDir), 0.0, 1.0), 2.6);
        float wrapRim = clamp(1.0 - nDotV, 0.0, 1.0);
        if (isTreeFoliage && !splat) {
            float canopyShell = clamp(color.r * 1.15, 0.24, 1.0);
            float canopyWrap = pow(clamp(dot(normal, lightDirection) * 0.5 + 0.5, 0.0, 1.0), 1.35);
            // Unshadowed/soft-shadowed leaf transmission: light passes through outer leaves even when lit == 0.
            float sssLit = mix(0.38, 1.0, lit) * canopyShell;
            vec3 sssTint = baseColor * vec3(1.14, 1.10, 0.74);
            foliageTransmission = sssTint * (backScatter * 0.66 + canopyWrap * 0.16) * sssLit;
            // Subtle waxy cuticle sky/sun rim sheen catches light off individual tilted leaves.
            float leafFresnel = pow(wrapRim, 3.2) * smoothstep(-0.15, 0.72, normal.y) * canopyShell;
            // Mostly leaf-coloured: a crown's rounded normals are grazing along its whole outline, which a white sheen would bleach.
            ambient += (shadow.skyAmbient.rgb * 0.28 + lightColor * (0.14 * lit)) * mix(baseColor, vec3(0.95, 0.98, 0.85), 0.10) * (leafFresnel * 0.42);
            // Soft inter-leaf bounce lifts harsh dark shadows without washing out interior AO depth.
            ambient *= mix(1.04, 1.18, canopyShell);
        } else if (splat || shaderPreset == 2) {
            // The plants that cover the ground glow too. Roughness alone must not decide it: plaster and cloth are as rough.
            directTerm += baseColor * (backScatter * (0.22 + 0.32 * wrapRim) * (1.0 - metallic) * smoothstep(0.68, 0.92, roughness));
        }
    } else if (!specularEnabled) {
        ambient = baseColor * 0.20;
#ifndef SMOKE_LEAN_OPAQUE
        if (lightProbeVolume.probes.length() > 0) {
            vec4 probeGi = sampleLightProbeVolume(trueWorldPos, normal);
            ambient = mix(ambient, baseColor * probeGi.rgb, probeGi.a);
        }
#endif
        directTerm = baseColor * max(dot(normal, lightDirection), 0.0) * 0.78;
    } else {
        float diffuse = max(dot(normal, lightDirection), 0.0);
        vec3 halfDirection = normalize(lightDirection + viewDirection);
        float specularPower = mix(128.0, 2.0, roughness * roughness);
        float specular = pow(max(dot(normal, halfDirection), 0.0), specularPower) * step(0.0, dot(normal, lightDirection));
        ambient = baseColor * mix(0.20, 0.16, metallic);
#ifndef SMOKE_LEAN_OPAQUE
        if (lightProbeVolume.probes.length() > 0) {
            vec4 probeGi = sampleLightProbeVolume(trueWorldPos, normal);
            ambient = mix(ambient, baseColor * probeGi.rgb * (1.0 - metallic), probeGi.a);
        }
#endif
        directTerm = baseColor * diffuse * (1.0 - metallic) * 0.78 + f0 * specular * 0.45;
    }

    float bakedAo = matPbrFlags.w > 0.5
        ? mix(1.0, useBindless ? texture(bindlessTextures[nonuniformEXT(aoTexIdx)], texCoord).r : texture(occlusionTexture, texCoord).r, matPbrParams.w)
        : 1.0;
    ambient *= bakedAo;
    if (shadow.skyAmbient.w > 0.5) {
        // Night shade floor: under the moon (a dim light bluer than it is red) faces turned away still take a faint cool
        // fill, so walls and props read blue instead of going black. Daylight and sunset are warmer or far brighter.
        vec3 key = shadow.lightColor.rgb;
        float moonlit = smoothstep(0.03, 0.10, key.b - key.r) * (1.0 - smoothstep(0.45, 0.80, dot(key, vec3(0.2126, 0.7152, 0.0722))));
        vec3 shadeFloor = shadow.skyAmbient.rgb * 0.75 + vec3(0.028, 0.040, 0.064);
        ambient = mix(ambient, max(ambient, max(baseColor, vec3(0.085, 0.10, 0.065)) * shadeFloor * bakedAo), moonlit);
    }

    vec3 emMap = matPbrFlags.y > 0.5
        ? (useBindless ? texture(bindlessTextures[nonuniformEXT(emTexIdx)], texCoord).rgb : texture(emissiveTexture, texCoord).rgb)
        : color.rgb;
    vec3 emissive = emMap * matEmissiveAlpha.rgb;

    // Soften hard binary shadow-map stripes inside dense foliage canopies while preserving cast shadow grounding.
    float effectiveLit = (isTreeFoliage && !splat) ? mix(0.22 * clamp(color.r * 1.15, 0.25, 1.0), 1.0, lit) : lit;
    vec3 shaded = ambient + (directTerm * effectiveLit + foliageTransmission) * lightColor + emissive;
    if (shaderPreset == 3) {
        // Sunlight through the thin crests, seen when looking toward the sun.
        float toward = pow(max(dot(-viewDirection, lightDirection), 0.0), 4.0);
        shaded += vec3(0.02, 0.11, 0.075) * lightColor * (toward * clamp((1.0 - normal.y) * 6.0, 0.0, 1.0) * effectiveLit * (1.0 - foamCoverage));
    }
    float rainGlint = 0.0;
    int localCount = min(int(shadow.localLightCount.x + 0.5), 256);
    if (localCount > 0) {
        bool clustered = localLightsClustered();
        uvec2 lightRange = clustered ? localLightClusterRange(worldPosition) : uvec2(0u, uint(localCount));
        if (lightRange.y > 0u) {
            bool localGgx = specularEnabled && shadow.skyAmbient.w > 0.5;
            vec3 diffuseScale = baseColor * ((specularEnabled ? (1.0 - metallic) : 1.0) * 0.78);
            if (SMOKE_SIMPLE_POINT_LIGHTS_ONLY != 0u || localLightsAllSimplePoints()) {
                if (!localGgx && shaderPreset != 5) {
                    vec3 pointAccum = vec3(0.0);
                    for (uint ci = 0u; ci < lightRange.y; ci++) {
                        uint lightIndex = clustered ? clusterGrid.indices[lightRange.x + ci] : ci;
                        vec4 posRangeSq = localLightData.pointLights[lightIndex].posRangeSq;
                        vec3 toLight = posRangeSq.xyz - surfacePosition;
                        float dist2 = dot(toLight, toLight);
                        if (dist2 <= 1e-6 || dist2 >= posRangeSq.w)
                            continue;
                        float nDotToLight = dot(normal, toLight);
                        if (nDotToLight <= 0.0)
                            continue;
                        vec4 colorInvRangeSq = localLightData.pointLights[lightIndex].colorInvRangeSq;
                        float invDist = inversesqrt(dist2);
                        float nDotL = nDotToLight * invDist;
                        float ratio2 = dist2 * colorInvRangeSq.w;
                        float window = 1.0 - ratio2 * ratio2;
                        float attenuation = (window * window) / (dist2 + 0.35);
                        if (attenuation <= minimumLocalAttenuation)
                            continue;
                        pointAccum += colorInvRangeSq.rgb * (attenuation * nDotL);
                    }
                    shaded += diffuseScale * pointAccum;
                } else {
                    float localNDotV = max(dot(normal, viewDirection), 1e-4);
                    float localAlpha = roughness * roughness;
                    float localAlpha2 = localAlpha * localAlpha;
                    float localK = (roughness + 1.0) * (roughness + 1.0) * 0.125;
                    float localG1V = localNDotV / (localNDotV * (1.0 - localK) + localK);
                    for (uint ci = 0u; ci < lightRange.y; ci++) {
                        uint lightIndex = clustered ? clusterGrid.indices[lightRange.x + ci] : ci;
                        vec4 posRangeSq = localLightData.pointLights[lightIndex].posRangeSq;
                        vec3 toLight = posRangeSq.xyz - surfacePosition;
                        float dist2 = dot(toLight, toLight);
                        if (dist2 <= 1e-6 || dist2 >= posRangeSq.w)
                            continue;
                        float nDotToLight = dot(normal, toLight);
                        if (nDotToLight <= 0.0 && shaderPreset != 5)
                            continue;
                        vec4 colorInvRangeSq = localLightData.pointLights[lightIndex].colorInvRangeSq;
                        float invDist = inversesqrt(dist2);
                        vec3 lDir = toLight * invDist;
                        float nDotL = nDotToLight * invDist;
                        float ratio2 = dist2 * colorInvRangeSq.w;
                        float window = 1.0 - ratio2 * ratio2;
                        float attenuation = (window * window) / (dist2 + 0.35);
                        if (attenuation <= minimumLocalAttenuation)
                            continue;
                        vec3 incident = colorInvRangeSq.rgb * attenuation;
                        if (shaderPreset == 5) {
                            scatterRain(incident, lDir, viewDirection, baseColor, shaded, rainGlint);
                            continue;
                        }
                        shaded += evaluateGgxDirectPrecomputed(
                            normal, viewDirection, lDir, nDotL, localNDotV,
                            localAlpha2, localK, localG1V, diffuseScale, f0) * incident;
                    }
                }
            } else if (SMOKE_SIMPLE_POINT_LIGHTS_ONLY == 0u) {
                float localNDotV = localGgx ? max(dot(normal, viewDirection), 1e-4) : 1.0;
                float localAlpha = roughness * roughness;
                float localAlpha2 = localAlpha * localAlpha;
                float localK = (roughness + 1.0) * (roughness + 1.0) * 0.125;
                float localG1V = localNDotV / (localNDotV * (1.0 - localK) + localK);
                for (uint ci = 0u; ci < lightRange.y; ci++) {
                    uint lightIndex = clustered ? clusterGrid.indices[lightRange.x + ci] : ci;
                    vec4 posRange = localLightData.lights[lightIndex].posRange;
                    vec3 toLight = posRange.xyz - surfacePosition;
                    float rangeSq = posRange.w * posRange.w;
                    float dist2 = dot(toLight, toLight);
                    if (dist2 <= 1e-6 || dist2 >= rangeSq)
                        continue;
                    float nDotToLight = dot(normal, toLight);
                    if (nDotToLight <= 0.0 && shaderPreset != 5)
                        continue;
                    float invDist = inversesqrt(dist2);
                    vec3 lDir = toLight * invDist;
                    float ratio2 = dist2 / rangeSq;
                    float window = clamp(1.0 - ratio2 * ratio2, 0.0, 1.0);
                    vec4 shadowMeta = localLightData.lights[lightIndex].shadowMeta;
                    float beamProfile = shadowMeta.y;
                    float attenuation;
                    if (beamProfile >= 1.5) {
                        float dist = dist2 * invDist;
                        float d = dist * 0.38 + 4.2;
                        attenuation = (window * window) / (d * d);
                    } else {
                        attenuation = (window * window) / (dist2 + 0.35);
                    }
                    vec4 colorInner = localLightData.lights[lightIndex].colorInner;
                    vec4 dirOuter = localLightData.lights[lightIndex].dirOuter;
                    if (beamProfile < 0.5) {
                        float outerCos = dirOuter.w;
                        if (outerCos > -0.99) {
                            float innerCos = colorInner.w;
                            float spotDot = dot(-lDir, dirOuter.xyz);
                            attenuation *= smoothstep(outerCos, innerCos, spotDot);
                        }
                    } else {
                        vec3 lightToFrag = -lDir;
                        float vz = dot(lightToFrag, dirOuter.xyz);
                        if (vz <= 1e-4) {
                            attenuation = 0.0;
                        } else {
                            vec3 spotRight = localLightData.lights[lightIndex].spotRight.xyz;
                            vec3 spotUp = localLightData.lights[lightIndex].spotUp.xyz;
                            float vx = dot(lightToFrag, spotRight) / vz;
                            float vy = dot(lightToFrag, spotUp) / vz;
                            float tanInnerX = max(colorInner.w, 1e-4);
                            float tanOuterX = max(dirOuter.w, tanInnerX + 1e-4);
                            float tanInnerY = max(shadowMeta.z, 1e-4);
                            float tanOuterY = max(shadowMeta.w, tanInnerY + 1e-4);
                            if (beamProfile >= 1.5) {
                                float vertScaleOut = vy >= 0.0 ? min(tanOuterY, 0.16) : tanOuterY;
                                float vertScaleIn = vy >= 0.0 ? min(tanInnerY, 0.06) : tanInnerY;
                                float dOut = length(vec2(vx / tanOuterX, vy / vertScaleOut));
                                float dIn = length(vec2(vx / tanInnerX, vy / vertScaleIn));
                                float innerRatio = clamp(dOut / max(dIn, 1e-6), 0.0, 0.999);
                                float angular = 1.0 - smoothstep(innerRatio, 1.0, dOut);
                                // Automotive low-beam: crisp horizon cutoff above optical axis, gentle foreground spill taper below.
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
                    if (attenuation <= minimumLocalAttenuation)
                        continue;
                    if (shadowMeta.x >= -0.5) {
                        int spotSlot = clamp(int(shadowMeta.x + 0.5), 0, 7);
                        attenuation *= sampleLocalSpotShadow(spotSlot, surfacePosition, geomNormal);
                        if (attenuation <= minimumLocalAttenuation)
                            continue;
                    }
                    vec3 incident = colorInner.rgb * attenuation;
                    if (shaderPreset == 5) {
                        scatterRain(incident, lDir, viewDirection, baseColor, shaded, rainGlint);
                        continue;
                    }
                    float nDotL = nDotToLight * invDist;
                    vec3 localTerm = localGgx
                        ? evaluateGgxDirectPrecomputed(normal, viewDirection, lDir, nDotL, localNDotV,
                            localAlpha2, localK, localG1V, diffuseScale, f0)
                        : diffuseScale * nDotL;
                    shaded += localTerm * incident;
                }
            }
        }
    }
    if (shadow.fogDistances.w > 0.5) {
        float distanceToEye = length(inViewDirection) * shadow.fogDistances.z;
        float fog = smokeFogAmount(shadow.fogDistances, distanceToEye);
        if (shadow.atmosphereParams.x > 0.0) {
            // Integrate a linear density ramp below the fog plane along the entire view ray.
            // When it crosses the plane only the submerged triangular segment contributes.
            float surfaceDepth = shadow.groundAmbient.w - worldPosition.y;
            float eyeDepth = surfaceDepth - inViewDirection.y;
            float positiveDepth = max(surfaceDepth, 0.0) + max(eyeDepth, 0.0);
            float span = abs(inViewDirection.y);
            float meanDepth = 0.5 * positiveDepth * min(1.0, positiveDepth / max(span, 1e-6));
            float opticalDepth = meanDepth * shadow.fogDistances.z * shadow.atmosphereParams.x;
            float heightMist = (1.0 - exp(-opticalDepth)) * smoothstep(2.0, max(shadow.fogDistances.y, 2.001), distanceToEye);
            fog = clamp(max(fog, heightMist * 0.75), 0.0, 1.0);
        }
        shaded = mix(shaded, smokeAirColor(shadow.fogColor, -viewDirection, lightDirection, lightColor), smokeAirShare(fog));
#ifndef SMOKE_LEAN_OPAQUE
        if (shadow.rainWeather.x > 0.0) {
            // Distance through the footprint between the camera and this fragment. This also veils hills behind a cell.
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
#endif
    }
#ifndef SMOKE_LEAN_OPAQUE
    float outAlpha = isAlphaBlend ? clamp(baseAlpha * color.a, 0.0, 1.0) : 1.0;
    if (shaderPreset == 5 && isAlphaBlend)
        outAlpha = min(outAlpha * (1.0 + 0.18 * smoothstep(0.04, 0.8, rainGlint)), 1.0);
    if (shaderPreset == 3 && isAlphaBlend)
        outAlpha *= waterOpacity;
    // Soft volumes (surfaceFlags.y) fade toward their silhouette, where the view grazes the surface.
    if (matSurfaceFlags.y > 0.5)
        outAlpha *= smoothstep(0.05, 0.75, abs(dot(normal, viewDirection)));
    if (isAlphaBlend && softParticleDistance > 0.0)
        outAlpha *= softParticleFade(softParticleDistance);
    if (shaderPreset == 3 && shadow.waveTime.y > 1.5 && abs(texCoord.y + 4096.0) < 0.25) {
        float thickness = waterThickness(gl_FragCoord.xy);
        float transmission = (1.0 - foamCoverage) * (1.0 - waterFresnel) * exp(-0.66 * thickness);
        float edge = smoothstep(0.0, 0.13, waterDepth);
        shaded = mix(shaded, transmittedScene(normal, viewDirection, thickness), transmission);
        outAlpha = edge;
    }
    bool isTransmissive = shaderPreset != 3 && matTransmissionProfile.w > 0.001;
    if (isTransmissive) {
        float transmission = clamp(matTransmissionProfile.w, 0.0, 1.0) * (1.0 - metallic);
        float glassNDotV = clamp(dot(normal, viewDirection), 1e-4, 1.0);
        float glassFresnel = fresnelSchlickRoughness(glassNDotV, vec3(dielectricF0), roughness).r;
        if (shadow.waveTime.y > 1.5) {
            vec3 refracted = transmittedGlass(normal, viewDirection, matTransmissionParams.x, matTransmissionParams.y, matTransmissionProfile.rgb);
            shaded += refracted * baseColor * transmission * (1.0 - glassFresnel);
            outAlpha = 1.0;
        } else {
            outAlpha = clamp(mix(1.0 - transmission, 1.0, glassFresnel) * outAlpha, 0.0, 1.0);
        }
    }
    outColor = vec4(max(shaded, vec3(0.0)), (isAlphaBlend || isTransmissive) ? outAlpha : temporalAlpha());
#else
    outColor = vec4(max(shaded, vec3(0.0)), temporalAlpha());
#endif
}
