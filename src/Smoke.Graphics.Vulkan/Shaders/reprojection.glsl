// Bindings, constants and motion shared by the temporal resolve (taa.comp) and the motion blur (motion_blur.comp).

layout(set = 0, binding = 0) uniform sampler2D currentTex;
layout(set = 0, binding = 1) uniform sampler2D historyTex;
layout(set = 0, binding = 2) uniform sampler2D depthTex;
layout(rgba16f, set = 0, binding = 3) uniform writeonly image2D dstHistory;

// R: metres along the view ray to the first cloud, 0 where there is none. Sampled at the scene UV scale.
layout(set = 0, binding = 5) uniform sampler2D cloudDistance;

layout(std430, set = 0, binding = 4) readonly buffer MotionTransforms {
    mat4 previousFromCurrent[];
};
layout(push_constant) uniform TaaComputeConstants {
    vec4 eye;
    vec4 center; // w: 1 when the history is valid
    vec4 prevEye;
    vec4 prevCenter; // w: history feedback of the resolve, or the share of the frame's motion the blur's shutter sees
    vec4 projection;
    vec4 historyFocalAndTexel;
    vec4 uvScales;
    vec4 dstBounds; // xy: active viewport extent in pixels, z: rigid motion transforms, w: 1 when HDR alpha holds motion codes (single sample) + 2 when cloudDistance is current
} pc;

void basis(vec3 eye, out vec3 forward, out vec3 right, out vec3 up) {
    forward = normalize(-eye);
    right = normalize(cross(forward, vec3(0.0, 1.0, 0.0)));
    up = cross(right, forward);
}

const float SKY_DEPTH = 60000.0;

float viewDepthAt(ivec2 pixel) {
    float zNdc = texelFetch(depthTex, pixel, 0).r;
    return zNdc >= 0.99999 ? SKY_DEPTH : pc.projection.w / min(zNdc - pc.projection.z, -1e-7);
}

// Where the surface at a viewport position was last frame: its viewport position (xy) and view depth (z). w is 0 when it has no
// known past. motionCode is the scene's HDR alpha: one for static geometry, a rigid transform index above it, or a packed
// deformation below zero. MSAA resolves cannot preserve discrete IDs or packed deformations.
vec4 previousPosition(vec2 uv, float depth, float motionCode) {
    vec2 ndc = uv * 2.0 - 1.0;
    vec3 forward, right, up;
    basis(pc.eye.xyz, forward, right, up);
    bool isSky = depth >= SKY_DEPTH;
    float reprojectDepth = min(depth, 20000.0);
    vec3 viewRay = right * (ndc.x / pc.projection.x) + up * (-ndc.y / pc.projection.y) + forward;
    // Clouds over the sky are kilometres away, not infinitely far, and show parallax when the camera travels. Clouds in front of
    // geometry keep its motion: trusting their history there measured worse.
    float metres = isSky && pc.dstBounds.w > 1.5 ? textureLod(cloudDistance, uv * pc.uvScales.xy, 0.0).r : 0.0;
    bool cloud = metres > 0.0;
    if (cloud)
        reprojectDepth = metres * pc.eye.w / length(viewRay);
    vec3 sceneRelative = viewRay * reprojectDepth;
    vec3 world = (pc.eye.xyz + sceneRelative) / pc.eye.w + pc.center.xyz;

    if (!isSky && (int(pc.dstBounds.w + 0.5) & 1) != 0 && motionCode < 0.0) {
        uint code = (packHalf2x16(vec2(motionCode, 0.0)) & 0xffffu) - 0x8400u;
        if (code >= 31u * 31u * 31u)
            return vec4(0.0);
        vec3 q = vec3(code % 31u, (code / 31u) % 31u, code / 961u) - 15.0;
        world += q * abs(q) * (depth / (4096.0 * pc.eye.w));
    } else if (!isSky && pc.dstBounds.z > 0.0) {
        int id = int(motionCode) - 1;
        if (id > 0 && id <= int(pc.dstBounds.z)) {
            vec4 previousWorld = previousFromCurrent[id - 1] * vec4(world, 1.0);
            if (previousWorld.w == 0.0)
                return vec4(0.0);
            world = previousWorld.xyz;
        }
    }
    vec3 prevForward, prevRight, prevUp;
    basis(pc.prevEye.xyz, prevForward, prevRight, prevUp);
    // A sky ray rotates with the camera but has no translation parallax.
    vec3 prevRelative = isSky && !cloud ? sceneRelative : (world - pc.prevCenter.xyz) * pc.prevEye.w - pc.prevEye.xyz;
    float prevDepth = dot(prevRelative, prevForward);
    vec2 prevNdc = vec2(dot(prevRelative, prevRight), -dot(prevRelative, prevUp))
        * pc.historyFocalAndTexel.xy / max(prevDepth, 1e-5);
    return vec4(prevNdc * 0.5 + 0.5, prevDepth, prevDepth > 0.0 ? 1.0 : 0.0);
}
