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
} clouds;

layout(std140, set = 0, binding = 1) uniform CloudLights {
    vec4 sunDirection;
    vec4 sunColor; // a: intensity.
    CloudPointLight pointLights[128];
    CloudEffector effectors[64];
} lights;

float cloudSaturate(float value) {
    return clamp(value, 0.0, 1.0);
}

float cloudBlend(float a, float b, float t) {
    float x = cloudSaturate(t);
    return a + (b - a) * x * x * (3.0 - 2.0 * x);
}

float cloudMapRange(float value, float low, float high) {
    return (value - low) / max(high - low, 1e-6);
}

vec3 cloudViewRay(vec2 uv) {
    vec2 ndc = uv * 2.0 - 1.0;
    return vec3(ndc.x / clouds.right.w, -ndc.y / clouds.up.w, 1.0);
}

vec3 cloudWorldRay(vec3 viewRay) {
    return normalize(clouds.right.xyz * viewRay.x + clouds.up.xyz * viewRay.y + clouds.forward.xyz * viewRay.z);
}

float cloudSceneDistance(float depth, vec3 viewRay) {
    if (depth >= 1.0)
        return CLOUD_SKY_DISTANCE;
    return clouds.depthParams.y / (depth - clouds.depthParams.x) * length(viewRay) * clouds.depthParams.z;
}

bool cloudLayerInterval(vec3 origin, vec3 ray, float maximumDistance, out float start, out float finish) {
    start = 0.0;
    finish = 0.0;
    if (abs(ray.y) < 1e-6) {
        if (origin.y < clouds.layer.x || origin.y > clouds.layer.y || maximumDistance <= 0.0)
            return false;
        finish = maximumDistance;
        return true;
    }

    float a = (clouds.layer.x - origin.y) / ray.y;
    float b = (clouds.layer.y - origin.y) / ray.y;
    start = max(min(a, b), 0.0);
    finish = min(max(a, b), maximumDistance);
    return finish > start;
}

float cloudPhase(float anisotropy, float cosine) {
    float g = clamp(anisotropy, -0.95, 0.95);
    float denominator = max(1.0 + g * g - 2.0 * g * cosine, 1e-4);
    return (1.0 - g * g) / (4.0 * CLOUD_PI * denominator * sqrt(denominator));
}

vec4 cloudAtmosphere(vec3 origin, vec3 ray, float distanceToScene, vec3 sunDirection, vec3 sunRadiance) {
    float atmosphereDensity = max(clouds.atmosphere.x, 0.0) * 0.00008;
    float path = min(distanceToScene, 120000.0);
    float height = cloudSaturate(max(origin.y, 0.0) / 40000.0);
    float density = atmosphereDensity * (0.25 + 0.75 * (1.0 - height));
    float transmittance = exp(-density * path);
    float opacity = cloudSaturate(1.0 - transmittance);
    float phase = cloudPhase(clouds.atmosphere.w, dot(ray, sunDirection));
    float sunlight = max(dot(ray, sunDirection), 0.0);
    vec3 scattered = clouds.atmosphereColor.rgb
        * (sunRadiance * phase * (4.0 * CLOUD_PI) * (0.4 + sunlight) + clouds.ambientColor.rgb * 0.08);
    vec3 colour = mix(scattered, clouds.atmosphereColor.rgb, cloudSaturate(clouds.atmosphere.y));
    return vec4(colour * opacity, opacity);
}
