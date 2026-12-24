// Volumetric clouds ported from SunshineClouds2 (https://github.com/Bonkahe/SunshineClouds2), MIT License,
// Copyright (c) 2025 David House. See THIRD-PARTY-NOTICES.md.

#define CLOUD_PI 3.141592
#define CLOUD_SKY_DISTANCE 1e9

struct CloudPointLight {
    vec4 position; // w: radius.
    vec4 color;    // a: intensity.
};

struct CloudEffector {
    vec4 position; // w: radius.
    vec4 power;    // x: power.
};

// The camera rows hold world metres; w of right and up are the focal scales.
layout(std140, set = 0, binding = 0) uniform CloudUniforms {
    vec4 eye; // w: 1 when the history is usable.
    vec4 right;
    vec4 up;
    vec4 forward;
    vec4 prevEye; // w: rays across in the history.
    vec4 prevRight;
    vec4 prevUp;
    vec4 prevForward; // w: rays down in the history.
    vec4 depthParams;     // xy: depth = x + y / viewZ, z: metres per scene unit.
    vec4 raster;          // xy: rays this frame, zw: allocated size.
    vec4 scene;           // xy: scene pixels this frame.
    vec4 extraLargeNoise; // xyz: drift, w: scale.
    vec4 largeNoise;
    vec4 mediumNoise;
    vec4 smallNoise;
    vec4 ambientColor;
    vec4 occlusionColor;  // a: strength.
    vec4 atmosphereColor;
    vec4 shape;           // coverage, density, sharpness, detail power.
    vec4 lighting;        // density, sharpness, distance, powder.
    vec4 layer;           // floor, ceiling, minimum step, maximum step.
    vec4 steps;           // march steps, lighting steps, LOD bias, scene pixels per ray.
    vec4 atmosphere;      // density, flat haze, ground haze, anisotropy.
    vec4 resolve;         // blur power, blur quality, curl strength, history share.
    vec4 wind;            // xy: direction, z: swept range, w: swept strength.
    vec4 counts;          // point lights, effectors, dither offset, interleave phase (0: every ray).
    vec4 shadowMap;       // xy: centre of the ground shadow map in world XZ metres, z: 1 / its extent.
} clouds;

layout(std140, set = 0, binding = 1) uniform CloudLights {
    vec4 sunDirection;
    vec4 sunColor; // a: intensity.
    CloudPointLight pointLights[128];
    CloudEffector effectors[64];
} lights;

// smoothstep with the edges in any order: GLSL leaves edge0 >= edge1 undefined and the original relies on it.
float cloudRamp(float edge0, float edge1, float value) {
    float t = clamp((value - edge0) / (edge1 - edge0), 0.0, 1.0);
    return t * t * (3.0 - 2.0 * t);
}

float cloudRemap(float value, float min1, float max1, float min2, float max2) {
    return min2 + (value - min1) * (max2 - min2) / (max1 - min1);
}

// View ray through a pixel; z is 1, so it reaches a view depth when scaled by it.
vec3 cloudViewRay(vec2 uv) {
    vec2 ndc = uv * 2.0 - 1.0;
    return vec3(ndc.x / clouds.right.w, -ndc.y / clouds.up.w, 1.0);
}

vec3 cloudWorldRay(vec3 viewRay) {
    return normalize(clouds.right.xyz * viewRay.x + clouds.up.xyz * viewRay.y + clouds.forward.xyz * viewRay.z);
}

// Metres from the camera to the scene along the ray. The sky lies past every cloud.
float cloudSceneDistance(float depth, vec3 viewRay) {
    if (depth >= 1.0)
        return CLOUD_SKY_DISTANCE;
    return clouds.depthParams.y / (depth - clouds.depthParams.x) * length(viewRay) * clouds.depthParams.z;
}

// Single scattering along the ray in ten steps. rgb: haze colour, a: haze opacity.
// The original evaluates two density exponentials per step over a height it already divided by 40 km. Both stay within 0.1% of 1,
// so density is constant here, and the attenuation of equal steps becomes a product instead of an exponential per step.
vec4 cloudAtmosphere(vec3 origin, vec3 ray, float sceneDistance, float stepDistance, vec3 sunDirection, vec3 sunColor) {
    const float atmosphereHeight = 40000.0;
    const vec3 rayleigh = vec3(5.5e-6, 13.0e-6, 22.4e-6);
    const float rayleighScale = 8e3;
    const float mie = 21e-6;
    const float mieScale = 1.2e3;
    const float g = 0.758;
    const float gg = g * g;

    float mu = dot(ray, sunDirection);
    float phaseMie = 3.0 / (8.0 * CLOUD_PI) * ((1.0 - gg) * (mu * mu + 1.0)) / (pow(1.0 + gg - 2.0 * mu * g, 1.5) * (2.0 + gg));

    vec3 stepAttenuation = exp(-(mie + rayleigh) * stepDistance);
    vec3 attenuation = exp(-(mie * mieScale + rayleigh * rayleighScale)) * clouds.atmosphere.x * stepDistance;
    vec3 total = vec3(0.0);
    float samples = 0.0;
    float thinning = 1.0;
    for (int i = 0; i < 10; i++) {
        float travelled = stepDistance * float(i + 1);
        float weight = 1.0;
        // The composite ends its tenth step exactly on the scene. Without the margin, rounding decides per pixel whether that step
        // counts and the haze turns grainy.
        bool last = travelled > sceneDistance * 1.001;
        if (last)
            weight = clamp((sceneDistance - (travelled - stepDistance)) / stepDistance, 0.0, 1.0);
        else {
            samples += 1.0;
            thinning = 1.0 - clamp((origin.y + ray.y * travelled) / atmosphereHeight, 0.0, 1.0);
        }
        attenuation *= stepAttenuation;
        total += attenuation * thinning * weight;
        if (last)
            break;
    }
    vec3 haze = 22.0 * (clouds.atmosphereColor.rgb * rayleigh + phaseMie * mie * sunColor) * total / max(samples, 1.0);
    return vec4(haze, length((rayleigh + mie) * total));
}
