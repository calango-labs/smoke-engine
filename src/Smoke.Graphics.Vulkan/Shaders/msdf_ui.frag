#version 450

layout(location = 0) in vec2 inUv;
layout(location = 1) in vec2 inLocalPx;
layout(location = 2) flat in vec2 inSizePx;
layout(location = 3) flat in vec4 inColor;
layout(location = 4) flat in vec4 inBorderColor;
layout(location = 5) flat in vec4 inParams;

layout(location = 0) out vec4 outColor;

layout(set = 0, binding = 0) uniform sampler2D fontAtlasHeader;
layout(set = 0, binding = 1) uniform sampler2D fontAtlasBody;
layout(set = 0, binding = 2) uniform sampler2D fontAtlasTabular;
layout(set = 0, binding = 3) uniform sampler2D hudIconAtlas;

layout(set = 0, binding = 4) uniform sampler2D uiImage;
layout(set = 0, binding = 5) uniform sampler2D uiSpriteAtlas;

float median(float r, float g, float b) {
    return max(min(r, g), min(max(r, g), b));
}

void main() {
    // Compute derivatives in uniform control flow before branching between panel and MSDF glyph paths.
    vec2 ddx = dFdx(inUv);
    vec2 ddy = dFdy(inUv);
    vec2 uvGrad = abs(ddx) + abs(ddy);

    if (inParams.x > 2.5) {
        vec4 texel = textureGrad(uiSpriteAtlas, inUv, ddx, ddy);
        vec4 col = texel * inColor;
        if (col.a <= 0.001)
            discard;
        outColor = col;
        return;
    }

    if (inParams.x > 1.5) {
        // UVs outside the world are empty even when the sampler clamps at the image edge.
        bool insideImage = all(greaterThanEqual(inUv, vec2(0.0))) && all(lessThanEqual(inUv, vec2(1.0)));
        vec4 terrain = insideImage ? textureGrad(uiImage, inUv, ddx, ddy) : inBorderColor;
        float edge = inParams.y > 0.5
            ? 0.5 * inSizePx.x - length(inLocalPx - 0.5 * inSizePx)
            : min(min(inLocalPx.x, inSizePx.x - inLocalPx.x), min(inLocalPx.y, inSizePx.y - inLocalPx.y));
        outColor = mix(inBorderColor, terrain, smoothstep(inParams.z - 0.5, inParams.z + 0.5, edge));
        if (inParams.y > 0.5)
            outColor.a *= smoothstep(0.0, 1.0, edge);
        return;
    }

    if (inParams.x < 0.5) {
        float border = max(inParams.z, 0.0);
        if (border <= 0.0) {
            if (inColor.a <= 0.001)
                discard;
            outColor = inColor;
            return;
        }

        float distEdge = min(min(inLocalPx.x, inSizePx.x - inLocalPx.x),
                             min(inLocalPx.y, inSizePx.y - inLocalPx.y));
        float interiorMask = smoothstep(border - 0.5, border + 0.5, distEdge);
        vec4 col = mix(inBorderColor, inColor, interiorMask);
        if (col.a <= 0.001)
            discard;
        outColor = col;
        return;
    }

    int role = int(inParams.y + 0.5);
    vec3 msd;
    vec2 atlasSize;
    if (role == 0) {
        msd = textureGrad(fontAtlasHeader, inUv, ddx, ddy).rgb;
        atlasSize = vec2(textureSize(fontAtlasHeader, 0));
    } else if (role == 1) {
        msd = textureGrad(fontAtlasBody, inUv, ddx, ddy).rgb;
        atlasSize = vec2(textureSize(fontAtlasBody, 0));
    } else if (role == 2) {
        msd = textureGrad(fontAtlasTabular, inUv, ddx, ddy).rgb;
        atlasSize = vec2(textureSize(fontAtlasTabular, 0));
    } else {
        msd = textureGrad(hudIconAtlas, inUv, ddx, ddy).rgb;
        atlasSize = vec2(textureSize(hudIconAtlas, 0));
    }

    float sd = median(msd.r, msd.g, msd.b);
    vec2 unitRange = vec2(max(inParams.z, 1.0)) / max(atlasSize, vec2(1.0));
    vec2 screenTexSize = vec2(1.0) / max(uvGrad, vec2(1e-6));
    float screenPxRange = max(0.5 * dot(unitRange, screenTexSize), 1.0);
    float screenPxDistance = screenPxRange * (sd - 0.5);
    float alpha = clamp(screenPxDistance + 0.5, 0.0, 1.0);
    if (alpha <= 0.001)
        discard;

    outColor = vec4(inColor.rgb, inColor.a * alpha);
}
