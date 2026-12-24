#version 450

layout(location = 0) in vec4 bounds;
layout(location = 1) in vec4 color;
layout(location = 0) flat out vec4 rectangleColor;

layout(push_constant) uniform Overlay {
    vec2 pixelToClip;
} overlay;

const vec2 corners[6] = vec2[](
    vec2(0, 0), vec2(1, 0), vec2(0, 1),
    vec2(0, 1), vec2(1, 0), vec2(1, 1)
);

void main() {
    vec2 pixel = bounds.xy + bounds.zw * corners[gl_VertexIndex];
    gl_Position = vec4(pixel * overlay.pixelToClip - 1.0, 0.0, 1.0);
    rectangleColor = color;
}
