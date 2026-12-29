#version 450

struct GpuParticle {
    vec4 posAge;
    vec4 velLife;
    vec4 meta;
};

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

layout(std430, set = 0, binding = 1) readonly buffer ParticleStateBuffer {
    GpuParticle particles[];
};

layout(std430, set = 0, binding = 2) readonly buffer AliveIndexBuffer {
    uint aliveIndices[];
};

layout(std140, set = 1, binding = 1) uniform SceneJitter {
    mat4 sceneToShadow[4];
    vec4 wind;
    vec4 jitter;
} sceneUniforms;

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

layout(location = 0) out vec4 outColor;
layout(location = 1) out vec2 outLocalUv;
layout(location = 2) out vec3 outWorldPos;
layout(location = 3) out vec4 outFlipbookUv; // xy = frame A UV, zw = frame B UV
layout(location = 4) flat out float outFlipbookBlend;

const vec2 QUAD_CORNERS[6] = vec2[](
    vec2(-0.5, -0.5),
    vec2( 0.5, -0.5),
    vec2( 0.5,  0.5),
    vec2(-0.5, -0.5),
    vec2( 0.5,  0.5),
    vec2(-0.5,  0.5)
);

const vec2 QUAD_UVS[6] = vec2[](
    vec2(0.0, 1.0),
    vec2(1.0, 1.0),
    vec2(1.0, 0.0),
    vec2(0.0, 1.0),
    vec2(1.0, 0.0),
    vec2(0.0, 0.0)
);

void main() {
    uint particleIdx = aliveIndices[gl_InstanceIndex];
    GpuParticle p = particles[particleIdx];

    float life = max(p.velLife.w, 1e-4);
    float t = clamp(p.posAge.w / life, 0.0, 1.0);
    float scale = mix(params.startColorScale.w, params.endColorScale.w, t) * p.meta.y;
    vec3 rgb = mix(params.startColorScale.rgb, params.endColorScale.rgb, t);
    float alpha = mix(params.opacitySoftFlags.x, params.opacitySoftFlags.y, t);

    vec3 center = vec3(scene.modelCenterX, scene.modelCenterY, scene.modelCenterZ);
    vec3 particleScenePos = (p.posAge.xyz - center) * scene.modelScale;

    vec3 eye = vec3(scene.eyeX, scene.eyeY, scene.eyeZ);
    vec3 forward = normalize(-eye);
    vec3 camRight = normalize(cross(forward, vec3(0.0, 1.0, 0.0)));
    vec3 camUp = cross(camRight, forward);

    vec2 corner = QUAD_CORNERS[gl_VertexIndex];
    float c = cos(p.meta.x);
    float s = sin(p.meta.x);
    vec2 rotated = vec2(corner.x * c - corner.y * s, corner.x * s + corner.y * c) * (scale * scene.modelScale);

    vec3 scenePos = particleScenePos + camRight * rotated.x + camUp * rotated.y;
    vec3 relPos = scenePos - eye;
    float depth = dot(relPos, forward);

    gl_Position = vec4(
        dot(relPos, camRight) * scene.projection.x,
        -dot(relPos, camUp) * scene.projection.y,
        depth * scene.projection.z + scene.projection.w,
        depth);
    gl_Position.xy += sceneUniforms.jitter.xy * gl_Position.w;

    vec2 uv = QUAD_UVS[gl_VertexIndex];
    outLocalUv = uv;
    outWorldPos = scenePos;
    outColor = vec4(rgb, alpha);

    uint fbCols = max(uint(params.burstMeta.z + 0.5), 1u);
    uint fbRows = max(uint(params.burstMeta.w + 0.5), 1u);
    if (fbCols > 1u || fbRows > 1u) {
        float frameCount = max(params.flipbookParams.x, 1.0);
        float fps = params.flipbookParams.y;
        uint fbFlags = uint(params.flipbookParams.z + 0.5);
        bool loop = (fbFlags & 1u) != 0u;
        bool blendFrames = (fbFlags & 2u) != 0u;
        float rawFrame = fps > 0.0
            ? p.meta.z + p.posAge.w * fps
            : p.meta.z + t * max(frameCount - 1.0, 0.0);
        rawFrame = loop ? mod(rawFrame, frameCount) : clamp(rawFrame, 0.0, max(frameCount - 1.0, 0.0));
        uint frameA = min(uint(floor(rawFrame)), uint(frameCount) - 1u);
        uint frameB = frameA + 1u;
        if (frameB >= uint(frameCount))
            frameB = loop ? 0u : frameA;
        vec2 grid = vec2(float(fbCols), float(fbRows));
        vec2 cellA = vec2(float(frameA % fbCols), float(frameA / fbCols));
        vec2 cellB = vec2(float(frameB % fbCols), float(frameB / fbCols));
        outFlipbookUv = vec4((cellA + uv) / grid, (cellB + uv) / grid);
        outFlipbookBlend = (blendFrames && frameB != frameA) ? fract(rawFrame) : 0.0;
    } else {
        outFlipbookUv = vec4(uv, uv);
        outFlipbookBlend = 0.0;
    }
}
