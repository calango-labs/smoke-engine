#version 450

layout(push_constant) uniform SkyConstants {
    vec4 eye;
    vec4 projection;
    vec4 horizonColor;
    vec4 zenithColor;
    vec4 lightDirection;
    vec4 lightColor;
    // xy: camera position on the ground plane in metres, zw: how far the cloud layer has drifted in metres.
    vec4 cloud;
    vec4 rainRegion;
} sky;

layout(location = 0) out vec3 direction;
layout(location = 1) flat out vec3 horizonColor;
layout(location = 2) flat out vec3 zenithColor;
layout(location = 3) flat out vec4 sunDirection;
layout(location = 4) flat out vec4 sunColor;
layout(location = 5) out vec4 skyParams;
layout(location = 6) flat out vec4 cloudParams;
layout(location = 7) flat out vec4 rainRegion;
layout(location = 8) flat out vec3 rainParams;

void main() {
    const vec2 corners[3] = vec2[3](vec2(-1.0, -1.0), vec2(3.0, -1.0), vec2(-1.0, 3.0));
    vec2 position = corners[gl_VertexIndex];
    vec3 forward = normalize(-sky.eye.xyz);
    vec3 right = normalize(cross(forward, vec3(0.0, 1.0, 0.0)));
    vec3 up = cross(right, forward);
    direction = forward + right * position.x / sky.projection.x - up * position.y / sky.projection.y;
    horizonColor = sky.horizonColor.rgb;
    zenithColor = sky.zenithColor.rgb;
    sunDirection = sky.lightDirection;
    sunColor = sky.lightColor;
    cloudParams = sky.cloud;
    rainRegion = sky.rainRegion;
    // Rain intensity, cloud base relative to the camera in metres, and cell haze luminance.
    rainParams = vec3(sky.eye.w, sky.projection.zw);
    // xy: screen-space NDC for vignette, z: cloud coverage (zenithColor.w), w: continuous atmosphere time (horizonColor.w).
    skyParams = vec4(position, sky.zenithColor.w, sky.horizonColor.w);
    gl_Position = vec4(position, 1.0, 1.0);
}
