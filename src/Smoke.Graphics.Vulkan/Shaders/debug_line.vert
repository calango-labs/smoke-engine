#version 450

layout(location = 0) in vec3 inPosition;
layout(location = 1) in vec4 inColor;
layout(location = 0) out vec4 fragColor;

layout(push_constant) uniform DebugLinePush {
    mat4 worldToClip;
} pc;

void main() {
    // Row-vector System.Numerics matrices read as column-major mat4 are their transposes, so M * v applies v * M.
    gl_Position = pc.worldToClip * vec4(inPosition, 1.0);
    fragColor = vec4(pow(inColor.rgb, vec3(2.2)), inColor.a);
}
