#version 450
// One grass blade as a procedural triangle strip bent along a length-preserving cubic Bezier curve.
// Implements Ghost of Tsushima / Mithzzx/grass-flow (MIT) wind gusts, tip flapping, view-space thickening,
// and per-pixel spherical normal rounding inputs. Compiled with -DSHADOW_PASS for LOD0 directional shadows.
layout(location = 0) in vec3 root;
layout(location = 1) in uvec4 packed0; // height/width, facing/phase/lean/blossom, push, terrain normal
layout(location = 2) in uvec2 packed1; // root colour + stiffness, tip colour + dryness

invariant gl_Position;

layout(std140, set = 0, binding = 0) uniform GrassUniforms {
    mat4 hizWorldToClip;
    vec4 frustumPlanes[6];
    vec4 hiZParams;
    vec4 hiZExtent;
    vec4 eye;
    vec4 ring;
    vec4 heightInfo;
    vec4 sizes;
    vec4 blade;
    vec4 capacity;
    vec4 rootColor;        // rgb: root, w: viewSpaceThicken
    vec4 midColor;         // rgb: mid, w: normalRounding
    vec4 tipColor;         // rgb: tip, w: translucency
    vec4 dryColor;         // rgb: dry, w: specularStrength
    vec4 blossomColor;     // rgb: blossom, w: specularPower
    vec4 accentColor;      // rgb: accent, w: shadowSoftness
    vec4 windShading;      // x: aoStrength, y: windGustStrength, z: windFlutterStrength, w: unused
    vec4 interactors[8];
} field;

layout(std140, set = 1, binding = 1) uniform SceneUniforms {
    mat4 sceneToShadow[4];
    vec4 wind;
    vec4 jitter;
    vec4 previousWind;
    vec4 wave[4];
    vec4 waveTime;
    vec4 ripple[4];
    vec4 splitDepths;
    vec4 texelSizes;
    vec4 parameters;
    vec4 fogColor;
    vec4 fogDistances;
    vec4 lightDirection;
    vec4 lightColor;
    vec4 skyAmbient;
    vec4 groundAmbient;
    vec4 atmosphereParams;
    vec4 localLightCount;
    vec4 localLightPosRange[4];
    vec4 localLightColor[4];
    vec4 localLightDirOuter[4];
    vec4 skySh[9];
    vec4 cloudShadow;
    vec4 rainRegion;
    vec4 rainWeather;
    vec4 rainCellMeta;
    vec4 rainCells[12];
} shadow;

#ifndef SHADOW_PASS
layout(location = 0) out vec3 vWorldPosition;
layout(location = 1) out vec3 vRotNormalL;
layout(location = 2) out vec3 vRotNormalR;
layout(location = 3) out vec3 vDeformation;
layout(location = 4) out vec3 vGroundNormal;
layout(location = 5) out vec3 vRootColor;
layout(location = 6) out vec3 vMidColor;
layout(location = 7) out vec3 vTipColor;
layout(location = 8) out vec4 vBladeParams; // x: t, y: widthPercent, z: gust, w: farFactor
layout(location = 9) flat out vec2 vBlossomCloud; // x: blossom, y: cloudShadow
layout(location = 10) out vec3 vAmbientIrradiance;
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
    vec4 instanceScale; // x: segments of the strip
    vec4 projection;
} scene;

const float PI = 3.14159265359;

#ifndef SHADOW_PASS
vec2 cloudGradient(vec2 cell) {
    float h = fract(sin(dot(cell, vec2(127.1, 311.7))) * 43758.5453);
    float a = h * 6.28318530718;
    return vec2(cos(a), sin(a));
}

float cloudGradientNoise(vec2 p) {
    vec2 i = floor(p);
    vec2 f = fract(p);
    vec2 u = f * f * (3.0 - 2.0 * f);
    return mix(mix(dot(cloudGradient(i), f), dot(cloudGradient(i + vec2(1.0, 0.0)), f - vec2(1.0, 0.0)), u.x),
               mix(dot(cloudGradient(i + vec2(0.0, 1.0)), f - vec2(0.0, 1.0)), dot(cloudGradient(i + vec2(1.0, 1.0)), f - vec2(1.0, 1.0)), u.x),
               u.y);
}

float cloudField(vec2 plane, float time) {
    float phase = time * (6.28318530718 / 240.0);
    vec2 cs1 = vec2(cos(phase), sin(phase));
    vec2 p = plane / 1150.0;
    const mat2 turn = mat2(0.8, -0.6, 0.6, 0.8);
    float n = 0.5 * cloudGradientNoise(p + cs1 * 0.22);
    p = turn * p * 2.03 + vec2(17.1, 3.7);
    vec2 cs2 = vec2(cos(phase * 2.0 + 3.4), sin(phase * 2.0 + 3.4));
    n += 0.25 * cloudGradientNoise(p + cs2 * 0.32);
    float big = cloudGradientNoise(plane / 5200.0 + vec2(9.1, 2.7) + cs1 * 0.12);
    float mid = cloudGradientNoise(plane / 2300.0 + vec2(3.3, 6.1));
    return clamp(n * 1.15 + 0.5 + big * 0.55 + mid * 0.18, 0.0, 1.0);
}

float cloudShadowFactor(vec3 trueWorldPos) {
    float strength = shadow.cloudShadow.x;
    float coverage = shadow.cloudShadow.w;
    if (strength <= 0.0 || coverage <= 0.01)
        return 1.0;
    vec3 sunDir = normalize(shadow.lightDirection.xyz);
    const float cloudAltitude = 1800.0;
    float travel = max(cloudAltitude - trueWorldPos.y, 0.0) / max(sunDir.y, 0.15);
    vec2 fieldPos = trueWorldPos.xz + sunDir.xz * travel - shadow.cloudShadow.yz;
    float n = cloudField(fieldPos, shadow.wind.z);
    float threshold = mix(0.72, 0.34, coverage) + 0.02;
    float density = smoothstep(threshold - 0.05, threshold + 0.25, n);
    return 1.0 - strength * density;
}

vec3 skyIrradiance(vec3 n) {
    vec3 e = shadow.skySh[0].rgb * 0.282095
           + shadow.skySh[1].rgb * (0.488603 * n.y)
           + shadow.skySh[2].rgb * (0.488603 * n.z)
           + shadow.skySh[3].rgb * (0.488603 * n.x)
           + shadow.skySh[4].rgb * (1.092548 * n.x * n.y)
           + shadow.skySh[5].rgb * (1.092548 * n.y * n.z)
           + shadow.skySh[6].rgb * (0.315392 * (3.0 * n.z * n.z - 1.0))
           + shadow.skySh[7].rgb * (1.092548 * n.x * n.z)
           + shadow.skySh[8].rgb * (0.546274 * (n.x * n.x - n.y * n.y));
    return max(e, vec3(0.0));
}
#endif

float hash12(vec2 p) {
    vec3 p3 = fract(vec3(p.xyx) * 0.1031);
    p3 += dot(p3, p3.yzx + 33.33);
    return fract((p3.x + p3.y) * p3.z);
}

float valueNoise(vec2 p) {
    vec2 i = floor(p);
    vec2 f = p - i;
    f = f * f * (3.0 - 2.0 * f);
    return mix(mix(hash12(i), hash12(i + vec2(1.0, 0.0)), f.x),
               mix(hash12(i + vec2(0.0, 1.0)), hash12(i + vec2(1.0, 1.0)), f.x), f.y);
}

// Rolling macro gust waves + per-blade micro flutter + tip flapping (after GrassFlow).
vec2 windBend(vec4 wind, float phase, float stiffness, float windFade, out float gust, out vec2 tipExtra) {
    vec2 dir = length(wind.xy) > 1e-4 ? normalize(wind.xy) : vec2(0.8, -0.6);
    vec2 across = vec2(-dir.y, dir.x);
    vec2 p = vec2(dot(root.xz, dir) * 0.055 - wind.z * 0.45, dot(root.xz, across) * 0.024);
    float macroWave = valueNoise(p) * 0.68 + valueNoise(p * 2.5 + 17.0) * 0.32;
    gust = macroWave;

    float stiffScale = (2.0 - stiffness) * windFade;
    float gustStrength = field.windShading.y;
    float flutterStrength = field.windShading.z;
    float activeWind = wind.w * stiffScale;

    float flutter = sin(wind.z * 7.5 + phase * 6.2832 + dot(root.xz, vec2(0.85, 0.65))) * flutterStrength * (0.45 + 0.95 * macroWave);
    float tipFlutter = sin(wind.z * 16.0 + phase * 18.8495) * macroWave * flutterStrength * 0.85;

    float macroPush = (0.14 + 0.95 * macroWave * macroWave) * gustStrength;
    vec2 baseBend = (dir * macroPush + (dir * 0.55 + across * 0.85) * flutter) * activeWind;
    tipExtra = (dir * (macroPush * (0.45 + 0.70 * macroWave)) + (dir * 0.4 + across * 0.9) * tipFlutter) * activeWind;
    return baseBend;
}

// Control points stay constrained to their segment radii, so bent blades lower organically instead of stretching.
void bladeCurve(vec2 rest, vec2 windBase, vec2 tipExtra, float height, float t, out vec3 point, out vec3 direction) {
    vec2 midBend = rest * 0.55 + windBase * 0.65;
    vec2 tipBend = rest * 1.35 + windBase * 1.45 + tipExtra;
    vec3 p1 = normalize(vec3(rest.x * 0.14, 1.0, rest.y * 0.14)) * (height * 0.33);
    vec3 p2 = normalize(vec3(midBend.x, 1.0, midBend.y)) * (height * 0.66);
    vec3 p3 = normalize(vec3(tipBend.x, 1.0, tipBend.y)) * height;
    float u = 1.0 - t;
    point = 3.0 * u * u * t * p1 + 3.0 * u * t * t * p2 + t * t * t * p3;
    direction = u * u * p1 + 2.0 * u * t * (p2 - p1) + t * t * (p3 - p2);
}

void main() {
    vec2 size = unpackHalf2x16(packed0.x);
    vec4 shape = unpackUnorm4x8(packed0.y);
    vec2 push = unpackSnorm2x16(packed0.z);
    vec2 groundXZ = unpackSnorm2x16(packed0.w);
    vec3 ground = vec3(groundXZ.x, sqrt(max(1.0 - dot(groundXZ, groundXZ), 0.0)), groundXZ.y);
    vec4 rootTone = unpackUnorm4x8(packed1.x);
    vec4 tipTone = unpackUnorm4x8(packed1.y);

    float stiffness = clamp(rootTone.a, 0.72, 1.0);
    float dryness = tipTone.a;

    vec3 center = vec3(scene.modelCenterX, scene.modelCenterY, scene.modelCenterZ);
    vec3 eye = vec3(scene.eyeX, scene.eyeY, scene.eyeZ);
    vec3 worldEye = eye / max(scene.modelScale, 1e-4) + center;
    vec3 toEye = worldEye - root;
    float eyeDist = length(toEye);
    float windFade = 1.0 - smoothstep(75.0, 125.0, eyeDist);

    float t = float(gl_VertexIndex / 2) / max(scene.instanceScale.x, 1.0);
    float side = (gl_VertexIndex & 1) == 0 ? -1.0 : 1.0;
    bool blossom = shape.w > 0.5;

    float angle = shape.x * 6.2832;
    vec2 facing = vec2(cos(angle), sin(angle));
    vec2 rest = facing * shape.z + push * 2.6;

    float gust;
    vec2 tipExtra;
    vec2 windBase = windBend(shadow.wind, shape.y, stiffness, windFade, gust, tipExtra);
    vec3 spine;
    vec3 along;
    bladeCurve(rest, windBase, tipExtra, size.x, t, spine, along);

    vec3 right = vec3(-facing.y, 0.0, facing.x);
    float taper = t >= 1.0 ? 0.0 : mix(0.70, 1.0, smoothstep(0.0, 0.18, t)) * (1.0 - pow(t, 1.4) * 0.92);
    if (blossom)
        taper = t >= 1.0 ? 0.45 : mix(0.42, 1.85, smoothstep(0.76, 0.96, t));

#ifdef SHADOW_PASS
    if (eyeDist > 15.0) {
        gl_Position = vec4(2.0, 2.0, 2.0, 1.0);
        return;
    }
    vec3 shadowWorld = root + spine + right * (side * taper * size.y * 0.5);
    vec3 shadowPos = (shadowWorld - center) * scene.modelScale;
    int cascade = clamp(int(scene.shadowCascade + 0.5), 0, 3);
    gl_Position = shadow.sceneToShadow[cascade] * vec4(shadowPos, 1.0);
    return;
#else
    vDeformation = vec3(0.0);
    if (shadow.previousWind.w >= 0.0) {
        float ignoredGust;
        vec2 prevTipExtra;
        vec2 prevWindBase = windBend(shadow.previousWind, shape.y, stiffness, windFade, ignoredGust, prevTipExtra);
        vec3 prevSpine;
        vec3 prevAlong;
        bladeCurve(rest, prevWindBase, prevTipExtra, size.x, t, prevSpine, prevAlong);
        vDeformation = (prevSpine - spine) * scene.modelScale;
    }

    // Gentle camera turn only when nearly parallel to the view ray, combined with GrassFlow view-space thickening below.
    vec2 toEyeXZ = normalize(toEye.xz + vec2(1e-5, 0.0));
    vec3 screenRight = vec3(-toEyeXZ.y, 0.0, toEyeXZ.x);
    float turned = dot(right, screenRight);
    vec3 alignedScreenRight = screenRight * (turned < 0.0 ? -1.0 : 1.0);
    vec3 bladeRight = normalize(mix(alignedScreenRight, right, smoothstep(0.08, 0.55, abs(turned))));

    vec3 world = root + spine + bladeRight * (side * taper * size.y * 0.5);
    vec3 position = (world - center) * scene.modelScale;

    // GrassFlow / Ghost of Tsushima view-space thickening when viewing a blade edge-on.
    float viewDotNormal = clamp(abs(dot(facing, toEyeXZ)), 0.0, 1.0);
    float thickenFactor = (1.0 - pow(viewDotNormal, 4.0)) * smoothstep(0.0, 0.22, viewDotNormal);
    float viewThicken = side * taper * size.y * 0.5 * thickenFactor * field.rootColor.w * scene.modelScale;

    // Per-pixel spherical normal rounding: rotate blade normal by +/- (PI * normalRounding) around the blade spine.
    vec3 spineDir = normalize(along + vec3(0.0, 1e-4, 0.0));
    vec3 bladeNormal = normalize(cross(bladeRight, spineDir));
    bladeNormal *= bladeNormal.y < 0.0 ? -1.0 : 1.0;
    float rotAngle = PI * field.midColor.w;
    float cosA = cos(rotAngle);
    float sinA = sin(rotAngle);
    vec3 rawEdge = bladeRight - spineDir * dot(bladeRight, spineDir);
    vec3 edgeRight = dot(rawEdge, rawEdge) > 1e-6 ? normalize(rawEdge) : bladeRight;
    vRotNormalL = normalize(bladeNormal * cosA - edgeRight * sinA);
    vRotNormalR = normalize(bladeNormal * cosA + edgeRight * sinA);
    vGroundNormal = ground;

    vec3 low = rootTone.rgb * rootTone.rgb;
    vec3 high = tipTone.rgb * tipTone.rgb;
    vec3 baseMid = mix(field.midColor.rgb, field.dryColor.rgb * 0.72, dryness);
    // Match the blade's per-instance luminance variation onto the mid tone as well.
    float tipLuma = max(dot(high, vec3(0.299, 0.587, 0.114)), 0.01);
    float refTipLuma = max(dot(mix(field.tipColor.rgb, field.dryColor.rgb, dryness), vec3(0.299, 0.587, 0.114)), 0.01);
    float midScale = blossom ? 1.0 : clamp(tipLuma / refTipLuma, 0.72, 1.28);
    vRootColor = low;
    vMidColor = baseMid * midScale;
    vTipColor = high;

    float farFactor = smoothstep(14.0, 75.0, eyeDist);
    vBladeParams = vec4(t, side * 0.5 + 0.5, gust, farFactor);
    vBlossomCloud = vec2(blossom ? 1.0 : 0.0, cloudShadowFactor(root));
    vec3 approxNormal = normalize(mix(bladeNormal, ground, mix(0.14, 0.78, farFactor)));
    if (shadow.skyAmbient.w > 0.5) {
        vAmbientIrradiance = shadow.jitter.z > 0.5
            ? skyIrradiance(approxNormal)
            : mix(shadow.groundAmbient.rgb, shadow.skyAmbient.rgb, approxNormal.y * 0.5 + 0.5);
    } else {
        vAmbientIrradiance = vec3(0.20);
    }
    vWorldPosition = position;

    vec3 forward = normalize(-eye);
    vec3 viewRight = normalize(cross(forward, vec3(0.0, 1.0, 0.0)));
    vec3 up = cross(viewRight, forward);
    vec3 relative = position - eye;
    float depth = dot(relative, forward);
    float viewX = dot(relative, viewRight) + viewThicken;
    gl_Position = vec4(viewX * scene.projection.x, -dot(relative, up) * scene.projection.y,
                       depth * scene.projection.z + scene.projection.w, depth);
    gl_Position.xy += shadow.jitter.xy * gl_Position.w;
#endif
}
