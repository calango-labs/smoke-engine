#version 450

layout(location = 0) in vec4 inColor;
layout(location = 1) in vec2 inLocalUv;
layout(location = 2) in vec3 inWorldPos;
layout(location = 3) in vec4 inFlipbookUv;
layout(location = 4) flat in float inFlipbookBlend;

layout(location = 0) out vec4 outColor;

layout(std140, set = 0, binding = 0) uniform GpuParticleUniforms {
    vec4 originRadius;
    vec4 baseDirSpread;
    vec4 gravityDrag;
    vec4 speedLife;
    vec4 startColorScale;
    vec4 endColorScale;
    vec4 opacitySoftFlags;
    vec4 simParams;
    vec4 burstOriginScale;
    vec4 burstMeta;
    vec4 flipbookParams;
} params;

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
} shadow;

layout(set = 1, binding = 13) uniform sampler2D opaqueScene[2];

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

void main() {
    vec2 centered = inLocalUv * 2.0 - 1.0;
    float r2 = dot(centered, centered);
    if (r2 >= 1.0)
        discard;

    float radial = 1.0 - r2;
    float puff = radial * radial;

    float alpha = inColor.a * puff;
    float softDistance = params.opacitySoftFlags.z;
    if (softDistance > 0.0 && shadow.waveTime.y > 1.5) {
        float z = texelFetch(opaqueScene[1], ivec2(gl_FragCoord.xy), 0).r;
        float sceneViewZ = scene.projection.w / min(z - scene.projection.z, -1e-6);
        float fragViewZ = 1.0 / max(gl_FragCoord.w, 1e-6);
        float depthDeltaMeters = max(0.0, (sceneViewZ - fragViewZ) / max(scene.modelScale, 1e-4));
        alpha *= smoothstep(0.0, softDistance, depthDeltaMeters);
    }

    if (alpha <= 1e-4)
        discard;

    vec3 rgb = inColor.rgb;
    if (shadow.fogDistances.w > 0.5 && params.opacitySoftFlags.w < 0.5) {
        vec3 eye = vec3(scene.eyeX, scene.eyeY, scene.eyeZ);
        float distMeters = length(inWorldPos - eye) * shadow.fogDistances.z;
        float fog = clamp((distMeters - shadow.fogDistances.x) / max(shadow.fogDistances.y - shadow.fogDistances.x, 1e-3), 0.0, 1.0);
        rgb = mix(rgb, shadow.fogColor.rgb, fog * 0.75);
    }

    outColor = vec4(max(rgb, vec3(0.0)), clamp(alpha, 0.0, 1.0));
}
