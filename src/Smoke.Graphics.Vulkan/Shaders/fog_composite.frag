#version 450
#extension GL_GOOGLE_include_directive : require
#include "fog-common.glsl"

layout(location = 0) in vec2 uv;
// scene * a + rgb. Alpha writes are masked off because scene alpha carries the motion index.
layout(location = 0) out vec4 outColor;

layout(set = 0, binding = 8) uniform sampler3D integrated;
layout(set = 0, binding = 9) uniform sampler2D sceneDepth;

void main() {
    float depth = texelFetch(sceneDepth, ivec2(gl_FragCoord.xy), 0).r;
    vec3 viewRay = fogViewRay(uv);
    bool sky = depth >= 1.0;
    float distanceMetres = sky ? fog.forward.w : fog.depthParams.y / (depth - fog.depthParams.x) * length(viewRay) * fog.depthParams.z;
    // Slice k holds the integral up to its far edge, which sits half a slice past its centre.
    float w = fogSliceCoordinate(distanceMetres) - 0.5 / float(FOG_DEPTH);
    // Geometry nearer than the first slice, a few centimetres deep, takes all of it.
    vec4 volume = textureLod(integrated, vec3(uv, max(w, 0.5 / float(FOG_DEPTH))), 0.0);
    float share = sky ? fog.frame.z : 1.0;
    outColor = vec4(volume.rgb * share, mix(1.0, volume.a, share));
}
