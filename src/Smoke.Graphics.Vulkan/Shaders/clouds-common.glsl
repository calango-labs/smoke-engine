#define CLOUD_PI 3.141592653589793
#define CLOUD_SKY_DISTANCE 1e9

struct CloudPointLight {
    vec4 position; // w: radius.
    vec4 color;    // a: intensity.
};

struct CloudEffector {
    vec4 position; // w: radius.
    vec4 power;    // x: power.
};

layout(std140, set = 0, binding = 0) uniform CloudUniforms {
    vec4 eye; // w: 1 when the history is usable.
    vec4 right;
    vec4 up;
    vec4 forward;
    vec4 prevEye; // w: rays across in the history.
    vec4 prevRight;
    vec4 prevUp;
    vec4 prevForward; // w: rays down in the history.
    vec4 depthParams; // xy: depth = x + y / viewZ, z: metres per scene unit.
    vec4 raster; // xy: rays this frame, zw: allocated size.
    vec4 scene; // xy: scene pixels this frame.
    vec4 extraLargeNoise; // xyz: drift, w: scale.
    vec4 largeNoise;
    vec4 mediumNoise;
    vec4 smallNoise;
    vec4 ambientColor;
    vec4 occlusionColor; // a: strength.
    vec4 atmosphereColor;
    vec4 shape; // coverage, density, sharpness, detail power.
    vec4 lighting; // density, sharpness, distance, powder.
    vec4 layer; // floor, ceiling, minimum step, maximum step.
    vec4 steps; // march steps, lighting steps, LOD bias, scene pixels per ray.
    vec4 atmosphere; // density, flat haze, ground haze, anisotropy.
    vec4 resolve; // blur power, blur quality, curl strength, history share.
    vec4 wind; // xy: direction, z: swept range, w: swept strength.
    vec4 counts; // point lights, effectors, dither offset, interleave phase.
    vec4 shadowMap; // xy: centre of the ground shadow map in world XZ metres, z: 1 / extent.
    vec4 motion; // xyz: bulk displacement since last frame, w: 1 / (2 * planet radius) or zero.
    vec4 highClouds; // altitude, coverage, vertical optical depth, reserved.
    vec4 mapMotion; // xyz: upper deck displacement in metres. w: same camera and stationary cloud layers.
} clouds;

layout(std140, set = 0, binding = 1) uniform CloudLights {
    vec4 sunDirection;
    vec4 sunColor; // a: intensity.
    CloudPointLight pointLights[128];
    CloudEffector effectors[64];
} lights;

vec3 cameraDirection(vec2 uv) {
    vec2 slope = (uv * 2.0 - 1.0) / vec2(clouds.right.w, -clouds.up.w);
    return normalize(clouds.forward.xyz + slope.x * clouds.right.xyz + slope.y * clouds.up.xyz);
}

float rangeAt(float depth, vec3 direction) {
    if (depth >= 1.0) return CLOUD_SKY_DISTANCE;
    float z = clouds.depthParams.y / (depth - clouds.depthParams.x);
    return z * clouds.depthParams.z / max(dot(direction, clouds.forward.xyz), 1e-5);
}

float reach() {
    return clouds.steps.x * clouds.layer.w;
}

// Henyey-Greenstein relative to isotropic scattering.
float phaseRatio(float cosine, float g) {
    float d = max(1.0 + g*g - 2.0*g*clamp(cosine, -1.0, 1.0), 1e-4);
    return (1.0 - g*g) * inversesqrt(d) / d;
}
