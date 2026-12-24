#version 450

layout(location = 0) in vec4 color;
layout(location = 2) in vec3 worldNormal;
layout(location = 4) in vec2 texCoord;
layout(location = 6) in vec3 inInstanceTint;
layout(location = 7) flat in int inBindlessMaterialId;
layout(location = 8) flat in float motionIndex;
layout(location = 3) in vec3 deformation;
layout(location = 13) in vec4 inDeformLocal;
layout(location = 0) out vec4 outColor;

layout(set = 0, binding = 0) uniform sampler2D baseColorTexture;
layout(std140, set = 0, binding = 5) uniform MaterialUniforms {
    vec4 baseColorFactor;
    vec4 emissiveAlpha;
} material;

void main() {
    vec4 tex = texture(baseColorTexture, texCoord);
    float alpha = tex.a * material.baseColorFactor.a;
    if (material.emissiveAlpha.w >= 0.0 && alpha < material.emissiveAlpha.w)
        discard;
    float nLenSq = dot(worldNormal, worldNormal);
    vec3 n = nLenSq > 1e-12 ? worldNormal * inversesqrt(nLenSq) : vec3(0.0, 1.0, 0.0);
    float ndl = max(dot(n, normalize(vec3(0.4, 0.85, 0.35))), 0.0);
    vec3 albedo = tex.rgb * material.baseColorFactor.rgb * color.rgb * inInstanceTint;
    outColor = vec4(albedo * (0.35 + 0.65 * ndl), alpha * color.a);
}
