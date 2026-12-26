#version 450
#extension GL_GOOGLE_include_directive : require
#include "clouds-common.glsl"

layout(location = 0) in vec2 uv;
layout(location = 0) out vec4 outColor;

layout(set = 0, binding = 2) uniform sampler2D sceneDepth;
layout(set = 0, binding = 13) uniform sampler2D cloudColor;
layout(set = 0, binding = 14) uniform sampler2D cloudData;

vec4 sampleCloud(vec2 at) {
    vec2 halfTexel = 0.5 / clouds.raster.xy;
    vec2 clampedUv = clamp(at, halfTexel, 1.0 - halfTexel) * clouds.raster.xy / clouds.raster.zw;
    return textureLod(cloudColor, clampedUv, 0.0);
}

void main() {
    ivec2 pixel = ivec2(gl_FragCoord.xy);
    ivec2 sceneSize = ivec2(clouds.scene.xy);
    pixel = clamp(pixel, ivec2(0), sceneSize - 1);
    vec4 data = texelFetch(cloudData, ivec2(uv * clouds.raster.xy), 0);
    vec3 viewRay = cloudViewRay(uv);
    vec3 ray = cloudWorldRay(viewRay);
    float sceneDistance = cloudSceneDistance(texelFetch(sceneDepth, pixel, 0).r, viewRay);
    float firstCloud = data.r;
    float marchedDistance = data.g;
    float visibility = firstCloud > 0.0 && firstCloud < sceneDistance ? 1.0 : 0.0;
    if (visibility > 0.0 && marchedDistance > sceneDistance) {
        float occlusionWidth = max(clouds.layer.z, 1.0);
        visibility *= cloudSaturate((sceneDistance - firstCloud) / occlusionWidth);
    }
    visibility *= cloudBlend(0.0, max(clouds.layer.z * 2.0, 1.0), sceneDistance);

    vec4 cloud = vec4(0.0);
    if (visibility > 0.0) {
        cloud = sampleCloud(uv);
        float focus = cloudSaturate(data.b / max(float(clouds.steps.x) * clouds.layer.w, 1.0));
        float radius = clouds.resolve.x * (1.0 - focus) + max(0.0, 1.0 - data.a / 6.0) * 1.5;
        if (radius > 0.01) {
            int rings = clamp(int(clouds.resolve.y), 1, 6);
            vec4 filtered = cloud;
            float totalWeight = 1.0;
            for (int ring = 1; ring <= rings; ring++) {
                float ringRadius = radius * float(ring) / float(rings) / max(clouds.scene.x, clouds.scene.y);
                for (int tap = 0; tap < 8; tap++) {
                    float angle = (float(tap) + 0.5 * float(ring)) * (2.0 * CLOUD_PI / 8.0);
                    vec2 offset = vec2(cos(angle), sin(angle)) * ringRadius;
                    float weight = 1.0 / (1.0 + float(ring * ring));
                    filtered += sampleCloud(uv + offset) * weight;
                    totalWeight += weight;
                }
            }
            cloud = filtered / totalWeight;
        }
    }

    float cloudOpacity = cloudSaturate(cloud.a * visibility);
    vec4 atmosphere = cloudAtmosphere(clouds.eye.xyz, ray, sceneDistance, normalize(lights.sunDirection.xyz), vec3(1.0));
    float atmosphereFactor = sceneDistance >= clouds.steps.x * clouds.layer.w
        ? 1.0 : cloudSaturate(clouds.atmosphere.z);
    float hazeOpacity = cloudSaturate(atmosphere.a * atmosphereFactor);
    vec3 hazeColour = atmosphere.rgb * atmosphereFactor;
    vec3 premultipliedCloud = cloud.rgb * cloudOpacity;
    vec3 premultipliedHaze = hazeColour * (1.0 - cloudOpacity);
    float combinedOpacity = cloudOpacity + hazeOpacity * (1.0 - cloudOpacity);
    outColor = vec4(premultipliedCloud + premultipliedHaze, combinedOpacity);
}
