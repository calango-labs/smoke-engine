#version 450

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
        const float bayer4[16] = float[16](
             0.5 / 16.0,  8.5 / 16.0,  2.5 / 16.0, 10.5 / 16.0,
            12.5 / 16.0,  4.5 / 16.0, 14.5 / 16.0,  6.5 / 16.0,
             3.5 / 16.0, 11.5 / 16.0,  1.5 / 16.0,  9.5 / 16.0,
            15.5 / 16.0,  7.5 / 16.0, 13.5 / 16.0,  5.5 / 16.0
        );
        ivec2 cell = ivec2(gl_FragCoord.xy) & 3;
        if (color.a <= bayer4[cell.y * 4 + cell.x])
            discard;
    }
}
