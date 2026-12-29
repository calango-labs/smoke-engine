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

layout(push_constant) uniform WorldUIPushConstants {
    mat4 pixelToClip;
    vec4 colorScale;
} ui;

// Counter-clockwise in Vulkan Y-down clip space when viewed from local +Z (front face).
const vec2 corners[6] = vec2[](
    vec2(0.0, 0.0), vec2(0.0, 1.0), vec2(1.0, 0.0),
    vec2(0.0, 1.0), vec2(1.0, 1.0), vec2(1.0, 0.0)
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
    // Row-vector System.Numerics matrices read as column-major mat4 are their transposes, so M * v applies v * M.
    gl_Position = ui.pixelToClip * vec4(pixel, 0.0, 1.0);

    outUv = mix(inUvRect.xy, inUvRect.zw, corner);
    vec2 sizePx = max(inRectPx.zw - inRectPx.xy, vec2(0.0));
    outLocalPx = sizePx * corner;
    outSizePx = sizePx;
    outColor = vec4(inColor.rgb * ui.colorScale.rgb, inColor.a * ui.colorScale.a);
    outBorderColor = vec4(inBorderColor.rgb * ui.colorScale.rgb, inBorderColor.a * ui.colorScale.a);
    outParams = inParams;
}
