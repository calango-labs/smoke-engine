// Public surface shader contract for custom Smoke Engine material fragment shaders.
// Compile offline to SPIR-V (Vulkan 1.3) with:
//   glslc -I src/Smoke.Graphics.Vulkan/Shaders/public -fshader-stage=frag my_surface.frag -o my_surface.frag.spv
//
// Custom shaders share the scene pipeline layout (set 0 material, set 1 scene/shadows/opaque snapshot,
// push constants SceneConstants) and can reuse the helpers below for lighting, fog, and refraction.

#ifndef SMOKE_SURFACE_GLSL
#define SMOKE_SURFACE_GLSL

layout(location = 0) in vec4 color;
layout(location = 1) in vec3 worldPosition;
layout(location = 2) in vec3 worldNormal;
layout(location = 3) in vec3 deformation;
layout(location = 4) in vec2 texCoord;
layout(location = 5) in vec4 worldTangent;
layout(location = 6) in vec3 inInstanceTint;
layout(location = 7) flat in int inBindlessMaterialId;
layout(location = 8) flat in float motionIndex;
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
    vec4 baseColorFactor;
    vec4 emissiveAlpha;
    vec4 pbrParams;
    vec4 pbrFlags;
    vec4 surfaceFlags;
    vec4 splatControl;
    vec4 foliagePalette[4];
    vec4 splatMeters[2];
    vec4 extendedSurface;
    vec4 subsurfaceProfile;
    vec4 transmissionProfile;
    vec4 transmissionParams;
    vec4 customParams[4];
} material;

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
    vec4 cloudShadowMap;
    vec4 surfaceWetness;
    vec4 rainOcclusion;
    vec4 reflectionEye;
    vec4 reflectionCenter;
    vec4 reflectionFocal;
} shadow;

layout(set = 1, binding = 6) uniform samplerCube prefilteredSkyCube;
layout(set = 1, binding = 12) uniform sampler2D reflectionHistory[2];
layout(set = 1, binding = 13) uniform sampler2D opaqueScene[2];

#include "smoke_atmosphere.glsl"
#include "smoke_reflections.glsl"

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

// The vertex shader exports positions relative to the camera target, scaled for preview.
vec3 smokeWorldPosition() {
    return worldPosition / scene.modelScale + vec3(scene.modelCenterX, scene.modelCenterY, scene.modelCenterZ);
}

vec3 smokeCameraPosition() {
    return vec3(scene.eyeX, scene.eyeY, scene.eyeZ);
}

vec3 smokeViewDirection() {
    return normalize(smokeCameraPosition() - worldPosition);
}

float smokeTime() {
    return shadow.waveTime.x > 0.0 ? shadow.waveTime.x : shadow.localLightCount.y;
}

vec2 smokeScreenUv() {
    return gl_FragCoord.xy / max(shadow.waveTime.zw, vec2(1.0));
}

// Only the active rectangle is copied into the maximum-size snapshot. Clamp to texel
// centers so filtering at its edges cannot blend in data from a previous frame.
vec2 smokeOpaqueUv(vec2 screenUv) {
    vec2 activeSize = max(shadow.waveTime.zw, vec2(1.0));
    vec2 pixel = clamp(screenUv * activeSize, vec2(0.5), activeSize - 0.5);
    return pixel / vec2(textureSize(opaqueScene[0], 0));
}

// Requires MaterialShaderDescription.ReadsOpaqueScene = true.
vec3 smokeSampleOpaqueScene(vec2 screenUv) {
    return texture(opaqueScene[0], smokeOpaqueUv(screenUv)).rgb;
}

// Requires MaterialShaderDescription.ReadsOpaqueScene = true.
float smokeSampleOpaqueDepth(vec2 screenUv) {
    return texture(opaqueScene[1], smokeOpaqueUv(screenUv)).r;
}

vec3 smokeSimpleLitColor(vec3 baseColor, vec3 normal, vec3 viewDir, float roughness) {
    vec3 n = normalize(normal);
    vec3 l = normalize(shadow.lightDirection.xyz);
    vec3 h = normalize(l + viewDir);
    float ndl = max(dot(n, l), 0.0);
    float hemi = clamp(n.y * 0.5 + 0.5, 0.0, 1.0);
    vec3 ambient = shadow.skyAmbient.w > 0.5
        ? mix(shadow.groundAmbient.rgb, shadow.skyAmbient.rgb, hemi)
        : vec3(0.25);
    float shininess = mix(128.0, 8.0, clamp(roughness, 0.0, 1.0));
    float spec = pow(max(dot(n, h), 0.0), shininess) * ndl;
    return baseColor * (ambient + shadow.lightColor.rgb * ndl) + shadow.lightColor.rgb * spec * 0.5;
}

// The distance fog of the scene. distanceFromCamera is in scene units, as in length(smokeCameraPosition() - worldPosition).
vec3 smokeSceneFog(vec3 shadedColor, float distanceFromCamera) {
    if (shadow.fogDistances.w < 0.5)
        return shadedColor;
    float fog = smokeFogAmount(shadow.fogDistances, distanceFromCamera * shadow.fogDistances.z);
    vec3 air = smokeAirColor(shadow.fogColor, -smokeViewDirection(), normalize(shadow.lightDirection.xyz), shadow.lightColor.rgb);
    return mix(shadedColor, air, smokeAirShare(fog));
}

// What a mirror ray leaving this surface sees: the prefiltered sky, replaced by the scene and its clouds wherever last frame's
// image holds what the ray meets. maxDistance is in metres; 60 suits floors and props, several hundred a lake.
vec3 smokeReflection(vec3 direction, float roughness, float maxDistance) {
    vec3 sky = textureLod(prefilteredSkyCube, direction, clamp(roughness, 0.0, 1.0) * 4.0).rgb;
    vec4 traced = smokeTraceReflection(smokeWorldPosition() + vec3(0.0, 0.05, 0.0), direction, roughness, maxDistance);
    return mix(sky, traced.rgb, traced.a);
}

// Depth of the opaque hit behind this fragment, in metres along the camera axis.
// Requires MaterialShaderDescription.ReadsOpaqueScene = true.
float smokeOpaqueThickness(vec2 screenUv) {
    float z = smokeSampleOpaqueDepth(screenUv);
    float viewZ = scene.projection.w / min(z - scene.projection.z, -1e-6);
    return max(0.0, (viewZ - 1.0 / gl_FragCoord.w) * shadow.fogDistances.z);
}

// Encodes the temporal alpha expected by Smoke's TAA resolve pass.
float smokeOutputAlpha() {
    if (motionIndex > 1.0 || (motionIndex == 1.0 && all(equal(deformation, vec3(0.0)))))
        return motionIndex;
    vec3 shift = deformation * gl_FragCoord.w;
    if (motionIndex < -1.0 || any(greaterThan(abs(shift), vec3(225.0 / 4096.0))))
        return -65504.0;
    uvec3 q = uvec3(round(sign(shift) * sqrt(abs(shift) * 4096.0)) + 15.0);
    return unpackHalf2x16(0x8400u + q.x + 31u * (q.y + 31u * q.z)).x;
}

#endif
