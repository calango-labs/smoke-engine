#version 450
#extension GL_GOOGLE_include_directive : require
#include "clouds-common.glsl"

layout(location=0) in vec2 uv;
layout(location=0) out vec4 result;
layout(binding=2) uniform sampler2D depthBuffer;
layout(binding=12) uniform sampler2D radiance;
layout(binding=13) uniform sampler2D geometry;

void main() {
    vec3 ray = cameraDirection(uv);
    ivec2 pixel = ivec2(gl_FragCoord.xy);
    float distanceMetres = rangeAt(texelFetch(depthBuffer, pixel, 0).r, ray);
    vec2 grid = uv * clouds.raster.xy - 0.5;
    ivec2 nearest = ivec2(round(grid));
    vec4 centre = texelFetch(geometry, nearest, 0);
    vec4 cloud = vec4(0);
    if (centre.w > 0.0 && centre.x < distanceMetres) {
        int radius = clouds.resolve.x > 0.0 ? int(clouds.resolve.y) : 0;
        // Clip the Gaussian where the remaining taps contribute less than one part in 1024.
        radius = min(radius, int(ceil(min(6.0, 2.4 * clouds.resolve.x + 0.5))));
        float spread = max(0.25, clouds.resolve.x * clouds.resolve.x);
        float weight = 0.0;
        // With no foreground surface, a bilinear sample reconstructs the default footprint.
        if (radius == 1 && clouds.resolve.x == 1.0 && distanceMetres == CLOUD_SKY_DISTANCE) {
            vec2 at = clamp(grid + 0.5, vec2(0.5), clouds.raster.xy - 0.5);
            cloud = textureLod(radiance, at / clouds.raster.zw, 0.0);
        } else {
            for (int y = -radius; y <= radius; ++y)
            for (int x = -radius; x <= radius; ++x) {
                ivec2 q = nearest + ivec2(x, y);
                if (any(lessThan(q, ivec2(0))) || any(greaterThanEqual(q, ivec2(clouds.raster.xy)))) continue;
                vec4 hit = texelFetch(geometry, q, 0);
                if (hit.x >= distanceMetres || hit.w == 0.0) continue;
                vec2 d = vec2(q) - grid;
                float w = exp2(-1.8 * dot(d,d) / spread) / (1.0 + abs(centre.z - hit.z) / clouds.layer.w);
                cloud += texelFetch(radiance, q, 0) * w;
                weight += w;
            }
            cloud /= max(weight, 1e-6);
        }
    }

    // Fade premultiplied radiance and opacity together, easing out as the eye enters the layer.
    float below = smoothstep(0.0, 0.1 * (clouds.layer.y - clouds.layer.x), clouds.layer.x - clouds.eye.y);
    cloud *= mix(1.0, smoothstep(0.0, 0.14, ray.y), below);

    // Sky behind the cloud and air between the eye and cloud have different path lengths.
    float path = min(distanceMetres, reach());
    float density = clouds.atmosphere.x * 0.000025;
    float haze = 1.0 - exp(-density * path);
    haze *= distanceMetres < reach() ? clouds.atmosphere.z : 1.0;
    float fore = 1.0 - exp(-density * centre.y);
    float mu = dot(ray, lights.sunDirection.xyz);
    vec3 air = clouds.atmosphereColor.rgb * mix(0.6 + 0.18 * phaseRatio(mu, clouds.atmosphere.w), 1.0, clouds.atmosphere.y);
    float background = (1.0 - cloud.a) * haze;
    result = vec4(cloud.rgb * (1.0 - fore) + air * (fore * cloud.a + background), cloud.a + background);
}
