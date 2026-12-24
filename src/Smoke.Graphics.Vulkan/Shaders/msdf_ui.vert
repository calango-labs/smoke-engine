#version 450

layout(location = 0) in vec4 inRectPx;
layout(location = 1) in vec4 inUvRect;
layout(location = 2) in vec4 inColor;
layout(location = 3) in vec4 inBorderColor;
layout(location = 4) in vec4 inParams;

layout(location = 0) out vec2 outUv;
layout(location = 1) out vec2 outLocalPx;
layout(location = 2) flat out vec2 outSizePx;
layout(location = 3) flat out vec4 outColor;
layout(location = 4) flat out vec4 outBorderColor;
layout(location = 5) flat out vec4 outParams;

layout(push_constant) uniform UIPushConstants {
    vec2 pixelToClip;
} ui;

const vec2 corners[6] = vec2[](
    vec2(0.0, 0.0), vec2(1.0, 0.0), vec2(0.0, 1.0),
    vec2(0.0, 1.0), vec2(1.0, 0.0), vec2(1.0, 1.0)
);

void main() {
    vec2 corner = corners[gl_VertexIndex];
    vec2 pixel = mix(inRectPx.xy, inRectPx.zw, corner);
    if (inParams.w != 0.0) {
        vec2 center = 0.5 * (inRectPx.xy + inRectPx.zw);
        float c = cos(inParams.w);
        float s = sin(inParams.w);
        pixel = center + mat2(c, s, -s, c) * (pixel - center);
    }
    gl_Position = vec4(pixel * ui.pixelToClip - 1.0, 0.0, 1.0);

    outUv = mix(inUvRect.xy, inUvRect.zw, corner);
    vec2 sizePx = max(inRectPx.zw - inRectPx.xy, vec2(0.0));
    outLocalPx = sizePx * corner;
    outSizePx = sizePx;
    outColor = inColor;
    outBorderColor = inBorderColor;
    outParams = inParams;
}
