#version 450
#extension GL_GOOGLE_include_directive : require
#include "clouds-common.glsl"

layout(location = 0) in vec2 uv;
// Premultiplied: scene * (1 - a) + rgb. Alpha writes are masked off because scene alpha carries the motion index.
layout(location = 0) out vec4 outColor;

layout(set = 0, binding = 2) uniform sampler2D sceneDepth;
layout(set = 0, binding = 13) uniform sampler2D cloudColor;
layout(set = 0, binding = 14) uniform sampler2D cloudData;

vec2 clampToRaster(vec2 at) {
    vec2 halfTexel = 0.5 / clouds.raster.xy;
    return clamp(at, halfTexel, 1.0 - halfTexel) * clouds.raster.xy / clouds.raster.zw;
}

// 32-bit float images have no guaranteed linear filter.
vec4 bilinearData(vec2 at) {
    vec2 texel = at * clouds.raster.xy - 0.5;
    ivec2 base = ivec2(floor(texel));
    vec2 part = fract(texel);
    ivec2 last = ivec2(clouds.raster.xy) - 1;
    vec4 a = texelFetch(cloudData, clamp(base, ivec2(0), last), 0);
    vec4 b = texelFetch(cloudData, clamp(base + ivec2(1, 0), ivec2(0), last), 0);
    vec4 c = texelFetch(cloudData, clamp(base + ivec2(0, 1), ivec2(0), last), 0);
    vec4 d = texelFetch(cloudData, clamp(base + ivec2(1, 1), ivec2(0), last), 0);
    return mix(mix(a, b, part.x), mix(c, d, part.x), part.y);
}

// Cubic B-spline in four bilinear reads.
vec4 bicubicColor(vec2 at) {
    vec2 texel = at * clouds.raster.xy + 0.5;
    vec2 base = floor(texel);
    vec2 f = fract(texel);
    vec2 w0 = (f * (f * (-f + 3.0) - 3.0) + 1.0) / 6.0;
    vec2 w1 = (f * f * (3.0 * f - 6.0) + 4.0) / 6.0;
    vec2 w2 = (f * (f * (-3.0 * f + 3.0) + 3.0) + 1.0) / 6.0;
    vec2 w3 = f * f * f / 6.0;
    vec2 g0 = w0 + w1;
    vec2 g1 = w2 + w3;
    vec2 p0 = (base - 1.0 + w1 / g0 - 0.5) / clouds.raster.xy;
    vec2 p1 = (base + 1.0 + w3 / g1 - 0.5) / clouds.raster.xy;
    return g0.y * (g0.x * textureLod(cloudColor, clampToRaster(p0), 0.0) + g1.x * textureLod(cloudColor, clampToRaster(vec2(p1.x, p0.y)), 0.0))
         + g1.y * (g0.x * textureLod(cloudColor, clampToRaster(vec2(p0.x, p1.y)), 0.0) + g1.x * textureLod(cloudColor, clampToRaster(p1), 0.0));
}

void main() {
    // The sky shader orients uv the same way: (0, 0) is the top left of the image.
    vec4 sampled = bilinearData(uv);
    vec3 data = sampled.rgb;
    // Frames accumulated in the history. A cloud that has just come into view holds one dithered ray per pixel, which reads as grain
    // until the history fills: blur it over a few cloud pixels, less with every frame.
    float young = 1.0 - clamp(sampled.a / 6.0, 0.0, 1.0);
    float firstDistance = data.r;
    float travelled = data.g;
    float minStep = clouds.layer.z;
    float maxStep = clouds.layer.w;
    float furthest = clouds.steps.x * maxStep;

    vec3 viewRay = cloudViewRay(uv);
    vec3 ray = cloudWorldRay(viewRay);
    float sceneDistance = cloudSceneDistance(texelFetch(sceneDepth, ivec2(gl_FragCoord.xy), 0).r, viewRay);

    // Geometry inside the cloud keeps the part in front of it.
    float hidden = 0.0;
    if (firstDistance > sceneDistance)
        hidden = 1.0;
    else if (travelled > sceneDistance) {
        float blend = mix(1.0 - clamp((travelled - firstDistance) / minStep, 0.0, 1.0), 1.0, clamp(firstDistance / maxStep, 0.0, 1.0));
        hidden = clamp((travelled - sceneDistance) / (travelled - firstDistance), 0.0, 1.0) * blend;
    }
    float visible = cloudRamp(minStep, minStep * 2.0, sceneDistance) * (1.0 - hidden);
    vec4 cloud = vec4(0.0);
    if (visible > 0.0) {
        cloud = textureLod(cloudColor, clampToRaster(uv), 0.0);
        float blur = clouds.resolve.x * (1.0 - clamp(data.b / furthest, 0.0, 1.0));
        blur = max(blur, young * 2.5 * clouds.steps.w);
        if (blur > 0.0) {
            // A young history is blurred with at least two rings of eight taps: four taps in a cross copy each grain of a single
            // ray into a cross, and the grains line up as a lattice.
            int quality = max(int(clouds.resolve.y), young > 0.0 ? 2 : 1);
            int directions = max(quality * 4, young > 0.0 ? 8 : 4);
            vec2 radius = blur / clouds.scene.xy;
            for (int i = 1; i <= quality; i++) {
                // Each ring turns half a step from the last, so the taps do not stack into spokes.
                float twist = CLOUD_PI * float(i) / float(directions);
                for (int d = 0; d < directions; d++) {
                    float angle = 2.0 * CLOUD_PI * float(d) / float(directions) + twist;
                    cloud += bicubicColor(uv + vec2(cos(angle), sin(angle)) * radius * (float(i) / float(quality)));
                }
            }
            cloud /= float(1 + directions * quality);
        }
    }
    float opacity = clamp(cloud.a, 0.0, 1.0) * visible;
    // Seen from below, a layer near the horizon is tens of kilometres away: it dissolves into the air instead of ending in a line.
    if (clouds.eye.y < clouds.layer.x)
        opacity *= smoothstep(0.0, 0.14, ray.y);

    float facing = clamp(dot(lights.sunDirection.xyz, ray), 0.0, 1.0);
    float unblocked = min(1.0 - facing * opacity, 1.0 - facing * clamp(furthest - sceneDistance, 0.0, 1.0));
    float power = lights.sunColor.a * cloudRamp(0.0, 0.4, lights.sunDirection.y) * unblocked;
    vec4 air = cloudAtmosphere(clouds.eye.xyz, ray, sceneDistance, min(sceneDistance, furthest) / 10.0, lights.sunDirection.xyz, lights.sunColor.rgb * power);
    float haze = clamp(air.a * (sceneDistance >= furthest ? 1.0 : clouds.atmosphere.z), 0.0, 1.0);
    vec3 hazeColor = mix(air.rgb, clouds.atmosphereColor.rgb, clouds.atmosphere.y) * haze;

    // The scene mixes toward the haze and then toward the cloud, which folds into one colour and one transmittance.
    outColor = vec4(mix(hazeColor, cloud.rgb, opacity), 1.0 - (1.0 - haze) * (1.0 - opacity));
}
