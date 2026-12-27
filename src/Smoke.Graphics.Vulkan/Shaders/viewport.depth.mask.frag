#version 450
#extension GL_GOOGLE_include_directive : require

layout(location = 0) in vec4 color;
layout(location = 4) in vec2 texCoord;
layout(location = 7) flat in int inBindlessMaterialId;
layout(location = 8) flat in float motionIndex;
layout(location = 3) in vec3 deformation;
layout(location = 5) in vec4 worldTangent;
// Octahedral impostors blend three views (applyImpostor in viewport.vert); the alpha test matches viewport.frag's.
layout(location = 9) flat in vec4 impostorCellsAB;
layout(location = 10) flat in vec4 impostorCellCWeights;
layout(location = 11) in vec4 impostorUvBC;
layout(location = 12) flat in vec4 impostorEyeViews;
layout(location = 13) in vec4 inDeformLocal;

vec2 impostorCellUv(vec2 uv, vec2 cell) {
    return clamp(uv, (cell + 0.002) / impostorEyeViews.w, (cell + 0.998) / impostorEyeViews.w);
}

layout(set = 0, binding = 0) uniform sampler2D baseColorTexture;
layout(set = 0, binding = 2) uniform sampler2D metallicRoughnessTexture;
layout(std140, set = 0, binding = 5) uniform MaterialUniforms {
    vec4 baseColorFactor;
    vec4 emissiveAlpha;
    vec4 pbrParams;
    vec4 pbrFlags;
    vec4 surfaceFlags;
} material;
// The start of viewport.frag's SceneUniforms.
layout(std140, set = 1, binding = 1) uniform SceneUniforms {
    mat4 sceneToShadow[4];
    vec4 wind;
    vec4 jitter;
    vec4 previousWind;
    vec4 wave[4];
    vec4 waveTime;
} shadow;
#include "viewport/stochastic-fade.glsl"
float interleavedGradientNoise(vec2 screenPos) {
    vec3 magic = vec3(0.06711056, 0.00583715, 52.9829189);
    return fract(magic.z * fract(dot(screenPos, magic.xy)));
}

// viewport.frag's impostorBarkCoverage.
int impostorBarkCoverage(float alpha) {
    float noise = interleavedGradientNoise(gl_FragCoord.xy);
    int count = clamp(int(alpha * 4.0 + noise), 0, 4);
    int start = int(fract(noise * 7.31) * 4.0);
    int run = (15 >> (4 - count)) << start;
    return int(uint((run | (run >> 4)) & 15) * 0x11111111u);
}

vec4 sampleImpostor(sampler2D atlas, vec3 w) {
    return texture(atlas, impostorCellUv(texCoord, impostorCellsAB.xy)) * w.x
        + texture(atlas, impostorCellUv(impostorUvBC.xy, impostorCellsAB.zw)) * w.y
        + texture(atlas, impostorCellUv(impostorUvBC.zw, impostorCellCWeights.xy)) * w.z;
}

void main() {
    gl_SampleMask[0] = -1;
    if (material.emissiveAlpha.w >= 0.0) {
        float textureAlpha = texture(baseColorTexture, texCoord).a;
        float cutoff = material.emissiveAlpha.w;
        bool bark = false;
        if (worldTangent.w > 1.5) {
            vec3 w = vec3(impostorCellCWeights.zw, max(1.0 - impostorCellCWeights.z - impostorCellCWeights.w, 0.0));
            textureAlpha = sampleImpostor(baseColorTexture, w).a;
            // viewport.frag's isTreeFoliage: the bark takes alpha to coverage.
            bark = !(int(material.pbrFlags.z + 0.5) == 1
                || (material.surfaceFlags.w > 0.5 && sampleImpostor(metallicRoughnessTexture, w).r > 0.5));
        }
        float baseAlpha = textureAlpha * material.baseColorFactor.a;
        if (bark) {
            int coverage = impostorBarkCoverage(baseAlpha);
            if (coverage == 0)
                discard;
            gl_SampleMask[0] = coverage;
        } else if (baseAlpha < cutoff) {
            discard;
        }
    }
    if (color.a < 0.999) {
        if (color.a <= stochasticFadeThreshold(ivec2(gl_FragCoord.xy), shadow.jitter.x, shadow.waveTime.z))
            discard;
    }
}
