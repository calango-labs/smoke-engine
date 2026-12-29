#version 450
#ifndef SHADOW_PASS
#extension GL_ARB_shader_draw_parameters : require
#endif

// GPU_SKINNING is a variant of GPU_INSTANCING that blends up to four joint matrices per vertex first.
#if defined(GPU_SKINNING) && !defined(GPU_INSTANCING)
#define GPU_INSTANCING
#endif
// SHADOW_PASS compiles the same placement code for the depth-only shadow map: every caster reaches the shadow map
// through exactly the scene-space position its color pass computes, then the light's orthographic transform.

layout(location = 0) in vec3 inPosition;
layout(location = 1) in vec4 inColor;
layout(location = 2) in vec2 inNormalOct;
layout(location = 3) in vec2 inTexCoord;
layout(location = 11) in vec4 inTangent;
#ifdef GPU_INSTANCING
layout(location = 4) in vec3 posePosition;
layout(location = 5) in vec4 poseOrientation;
layout(location = 6) in vec3 poseScale;
layout(location = 7) in vec4 poseTint;
#ifndef GPU_SKINNING
layout(location = 12) in uvec3 poseDent;
layout(location = 13) in uvec2 poseSurface;
#endif
#endif
#ifdef GPU_SKINNING
layout(location = 8) in uvec4 inJoints;
layout(location = 9) in vec4 inWeights;
layout(location = 10) in uint posePaletteOffset;
// Row-vector System.Numerics matrices read as column-major mat4 are their transposes, so palette * v applies v * M.
layout(std430, set = 2, binding = 0) readonly buffer JointPalette {
    mat4 joints[];
} palette;
#endif
#if defined(GPU_INSTANCING) && !defined(GPU_SKINNING)
struct GpuDeformationLattice {
    vec4 invHalfSizeAndFlags;
    vec4 nodes[24];
};
layout(std430, set = 1, binding = 8) readonly buffer DeformationLatticeBuffer {
    GpuDeformationLattice lattices[];
} latticeData;
#endif
#ifdef SHADOW_PASS
// The shadow pass reads the prefix of SceneUniforms in viewport.frag and selects its cascade from shadowCascade.
layout(std140, set = 1, binding = 1) uniform ShadowUniforms {
    mat4 sceneToShadow[4];
    vec4 wind;
} shadow;
struct GpuLocalLight {
    vec4 posRange;
    vec4 colorInner;
    vec4 dirOuter;
    vec4 shadowMeta;
    vec4 spotRight;
    vec4 spotUp;
};
layout(std430, set = 1, binding = 2) readonly buffer LocalLightBuffer {
    mat4 spotShadowMatrices[8];
    vec4 spotShadowAtlasRects[8];
    GpuLocalLight lights[256];
} localLightData;
#ifdef SHADOW_MASK
layout(location = 0) out vec2 texCoord;
#endif
#else
invariant gl_Position;
// The colour pass reads the same prefix for the wind: xy direction, z looping clock in seconds, w strength.
layout(std140, set = 1, binding = 1) uniform WindUniforms {
    mat4 sceneToShadow[4];
    vec4 wind;
    // xy: the temporal anti-aliasing sub-pixel jitter in NDC (zero when TAA is off).
    vec4 jitter;
    vec4 previousWind;
    vec4 wave[4];
    vec4 waveTime;
    vec4 ripple[4];
} shadow;
layout(location = 0) out vec4 color;
layout(location = 1) out vec3 worldPosition;
layout(location = 2) out vec3 worldNormal;
layout(location = 3) out vec3 deformation;
layout(location = 4) out vec2 texCoord;
layout(location = 5) out vec4 worldTangent;
layout(location = 6) out vec3 outInstanceTint;
layout(location = 8) flat out float motionIndex;
layout(location = 7) flat out int outBindlessMaterialId;
// Octahedral impostors (applyImpostor): texCoord samples frame A; these carry frames B and C and the blend.
layout(location = 9) flat out vec4 impostorCellsAB;
layout(location = 10) flat out vec4 impostorCellCWeights;
layout(location = 11) out vec4 impostorUvBC;
layout(location = 12) flat out vec4 impostorEyeViews;
layout(location = 13) out vec4 outDeformLocal;
layout(std430, set = 3, binding = 2) readonly buffer BindlessDrawMap {
    uint materialIds[];
} bindlessDrawMap;
#endif
layout(push_constant) uniform SceneConstants {
    vec4 baseColor;
    float angle;
    float eyeX;
    float eyeY;
    float eyeZ;
    float shadowCascade;
    float modelScale;
    float modelCenterX;
    float modelCenterY;
    float modelCenterZ;
    float metallic;
    float roughness;
    float useVertexNormals;
    vec3 instancePosition;
    float instanceEnabled;
    vec4 instanceOrientation;
    vec4 instanceScale;
    vec4 projection;
} scene;

vec3 rotateQuaternion(vec3 value, vec4 orientation) {
    vec3 doubledCross = 2.0 * cross(orientation.xyz, value);
    return value + orientation.w * doubledCross + cross(orientation.xyz, doubledCross);
}

vec3 decodeOctahedralNormal(vec2 e) {
    vec3 v = vec3(e.xy, 1.0 - abs(e.x) - abs(e.y));
    if (v.z < 0.0) {
        v.xy = (1.0 - abs(v.yx)) * vec2(v.x >= 0.0 ? 1.0 : -1.0, v.y >= 0.0 ? 1.0 : -1.0);
    }
    return normalize(v);
}

#ifdef GPU_INSTANCING
mat3 cofactor(mat3 m) {
    return mat3(
        cross(m[1], m[2]),
        cross(m[2], m[0]),
        cross(m[0], m[1]));
}
#endif

// Octahedral impostor, after the hemi-octahedral atlas of SamG-Coder/SmartImposter (MIT).
// The tangent holds the baked sphere's centre, w is -(1 + views per axis), above the sway codes that start at -64 (limbSwayCode),
// and the texture coordinate is the quad corner. The
// authored corners span the sphere, so culling bounds hold for every orientation. The colour pass blends the three views
// around the camera direction (viewport.frag, viewport.depth.mask.frag); shadows use the nearest view.
bool impostorCoded() {
    return inTangent.w < -2.5 && inTangent.w > -63.5;
}

#ifdef SHADOW_PASS
// Row-vector matrices read as column-major: the shadow depth of a point is dot(depthAxis, point), growing away from the light.
mat4 shadowTransform() {
    int cascade = int(scene.shadowCascade + 0.5);
    return cascade < 4
        ? shadow.sceneToShadow[clamp(cascade, 0, 3)]
        : localLightData.spotShadowMatrices[clamp(cascade - 4, 0, 7)];
}
#endif

// Object-space direction from the impostor's centre to the camera, or to the light in the shadow pass.
vec3 impostorView(vec3 origin, vec4 orientation, vec3 size, vec3 center) {
    vec4 inverse = vec4(-orientation.xyz, orientation.w);
#ifdef SHADOW_PASS
    mat4 transform = shadowTransform();
    return rotateQuaternion(-vec3(transform[0][2], transform[1][2], transform[2][2]), inverse);
#else
    vec3 eyeWorld = vec3(scene.eyeX, scene.eyeY, scene.eyeZ) / scene.modelScale + center;
    return rotateQuaternion(eyeWorld - origin, inverse) / size - inTangent.xyz;
#endif
}

// Bake direction of an atlas cell, and the tangent of that view.
vec3 impostorFrameNormal(vec2 cell, float views) {
    vec2 e = cell / (views - 1.0) * 2.0 - 1.0;
    vec2 h = vec2(e.x + e.y, e.x - e.y) * 0.5;
    return normalize(vec3(h.x, max(1.0 - abs(h.x) - abs(h.y), 0.0), h.y));
}

vec3 impostorFrameTangent(vec3 normal) {
    return abs(normal.y) > 0.999 ? vec3(1.0, 0.0, 0.0) : normalize(cross(vec3(0.0, 1.0, 0.0), normal));
}

// Atlas coordinate of a point (offset from the sphere's centre, in radii) as the cell's orthographic view saw it. It runs
// past the cell at the quad's margin; the fragment shaders clamp it, as clamping corners would shrink the whole view.
vec2 impostorFrameUv(vec2 cell, vec3 offset, float views) {
    vec3 n = impostorFrameNormal(cell, views);
    vec3 t = impostorFrameTangent(n);
    return (cell + vec2(dot(offset, t) * 0.5 + 0.5, 0.5 - dot(offset, cross(n, t)) * 0.5)) / views;
}

void applyImpostor(vec3 toEye, out vec3 local, out vec3 normal, out vec3 tangent, out vec2 uv) {
    float views = -inTangent.w - 1.0;
    float radius = abs(inPosition.x - inTangent.x);
    vec3 view = vec3(toEye.x, max(toEye.y, 0.0), toEye.z);
    vec3 d = view / max(abs(view.x) + view.y + abs(view.z), 1e-5);
    vec2 grid = clamp(vec2(d.x + d.z, d.x - d.z) * 0.5 + 0.5, 0.0, 1.0) * (views - 1.0);
    vec2 corner = vec2(inTexCoord.x * 2.0 - 1.0, 1.0 - inTexCoord.y * 2.0);
#ifdef SHADOW_PASS
    // Shadows take the nearest view: the light moves slowly and its quad is never seen directly. The quad's unused normal
    // carries how far toward the light it stands, in radii (z / y, set by the baker): through the centre for dense crowns,
    // which shade their far side, or in front of the tree for bare twigs, which a quad through the centre would cover with
    // the whole silhouette's shadow. Moving it along the light leaves the shadow it casts on the ground where it was.
    vec2 cell = floor(grid + 0.5);
    normal = impostorFrameNormal(cell, views);
    tangent = impostorFrameTangent(normal);
    vec3 coded = decodeOctahedralNormal(inNormalOct);
    float lift = clamp(coded.z / max(coded.y, 1e-3), 0.0, 1.0);
    local = inTangent.xyz + (tangent * corner.x + cross(normal, tangent) * corner.y + normal * lift) * radius;
    uv = (cell + inTexCoord) / views;
#else
    // The quad faces the camera and samples the three views around it (SmartImposter's triangle blend), so walking around
    // a tree turns it smoothly instead of popping between views. A neighbour view sees the quad foreshortened by up to the
    // spacing between views; the 12% margin keeps the crown's edge inside it.
    normal = normalize(toEye);
    tangent = impostorFrameTangent(normal);
    local = inTangent.xyz + (tangent * corner.x + cross(normal, tangent) * corner.y) * (radius * 1.12);
    vec3 offset = (local - inTangent.xyz) / radius;
    vec2 base = min(floor(grid), vec2(views - 2.0));
    vec2 f = grid - base;
    vec2 a, b, c;
    vec3 w;
    if (f.x + f.y <= 1.0) {
        a = base;
        b = base + vec2(1.0, 0.0);
        c = base + vec2(0.0, 1.0);
        w = vec3(1.0 - f.x - f.y, f.x, f.y);
    } else {
        a = base + vec2(1.0);
        b = base + vec2(0.0, 1.0);
        c = base + vec2(1.0, 0.0);
        w = vec3(f.x + f.y - 1.0, 1.0 - f.x, 1.0 - f.y);
    }
    uv = impostorFrameUv(a, offset, views);
    impostorUvBC = vec4(impostorFrameUv(b, offset, views), impostorFrameUv(c, offset, views));
    impostorCellsAB = vec4(a, b);
    impostorCellCWeights = vec4(c, w.xy);
    impostorEyeViews = vec4(normal, views);
#endif
}

#if defined(GPU_INSTANCING) && !defined(GPU_SKINNING)
float applyLattice(uint slot, inout vec3 position, inout vec3 normal, inout vec3 tangent) {
    vec4 meta = latticeData.lattices[slot].invHalfSizeAndFlags;
    if (meta.w < 0.5)
        return 0.0;
    vec3 invHalf = meta.xyz;
    vec3 s = clamp(position * invHalf, -1.0, 1.0);
    vec3 uvw = (s + 1.0) * vec3(1.0, 0.5, 1.5);
    int ix = min(int(floor(uvw.x)), 1);
    int iy = 0;
    int iz = min(int(floor(uvw.z)), 2);
    vec3 f = uvw - vec3(float(ix), 0.0, float(iz));
    int base0 = (iz * 2 + iy) * 3 + ix;
    int base1 = ((iz + 1) * 2 + iy) * 3 + ix;
    vec3 c000 = latticeData.lattices[slot].nodes[base0].xyz;
    vec3 c100 = latticeData.lattices[slot].nodes[base0 + 1].xyz;
    vec3 c010 = latticeData.lattices[slot].nodes[base0 + 3].xyz;
    vec3 c110 = latticeData.lattices[slot].nodes[base0 + 4].xyz;
    vec3 c001 = latticeData.lattices[slot].nodes[base1].xyz;
    vec3 c101 = latticeData.lattices[slot].nodes[base1 + 1].xyz;
    vec3 c011 = latticeData.lattices[slot].nodes[base1 + 3].xyz;
    vec3 c111 = latticeData.lattices[slot].nodes[base1 + 4].xyz;
    vec3 d00 = mix(c000, c100, f.x);
    vec3 d10 = mix(c010, c110, f.x);
    vec3 d01 = mix(c001, c101, f.x);
    vec3 d11 = mix(c011, c111, f.x);
    vec3 d0 = mix(d00, d10, f.y);
    vec3 d1 = mix(d01, d11, f.y);
    vec3 displacement = mix(d0, d1, f.z);
    vec3 ux0 = mix(c100 - c000, c110 - c010, f.y);
    vec3 ux1 = mix(c101 - c001, c111 - c011, f.y);
    vec3 dDdx = mix(ux0, ux1, f.z) * invHalf.x;
    vec3 dDdy = mix(d10 - d00, d11 - d01, f.z) * (0.5 * invHalf.y);
    vec3 dDdz = (d1 - d0) * (1.5 * invHalf.z);
    mat3 jacobian = mat3(
        vec3(1.0, 0.0, 0.0) + dDdx,
        vec3(0.0, 1.0, 0.0) + dDdy,
        vec3(0.0, 0.0, 1.0) + dDdz);
    position += displacement;
    normal = cofactor(jacobian) * normal;
    tangent = jacobian * tangent;
    return clamp((length(displacement) - 0.05) / 0.24, 0.0, 1.0);
}

float applyDent(inout vec3 position, inout vec3 normal, inout vec3 tangent, float maxDepthScale) {
    uint strength = bitfieldExtract(poseDent.z, 24, 8);
    if (strength == 0u)
        return 0.0;
    ivec3 centerFixed = ivec3(bitfieldExtract(int(poseDent.x), 0, 16),
        bitfieldExtract(int(poseDent.x), 16, 16), bitfieldExtract(int(poseDent.y), 0, 16));
    float radius = float(bitfieldExtract(poseDent.y, 16, 16)) / 256.0;
    float depth = min(0.12 * float(strength) / 255.0, radius * 0.25) * maxDepthScale;
    if (radius <= 0.0)
        return 0.0;
    vec3 inward = normalize(vec3(bitfieldExtract(poseDent.z, 0, 8), bitfieldExtract(poseDent.z, 8, 8),
        bitfieldExtract(poseDent.z, 16, 8)) / 127.5 - 1.0);
    vec3 delta = position - vec3(centerFixed) / 256.0;
    float distanceToDent = length(delta);
    float t = clamp(distanceToDent / radius, 0.0, 1.0);
    float dentAmount = depth * (1.0 - smoothstep(0.0, 1.0, t));
    position += inward * dentAmount;
    if (distanceToDent > 0.0001 && t < 1.0) {
        vec3 gradient = delta * (-depth * 6.0 * t * (1.0 - t) / (radius * distanceToDent));
        normal -= gradient * (dot(inward, normal) / (1.0 + dot(gradient, inward)));
        tangent += inward * dot(gradient, tangent);
    }
    return clamp((abs(dentAmount) - 0.02) / 0.09, 0.0, 1.0);
}

#ifndef SHADOW_PASS
vec3 applySurface(vec3 tint, vec3 localNormal) {
    uint dustPacked = poseSurface.x & 0x00FFFFFFu;
    if ((dustPacked | poseSurface.y) == 0u)
        return tint;
    vec3 a = abs(localNormal);
    int zone = a.z >= max(a.x, a.y) ? (localNormal.z < 0.0 ? 0 : 1)
        : a.x >= a.y ? (localNormal.x < 0.0 ? 2 : 3) : (localNormal.y > 0.0 ? 4 : 5);
    float dust = float(bitfieldExtract(dustPacked, zone * 4, 4)) / 15.0;
    float stain = float(bitfieldExtract(poseSurface.y, zone * 4, 4)) / 15.0;
    tint *= mix(vec3(1.0), vec3(0.58, 0.42, 0.29), dust * 0.72);
    return tint * mix(vec3(1.0), vec3(0.55, 0.17, 0.12), stain * 0.8);
}
#endif
#endif

// Plants say which limb a vertex belongs to with a code of 64 + 32 * flex (0..60) + limb (0..31), see LimbSway: flex grows from
// the trunk to the twigs, and every vertex of a limb, its twigs and its leaves shares the limb number. Solid meshes multiply the
// handedness in tangent w by the code (a plain tangent has a magnitude of 1). Foliage cards, whose w is the wind weight, keep the
// code in tangent z.
bool foliageSwayCoded() {
    return inTangent.w > -1.5 && inTangent.w < -0.04 && inTangent.z > 63.5;
}

float limbSwayCode() {
    if (abs(inTangent.w) > 63.5)
        return abs(inTangent.w) - 64.0;
    return foliageSwayCoded() ? inTangent.z - 64.0 : -1.0;
}

// Hash without sine (Hoskins): fract(sin(x) * big) loses precision on the GPU at world coordinates in the thousands.
float hash12(vec2 p) {
    vec3 p3 = fract(vec3(p.xyx) * 0.1031);
    p3 += dot(p3, p3.yzx + 33.33);
    return fract((p3.x + p3.y) * p3.z);
}

vec4 windCorners(vec2 cell) {
    return vec4(hash12(cell), hash12(cell + vec2(1, 0)),
                hash12(cell + vec2(0, 1)), hash12(cell + vec2(1, 1)));
}

#ifndef SHADOW_PASS
// Foliage cards carry a wind weight in the tangent they do not otherwise use: no tangent (xyz zero) and a negative w, where
// -w - 0.05 runs from 0 at the root to 1 at the tip. Anything else, including mirrored normal-mapped meshes, gets no sway.
// The tangent xy may also carry the distance fade (far, near, in metres), which is told apart from a real unit tangent by its
// length: a fade-coded tangent has xyz length of at least 2 (the far fade is never under 2 m).
bool foliageFadeCoded() {
    return inTangent.w > -1.5 && inTangent.w < -0.04 && !foliageSwayCoded() && dot(inTangent.xyz, inTangent.xyz) > 4.0;
}

float foliageWindWeight() {
    bool noTangent = dot(inTangent.xyz, inTangent.xyz) < 1e-6;
    return (noTangent || foliageFadeCoded()) && inTangent.w > -1.5 && inTangent.w < -0.04 ? clamp(-inTangent.w - 0.05, 0.0, 1.0) : 0.0;
}

// Shrinks a fade-coded foliage vertex into the ground by the distance from the camera to the tuft's base, every frame. Each tuft
// has its own random threshold (hashed from where it stands), so a field thins out gradually with distance instead of shrinking
// together along one ring that would travel with the player: a tuft starts to shrink somewhere between 50% and 82% of the far
// distance and is gone 18% of it later. Cards (near distance above zero) are the opposite: each appears at a random distance
// within 3 m past the near distance, where the blades are already thinning out.
vec3 applyFoliageFade(vec3 world, vec3 base, vec3 center, out float foliageAlpha) {
    foliageAlpha = 1.0;
    if (!foliageFadeCoded())
        return world;
    vec3 eyeWorld = vec3(scene.eyeX, scene.eyeY, scene.eyeZ) / scene.modelScale + center;
    float distanceToEye = distance(base, eyeWorld);
    float far = inTangent.x;
    float near = inTangent.y;
    vec3 r3 = fract(vec3(floor(base.xz * 13.0).xyx) * 0.1031);
    r3 += dot(r3, r3.yzx + 33.33);
    float roll = fract((r3.x + r3.y) * r3.z);
    float shrinkStart = far * (0.50 + 0.32 * roll);
    float scale = 1.0 - smoothstep(shrinkStart, shrinkStart + far * 0.18, distanceToEye);
    if (near > 0.0) {
        float growStart = near + 2.4 * roll;
        scale *= smoothstep(growStart, growStart + 0.6, distanceToEye);
    } else if (far > 0.0) {
        foliageAlpha = clamp(scale * 1.35, 0.0, 1.0);
    }
    return base + (world - base) * scale;
}

vec3 windOffset(vec2 p, vec4 corners, vec4 wind, float phase, float weightSquared) {
    vec2 f = fract(p);
    f = f * f * (3.0 - 2.0 * f);
    vec2 row = mix(corners.xz, corners.yw, f.x);
    float gust = mix(row.x, row.y, f.y);
    // Three-scale SpeedTree / Ghost of Tsushima foliage wind:
    // 1. Slow coherent whole-canopy gust lean, 2. Mid-frequency bough bobbing, 3. Crisp leaf flutter.
    float canopyLean = sin(wind.z * 0.95 + dot(floor(p * 0.5), vec2(1.7, 2.3))) * 0.5 + 0.5;
    float slowSway = sin(wind.z * 1.85 + phase * 0.55);
    float leafFlutter = sin(wind.z * 6.8 + phase * 3.1 + dot(p, vec2(4.7, 3.3))) * (0.45 + 0.55 * gust);
    vec2 dir = length(wind.xy) > 1e-4 ? normalize(wind.xy) : vec2(0.8, -0.6);
    vec2 across = vec2(-dir.y, dir.x);
    float macroBend = (gust * 0.72 + canopyLean * 0.34 + slowSway * 0.20) * wind.w * weightSquared;
    float microBend = leafFlutter * 0.095 * wind.w * weightSquared;
    vec2 xz = dir * (macroBend * 0.32) + across * (microBend * 0.24 + slowSway * 0.045 * wind.w * weightSquared);
    return vec3(xz.x, -abs(macroBend) * 0.055 + leafFlutter * 0.016 * wind.w * weightSquared, xz.y);
}

vec3 bendFoliage(vec3 world) {
    float weight = foliageWindWeight();
    if (weight <= 0.0 || (shadow.wind.w <= 0.0 && shadow.previousWind.w <= 0.0))
        return world;
    vec2 base = world.xz * 0.035;
    float phase = dot(world.xz, vec2(0.9, 0.7)) * 0.6;
    vec2 p = base - shadow.wind.xy * shadow.wind.z * 0.9;
    vec4 corners = windCorners(floor(p));
    vec3 current = windOffset(p, corners, shadow.wind, phase, weight * weight);
    if (shadow.previousWind.w >= 0.0) {
        vec2 prior = base - shadow.previousWind.xy * shadow.previousWind.z * 0.9;
        // A scroll usually stays within the same lattice cell for consecutive frames.
        if (any(notEqual(floor(prior), floor(p))))
            corners = windCorners(floor(prior));
        vec3 previous = windOffset(prior, corners, shadow.previousWind, phase, weight * weight);
        deformation = (previous - current) * scene.modelScale;
    }
    return world + current;
}
#endif

// Three layers, in metres: the whole plant leans with height, each limb swings on its own rhythm and carries its twigs and leaves,
// and the leaf tips tremble. The first two depend only on the height, the limb and the flex, so joined parts stay joined.
// The renderer widens the culling bounds of these meshes by the largest offset (LimbSway.Reach).
vec3 limbOffset(vec3 world, vec3 root, vec4 wind, float flex, float limb, float leaf) {
    vec2 p = root.xz * 0.035 - wind.xy * wind.z * 0.12;
    vec4 corners = windCorners(floor(p));
    vec2 f = fract(p);
    f = f * f * (3.0 - 2.0 * f);
    vec2 row = mix(corners.xz, corners.yw, f.x);
    float gust = 0.35 + 0.65 * mix(row.x, row.y, f.y);
    float plantPhase = hash12(root.xz) * 6.2832;
    float limbPhase = plantPhase + limb * 2.3999;
    float limbRate = 1.3 + 0.9 * fract(limb * 0.618);
    vec3 along = vec3(wind.x, 0.0, wind.y);
    vec3 across = vec3(-wind.y, 0.0, wind.x);

    float height = max(world.y - root.y, 0.0);
    float lean = 0.020 * height * min(height / 8.0, 1.0);
    vec3 offset = (along * (0.6 + 0.4 * sin(wind.z * 0.9 + plantPhase)) + across * (0.25 * sin(wind.z * 0.7 + plantPhase * 1.7))) * lean;

    vec3 swing = along * (0.35 + 0.65 * sin(wind.z * limbRate + limbPhase))
        + across * (0.45 * sin(wind.z * limbRate * 0.83 + limbPhase * 1.3))
        + vec3(0.0, 0.55 * sin(wind.z * limbRate * 1.21 + limbPhase * 0.7), 0.0);
    offset += swing * (0.42 * flex);

    float tremblePhase = dot(world, vec3(3.1, 2.3, 2.7));
    vec3 tremble = along * (0.5 + 0.5 * sin(wind.z * 5.3 + tremblePhase)) + vec3(0.0, 0.7 * sin(wind.z * 6.7 + tremblePhase * 1.4), 0.0);
    offset += tremble * (0.06 * leaf);
    return offset * (gust * wind.w);
}

vec3 swayLimb(vec3 world, vec3 root, float code) {
#ifdef SHADOW_PASS
    if (shadow.wind.w <= 0.0)
        return world;
#else
    if (shadow.wind.w <= 0.0 && shadow.previousWind.w <= 0.0)
        return world;
#endif
    float limb = mod(code, 32.0);
    float flex = floor(code / 32.0) / 60.0;
    float leaf = foliageSwayCoded() ? clamp(-inTangent.w - 0.05, 0.0, 1.0) : 0.0;
    vec3 current = limbOffset(world, root, shadow.wind, flex, limb, leaf);
#ifndef SHADOW_PASS
    if (shadow.previousWind.w >= 0.0)
        deformation = (limbOffset(world, root, shadow.previousWind, flex, limb, leaf) - current) * scene.modelScale;
#endif
    return world + current;
}

// The shadows of these plants follow the sway. Grass and other foliage cards keep still shadows.
vec3 applyWind(vec3 world, vec3 root) {
    float code = limbSwayCode();
    if (code >= 0.0)
        return swayLimb(world, root, code);
#ifdef SHADOW_PASS
    return world;
#else
    return bendFoliage(world);
#endif
}

#ifdef GPU_SKINNING
mat4 skinAt(uint offset) {
    return inWeights.x * palette.joints[offset + inJoints.x]
              + inWeights.y * palette.joints[offset + inJoints.y]
              + inWeights.z * palette.joints[offset + inJoints.z]
              + inWeights.w * palette.joints[offset + inJoints.w];
}
#endif

void main() {
#ifndef SHADOW_PASS
    deformation = vec3(0.0);
    impostorCellsAB = vec4(0.0);
    impostorCellCWeights = vec4(0.0, 0.0, 1.0, 0.0);
    impostorUvBC = vec4(0.0);
    impostorEyeViews = vec4(0.0, 1.0, 0.0, 2.0);
    outDeformLocal = vec4(0.0);
#endif
    vec3 inNormal = decodeOctahedralNormal(inNormalOct);
    vec3 center = vec3(scene.modelCenterX, scene.modelCenterY, scene.modelCenterZ);
    vec3 position;
    vec3 normal;
    vec3 tangent;
    float tangentSign = inTangent.w;
    vec2 outputUv = inTexCoord;
#ifdef GPU_INSTANCING
    float impostorScale = poseScale.y;
#else
    float impostorScale = scene.instanceScale.y;
#endif
#ifdef GPU_INSTANCING
    vec3 localPosition = inPosition;
    vec3 localNormal = inNormal;
    vec3 localTangent = inTangent.xyz;
#ifdef GPU_SKINNING
    uint offset = posePaletteOffset & 0x3fffffffu;
    mat4 skin = skinAt(offset);
    localPosition = (skin * vec4(inPosition, 1.0)).xyz;
    mat3 skin3 = mat3(skin);
    localNormal = cofactor(skin3) * inNormal;
    localTangent = skin3 * inTangent.xyz;
#else
    uint latticeSlot = poseSurface.x >> 24;
    float deformScrape = 0.0;
    if (latticeSlot > 0u && latticeSlot <= uint(latticeData.lattices.length())) {
        float latticeScrape = applyLattice(latticeSlot - 1u, localPosition, localNormal, localTangent);
        float dentScrape = bitfieldExtract(poseDent.z, 24, 8) > 0u
            ? applyDent(localPosition, localNormal, localTangent, 0.45)
            : 0.0;
        deformScrape = clamp(max(latticeScrape, dentScrape), 0.0, 1.0);
    } else {
        deformScrape = applyDent(localPosition, localNormal, localTangent, 1.0);
    }
#ifndef SHADOW_PASS
    outDeformLocal = vec4(inPosition, deformScrape);
#endif
#endif
#ifndef GPU_SKINNING
    if (impostorCoded()) {
        applyImpostor(impostorView(posePosition, poseOrientation, poseScale, center), localPosition, localNormal, localTangent, outputUv);
        tangentSign = 1.0;
    }
#ifndef SHADOW_PASS
    else if (bitfieldExtract(poseDent.z, 24, 8) == 0u && poseDent.x != 0u) {
        uint fbCols = (poseDent.x & 0xFu) + 1u;
        uint fbRows = ((poseDent.x >> 4) & 0xFu) + 1u;
        uint fbFrameA = (poseDent.x >> 8) & 0xFFu;
        uint fbFrameB = (poseDent.x >> 16) & 0xFFu;
        float fbBlend = float((poseDent.x >> 24) & 0xFFu) / 255.0;
        vec2 fbGrid = vec2(float(fbCols), float(fbRows));
        vec2 cellA = vec2(float(fbFrameA % fbCols), float(fbFrameA / fbCols));
        vec2 cellB = vec2(float(fbFrameB % fbCols), float(fbFrameB / fbCols));
        outputUv = (cellA + inTexCoord) / fbGrid;
        impostorUvBC = vec4((cellB + inTexCoord) / fbGrid, fbBlend, 0.0);
    }
#endif
#endif
    vec3 world = rotateQuaternion(localPosition * poseScale, poseOrientation) + posePosition;
    float foliageAlpha = 1.0;
#ifndef GPU_SKINNING
#ifndef SHADOW_PASS
    world = applyFoliageFade(world, posePosition, center, foliageAlpha);
#endif
    world = applyWind(world, posePosition);
#endif
    position = (world - center) * scene.modelScale;
    normal = rotateQuaternion(localNormal / poseScale, poseOrientation);
    tangent = rotateQuaternion(localTangent * poseScale, poseOrientation);
    vec3 instanceTint = scene.baseColor.rgb * poseTint.rgb;
#if !defined(GPU_SKINNING) && !defined(SHADOW_PASS)
    instanceTint = applySurface(instanceTint, inNormal);
#endif
    float instanceOpacity = poseTint.a * foliageAlpha;
#else
    float foliageAlpha = 1.0;
    if (scene.instanceEnabled > 0.5) {
        vec3 objectPosition = inPosition;
        vec3 objectNormal = inNormal;
        vec3 objectTangent = inTangent.xyz;
        if (impostorCoded()) {
            applyImpostor(impostorView(scene.instancePosition, scene.instanceOrientation, scene.instanceScale.xyz, center),
                objectPosition, objectNormal, objectTangent, outputUv);
            tangentSign = 1.0;
        }
        vec3 scaledPosition = objectPosition * scene.instanceScale.xyz;
        vec3 world = rotateQuaternion(scaledPosition, scene.instanceOrientation) + scene.instancePosition;
#ifndef SHADOW_PASS
        world = applyFoliageFade(world, scene.instancePosition, center, foliageAlpha);
#endif
        world = applyWind(world, scene.instancePosition);
        position = (world - center) * scene.modelScale;
        normal = rotateQuaternion(objectNormal / scene.instanceScale.xyz, scene.instanceOrientation);
        tangent = rotateQuaternion(objectTangent * scene.instanceScale.xyz, scene.instanceOrientation);
    } else {
        float sineY = sin(scene.angle);
        float cosineY = cos(scene.angle);
        float sineX = sin(scene.angle * 0.65);
        float cosineX = cos(scene.angle * 0.65);
        mat3 spin = mat3(vec3(cosineY, sineX * sineY, -cosineX * sineY),
                         vec3(0.0, cosineX, sineX),
                         vec3(sineY, -sineX * cosineY, cosineX * cosineY));
        position = spin * ((inPosition - center) * scene.modelScale);
        normal = spin * inNormal;
        tangent = spin * inTangent.xyz;
    }
    vec3 instanceTint = scene.baseColor.rgb;
    float instanceOpacity = (scene.instanceEnabled > 0.5 ? scene.instanceScale.w : 1.0) * foliageAlpha;
#endif
#ifdef SHADOW_PASS
    // Row-vector System.Numerics matrices read as column-major mat4 are their transposes, so M * v applies v * M.
    gl_Position = shadowTransform() * vec4(position, 1.0);
#ifdef SHADOW_MASK
    texCoord = outputUv;
#endif
    return;
#else
    motionIndex = 1.0;
#ifdef GPU_SKINNING
    if ((posePaletteOffset & 0x80000000u) != 0u) {
        mat4 root = palette.joints[offset - 1u];
        uint previous = offset - 1u - uint(root[3][3]);
        vec3 priorLocal = (skinAt(previous) * vec4(inPosition, 1.0)).xyz;
        deformation = ((root * vec4(priorLocal, 1.0)).xyz - world) * scene.modelScale;
        motionIndex = -1.0;
    } else if ((posePaletteOffset & 0x40000000u) != 0u) {
        motionIndex = -2.0;
    }
#elif defined(GPU_INSTANCING)
    motionIndex += float(poseSurface.y >> 24);
#elif !defined(GPU_INSTANCING)
    motionIndex = max(scene.baseColor.a, 1.0);
#endif
#ifndef GPU_SKINNING
    // ViewportSwell.SurfaceTag. Foam and water evaluate the same world-space field.
    if (shadow.waveTime.y > 0.5 && inTexCoord.y == -4096.0) {
        vec2 p = position.xz / scene.modelScale + center.xz;
        float attenuation = smoothstep(0.0, 0.85, inTexCoord.x);
        vec3 swell = vec3(0.0);
        for (int i = 0; i < 4; ++i) {
            vec4 h = shadow.wave[i];
            float phase = dot(h.xy, p) - h.z * shadow.waveTime.x;
            swell += vec3(h.xy * cos(phase), sin(phase)) * (h.w * attenuation);
        }
        // Radial pressure pulses from the most recent swimmer contacts.
        for (int i = 0; i < 4; ++i) {
            vec4 pulse = shadow.ripple[i];
            vec2 delta = p - pulse.xy;
            float r2 = dot(delta, delta);
            if (pulse.w <= 0.0 || r2 > 6.25) continue;
            float r = sqrt(r2);
            float d = r - (0.12 + pulse.z * 1.35);
            float amp = pulse.w * attenuation * exp(-9.0 * d * d - 1.7 * pulse.z);
            float phase = 10.0 * d;
            float crest = amp * cos(phase);
            swell.z += crest;
            swell.xy += (-18.0 * d * crest - 10.0 * amp * sin(phase)) * delta / max(r, 0.001);
        }
        position.y += swell.z * scene.modelScale;
        normal = vec3(-swell.x, 1.0, -swell.y);
    }
#endif
    worldPosition = position;
    float normalLenSq = dot(normal, normal);
    worldNormal = normalLenSq > 1e-12 ? normal * inversesqrt(normalLenSq) : vec3(0.0, 1.0, 0.0);
#ifndef GPU_SKINNING
    if (foliageFadeCoded() || foliageSwayCoded())
        tangent = vec3(0.0);
    if (abs(tangentSign) > 63.5)
        tangentSign = sign(tangentSign);
#endif
    float tangentLenSq = dot(tangent, tangent);
    worldTangent = tangentLenSq > 1e-12 ? vec4(tangent * inversesqrt(tangentLenSq), tangentSign) : vec4(0.0, 0.0, 0.0, 1.0);
#ifndef GPU_SKINNING
    // Handedness is always positive here, so w also carries the sphere radius (scene units) that scales the baked depth.
    if (impostorCoded())
        worldTangent.w = 2.0 + abs(inPosition.x - inTangent.x) * impostorScale * scene.modelScale;
#endif

    vec3 eye = vec3(scene.eyeX, scene.eyeY, scene.eyeZ);
    vec3 forward = normalize(-eye);
    vec3 right = normalize(cross(forward, vec3(0.0, 1.0, 0.0)));
    vec3 up = cross(right, forward);
    vec3 relativePosition = position - eye;
    float depth = dot(relativePosition, forward);
    gl_Position = vec4(dot(relativePosition, right) * scene.projection.x,
                       -dot(relativePosition, up) * scene.projection.y,
                       depth * scene.projection.z + scene.projection.w, depth);
    gl_Position.xy += shadow.jitter.xy * gl_Position.w;
    color = vec4(inColor.rgb * instanceTint, instanceOpacity);
    texCoord = outputUv;
    outInstanceTint = instanceTint;
    if (scene.shadowCascade < -0.5) {
        uint cmdIdx = uint(int(-scene.shadowCascade - 0.5)) + uint(gl_DrawIDARB);
        outBindlessMaterialId = int(bindlessDrawMap.materialIds[cmdIdx]);
    } else {
        outBindlessMaterialId = -1;
    }
#endif
}
