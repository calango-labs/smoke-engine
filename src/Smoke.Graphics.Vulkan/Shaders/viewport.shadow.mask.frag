#version 450

layout(location = 0) in vec2 texCoord;

layout(set = 0, binding = 0) uniform sampler2D baseColorTexture;
layout(std140, set = 0, binding = 5) uniform MaterialUniforms {
    vec4 baseColorFactor;
    vec4 emissiveAlpha;
    vec4 pbrParams;
    vec4 pbrFlags;
} material;

void main() {
    float alpha = texture(baseColorTexture, texCoord).a * material.baseColorFactor.a;
    if (material.emissiveAlpha.w >= 0.0 && alpha < material.emissiveAlpha.w)
        discard;
}
