// Shared by the volumetric fog passes. The froxel grid follows the camera: x and y split the view, z the distance along
// each ray, with slice t at range * t^2 so that slices are thin near the camera.

#define FOG_PI 3.14159265
#define FOG_WIDTH 128
#define FOG_HEIGHT 72
#define FOG_DEPTH 64

layout(std140, set = 0, binding = 0) uniform FogUniforms {
    // xyz: camera in world metres, w: 1 when the history holds the previous frame.
    vec4 eye;
    // xyz: camera axes in world space, w of right and up: the focal scales of the projection.
    vec4 right;
    vec4 up;
    // w: range of the volume in metres.
    vec4 forward;
    vec4 prevEye;
    vec4 prevRight;
    vec4 prevUp;
    vec4 prevForward;
    // xyz: camera in scene units, w: scene units per metre.
    vec4 sceneEye;
    // x: extinction per metre, y: height falloff per metre, z: anisotropy, w: ambient strength.
    vec4 medium;
    // rgb: albedo, w: local light strength.
    vec4 albedo;
    // x: depth jitter of this frame (0-1), y: history kept, z: share of the fog over the sky.
    vec4 frame;
    // x, y: projection terms of the depth, z: metres per scene unit.
    vec4 depthParams;
} fog;

vec3 fogViewRay(vec2 uv) {
    vec2 ndc = uv * 2.0 - 1.0;
    return vec3(ndc.x / fog.right.w, -ndc.y / fog.up.w, 1.0);
}

vec3 fogWorldRay(vec3 viewRay) {
    return normalize(fog.right.xyz * viewRay.x + fog.up.xyz * viewRay.y + fog.forward.xyz * viewRay.z);
}

float fogSliceDistance(float t) {
    return fog.forward.w * t * t;
}

// Depth coordinate of a distance, 0 at the camera and 1 at the range.
float fogSliceCoordinate(float distanceMetres) {
    return sqrt(clamp(distanceMetres / fog.forward.w, 0.0, 1.0));
}
