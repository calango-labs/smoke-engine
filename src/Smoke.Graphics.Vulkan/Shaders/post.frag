#version 450
#extension GL_GOOGLE_include_directive : require
#include "fsr-common.glsl"

layout(location = 0) in vec2 uv;
layout(location = 0) out vec4 outColor;

layout(set = 0, binding = 0) uniform sampler2D hdrColor;
layout(set = 0, binding = 1) uniform sampler2D bloomTex;
layout(set = 0, binding = 2) uniform sampler2D ssaoTex;
layout(set = 0, binding = 3) uniform sampler2D sceneDepth;
layout(set = 0, binding = 4) uniform sampler3D colorLut3D;
layout(std430, set = 0, binding = 5) readonly buffer ExposureBuffer {
    vec4 exposureData;
} autoExposure;
layout(set = 0, binding = 6) uniform sampler2D ssilTex;

layout(push_constant) uniform PostConstants {
    // x: exposure (> 0 enables ACES), y: splitToneEnabled, z: vignetteIntensity, w: dangerPulse
    vec4 exposureTone;
    // x: aoStrength, y: bloomIntensity, z: backdrop blur (0..1), w: 1 / backdrop chain weight
    vec4 aoBloom;
    // xy: sun UV, z: light shaft intensity, w: per-step decay.
    vec4 shafts;
    // rgb: shaft tint, w: 1 when the SSAO texture holds contact shadows.
    vec4 shaftColor;
    // x: saturation, y: contrast, z: olive (green to khaki), w: grading enabled.
    vec4 grade;
    // rgb: shadow tint, w: effective upscaler sharpness.
    vec4 gradeShadow;
    // rgb: highlight tint, w: flags (mode | (isUpscaling ? 4 : 0) | (autoExposure ? 8 : 0) | (lut3D ? 16 : 0) | (hable ? 32 : 0) | (filmic ? 64 : 0) | (easuPrecomputed ? 128 : 0)).
    vec4 gradeHighlight;
    // xy: scene UV scale (renderExtent / maxRenderExtent), zw: half-res UV scale (activeHalf / maxHalf).
    vec4 uvScales;
} pc;

float luma(vec3 c) {
    return fsrLuma(c);
}

vec2 clampSubRect(vec2 viewportUv, vec2 uvScale, vec2 texelSize) {
    vec2 halfTexel = texelSize * 0.5;
    return clamp(viewportUv * uvScale, halfTexel, uvScale - halfTexel);
}

// Display-referred grade: olive greens, saturation, contrast around mid grey, split toning.
vec3 colorGrade(vec3 c) {
    float greenness = max(c.g - max(c.r, c.b), 0.0);
    c.r += greenness * pc.grade.z * 0.55;
    c.g -= greenness * pc.grade.z * 0.12;
    float y = luma(c);
    c = mix(vec3(y), c, pc.grade.x);
    c = max((c - 0.35) * pc.grade.y + 0.35, 0.0);
    y = luma(c);
    return c * mix(pc.gradeShadow.rgb, pc.gradeHighlight.rgb, smoothstep(0.08, 0.75, y));
}

vec3 applyColorLut3D(vec3 c) {
    const float lutSize = 32.0;
    vec3 scale = vec3((lutSize - 1.0) / lutSize);
    vec3 offset = vec3(0.5 / lutSize);
    return textureLod(colorLut3D, clamp(c, 0.0, 1.0) * scale + offset, 0.0).rgb;
}

// Screen-space crepuscular rays: march toward the projected sun and gather unoccluded sky.
vec3 lightShafts(vec2 viewportUv, vec2 sceneScale, vec2 depthTexelSize) {
    vec2 toSun = pc.shafts.xy - viewportUv;
    float sunDistance = length(toSun);
    if (sunDistance > 1.35)
        return vec3(0.0);
    const int steps = 16;
    float marchScale = min(sunDistance, 0.85) / max(sunDistance, 1e-4);
    vec2 delta = toSun * marchScale / float(steps);
    float jitter = fract(52.9829189 * fract(dot(gl_FragCoord.xy, vec2(0.06711056, 0.00583715))));
    vec2 p = viewportUv + delta * jitter;
    float stepDecay = pow(pc.shafts.w, 40.0 / float(steps));
    float weight = 1.0;
    float accum = 0.0;
    for (int i = 0; i < steps; i++) {
        p += delta;
        if (any(lessThan(p, vec2(0.0))) || any(greaterThan(p, vec2(1.0))))
            break;
        float sky = texture(sceneDepth, clampSubRect(p, sceneScale, depthTexelSize)).r >= 0.99999 ? 1.0 : 0.0;
        accum += sky * weight;
        weight *= stepDecay;
    }
    accum /= float(steps) * 0.35;
    float falloff = 1.0 / (1.0 + sunDistance * sunDistance * 3.5);
    return pc.shaftColor.rgb * accum * falloff * pc.shafts.z;
}

vec3 acesFilm(vec3 x) {
    return clamp((x * (2.51 * x + 0.03)) / (x * (2.43 * x + 0.59) + 0.14), 0.0, 1.0);
}

// Hable filmic curve per channel, white point 1. Softer toe and shoulder than ACES, so sunlit colours keep their hue.
vec3 hableCurve(vec3 x) {
    return (x * (0.88 * x + 0.06) + 0.002) / (x * (0.88 * x + 0.6) + 0.06) - 0.01 / 0.30;
}

vec3 hableFilm(vec3 x) {
    return clamp(hableCurve(max(x, vec3(0.0))) / hableCurve(vec3(1.0)), 0.0, 1.0);
}

// The Hable curve reaches white at 1, so clouds and glints above it burn out. Below the knee this is that curve unchanged; above
// it the light rolls off over several stops, and the brightest colours lose saturation the way film does.
vec3 filmicFilm(vec3 x) {
    const float knee = 0.6;
    const float reach = 1.0 - knee;
    x = max(x, vec3(0.0));
    float peak = max(x.r, max(x.g, x.b));
    x = mix(x, vec3(peak), 0.55 * smoothstep(1.0, 9.0, peak));
    vec3 over = max(x - knee, vec3(0.0)) / reach;
    return hableFilm(min(x, vec3(knee)) + reach * (1.0 - 1.0 / (1.0 + over)));
}

vec3 encodeSrgb(vec3 c) {
    return mix(1.055 * pow(max(c, vec3(0.0031308)), vec3(1.0 / 2.4)) - 0.055, c * 12.92, lessThan(c, vec3(0.0031308)));
}

float pixelHash(vec2 p) {
    vec3 p3 = fract(vec3(p.xyx) * 0.1031);
    p3 += dot(p3, p3.yzx + 33.33);
    return fract((p3.x + p3.y) * p3.z);
}

vec3 decodeSrgb(vec3 c) {
    return mix(pow((max(c, vec3(0.04045)) + 0.055) / 1.055, vec3(2.4)), c / 12.92, lessThan(c, vec3(0.04045)));
}

vec3 applyCas(vec3 cLinear, vec2 viewportUv, vec2 sceneScale, vec2 hdrTexelSize, vec2 stepX, vec2 stepY, float sharpness) {
    vec3 e = toPerceptual(texture(hdrColor, clampSubRect(viewportUv + stepX, sceneScale, hdrTexelSize)).rgb);
    vec3 w = toPerceptual(texture(hdrColor, clampSubRect(viewportUv - stepX, sceneScale, hdrTexelSize)).rgb);
    vec3 n = toPerceptual(texture(hdrColor, clampSubRect(viewportUv + stepY, sceneScale, hdrTexelSize)).rgb);
    vec3 s = toPerceptual(texture(hdrColor, clampSubRect(viewportUv - stepY, sceneScale, hdrTexelSize)).rgb);
    vec3 c = toPerceptual(cLinear);

    vec3 mn = min(c, min(min(e, w), min(n, s)));
    vec3 mx = max(c, max(max(e, w), max(n, s)));
    vec3 span = mx - mn;
    if (max(span.r, max(span.g, span.b)) < 1e-6)
        return cLinear;

    vec3 amp = sqrt(clamp(min(mn, 1.0 - mx) / max(mx, vec3(1e-5)), vec3(0.0), vec3(1.0)));
    float peak = -0.20 * clamp(sharpness, 0.0, 1.0);
    vec3 weight = amp * peak;
    vec3 sharpened = (c + (e + w + n + s) * weight) / max(vec3(1.0) + 4.0 * weight, vec3(1e-4));
    return fromPerceptual(clamp(sharpened, mn, mx));
}

vec3 applyRcas(vec3 c, vec3 e, vec3 w, vec3 n, vec3 s, float sharpness);

// Exact AMD FidelityFX RCAS with FSR_RCAS_DENOISE over the precomputed perceptual EASU output target (5 texel fetches).
vec3 applyRcasPrecomputed(ivec2 px, ivec2 texSize, float sharpness) {
    ivec2 maxPx = max(texSize - 1, ivec2(0));
    vec3 c = texelFetch(hdrColor, clamp(px, ivec2(0), maxPx), 0).rgb;
    vec3 e = texelFetch(hdrColor, clamp(px + ivec2( 1,  0), ivec2(0), maxPx), 0).rgb;
    vec3 w = texelFetch(hdrColor, clamp(px + ivec2(-1,  0), ivec2(0), maxPx), 0).rgb;
    vec3 n = texelFetch(hdrColor, clamp(px + ivec2( 0, -1), ivec2(0), maxPx), 0).rgb;
    vec3 s = texelFetch(hdrColor, clamp(px + ivec2( 0,  1), ivec2(0), maxPx), 0).rgb;

    return applyRcas(c, e, w, n, s, sharpness);
}

vec3 applyRcas(vec3 c, vec3 e, vec3 w, vec3 n, vec3 s, float sharpness) {
    vec3 mn4 = min(min(e, w), min(n, s));
    vec3 mx4 = max(max(e, w), max(n, s));
    vec3 hitMin = min(mn4, c) / max(4.0 * mx4, vec3(1e-5));
    vec3 hitMax = (1.0 - max(mx4, c)) / min(4.0 * mn4 - 4.0, vec3(-1e-5));
    vec3 lobes = max(-hitMin, hitMax);

    float cL = 0.5 * c.b + 0.5 * c.r + c.g;
    float eL = 0.5 * e.b + 0.5 * e.r + e.g;
    float wL = 0.5 * w.b + 0.5 * w.r + w.g;
    float nL = 0.5 * n.b + 0.5 * n.r + n.g;
    float sL = 0.5 * s.b + 0.5 * s.r + s.g;
    float maxL = max(cL, max(max(eL, wL), max(nL, sL)));
    float minL = min(cL, min(min(eL, wL), min(nL, sL)));
    float nz = 0.25 * (eL + wL + nL + sL) - cL;
    nz = clamp(abs(nz) / max(maxL - minL, 1e-5), 0.0, 1.0);
    nz = -0.5 * nz + 1.0;

    float lobe = clamp(max(lobes.r, max(lobes.g, lobes.b)), -0.1875, 0.0) * clamp(sharpness, 0.0, 1.0) * nz;
    return clamp((c + lobe * (e + w + n + s)) / (1.0 + 4.0 * lobe), 0.0, 1.0);
}

vec3 sceneColor(vec2 sceneScale, ivec2 hdrTexSize) {
    vec2 hdrTexelSize = 1.0 / vec2(hdrTexSize);
    ivec2 activeInputSize = max(ivec2(floor(vec2(hdrTexSize) * sceneScale + 0.5)), ivec2(1));
    vec2 activeStep = 1.0 / vec2(activeInputSize);

    int modeFlags = int(pc.gradeHighlight.w + 0.5);
    int upscalerMode = modeFlags & 3;
    bool isUpscaling = (modeFlags & 4) != 0;
    bool easuPrecomputed = (modeFlags & 128) != 0;
    float sharpness = pc.gradeShadow.w;

    if (upscalerMode == 0) {
        vec3 c = texture(hdrColor, clampSubRect(uv, sceneScale, hdrTexelSize)).rgb;
        if (sharpness <= 0.0)
            return c;
        vec3 e = texture(hdrColor, clampSubRect(uv + vec2(activeStep.x, 0.0), sceneScale, hdrTexelSize)).rgb;
        vec3 w = texture(hdrColor, clampSubRect(uv - vec2(activeStep.x, 0.0), sceneScale, hdrTexelSize)).rgb;
        vec3 n = texture(hdrColor, clampSubRect(uv + vec2(0.0, activeStep.y), sceneScale, hdrTexelSize)).rgb;
        vec3 s = texture(hdrColor, clampSubRect(uv - vec2(0.0, activeStep.y), sceneScale, hdrTexelSize)).rgb;
        vec3 sharpened = c + (c - (e + w + n + s) * 0.25) * sharpness;
        vec3 lo = min(c, min(min(e, w), min(n, s)));
        vec3 hi = max(c, max(max(e, w), max(n, s)));
        return clamp(sharpened, lo, hi);
    }

    if (upscalerMode == 1) {
        vec3 c = texture(hdrColor, clampSubRect(uv, sceneScale, hdrTexelSize)).rgb;
        if (sharpness <= 0.0)
            return c;
        vec2 stepX = isUpscaling ? dFdx(uv) : vec2(activeStep.x, 0.0);
        vec2 stepY = isUpscaling ? dFdy(uv) : vec2(0.0, activeStep.y);
        return applyCas(c, uv, sceneScale, hdrTexelSize, stepX, stepY, sharpness);
    }

    if (!isUpscaling) {
        // At native resolution the sharpening restores what the temporal resolve averages away.
        if (sharpness <= 0.0)
            return texture(hdrColor, clampSubRect(uv, sceneScale, hdrTexelSize)).rgb;
        ivec2 maxTexel = activeInputSize - 1;
        ivec2 p = ivec2(uv * vec2(activeInputSize));
        return fromPerceptual(applyRcas(easuFetch(hdrColor, p, maxTexel), easuFetch(hdrColor, p + ivec2(1, 0), maxTexel), easuFetch(hdrColor, p - ivec2(1, 0), maxTexel),
            easuFetch(hdrColor, p + ivec2(0, 1), maxTexel), easuFetch(hdrColor, p - ivec2(0, 1), maxTexel), sharpness));
    }
    if (easuPrecomputed)
        return fromPerceptual(applyRcasPrecomputed(ivec2(gl_FragCoord.xy), hdrTexSize, sharpness));
    return fromPerceptual(fsr1EasuSample(hdrColor, uv, activeInputSize));
}

ivec2 sceneTexel(vec2 sceneScale, ivec2 depthSize) {
    ivec2 maxActiveDepthTexel = clamp(ivec2(floor(vec2(depthSize) * sceneScale + 0.5)) - 1, ivec2(0), depthSize - 1);
    return clamp(ivec2(uv * sceneScale * vec2(depthSize)), ivec2(0), maxActiveDepthTexel);
}

void main() {
    vec2 sceneScale = pc.uvScales.xy;
    vec2 halfScale = pc.uvScales.zw;
    ivec2 hdrTexSize = textureSize(hdrColor, 0);
    ivec2 depthSize = textureSize(sceneDepth, 0);
    vec2 halfTexelSize = 1.0 / vec2(textureSize(ssaoTex, 0));
    vec2 bloomTexelSize = 1.0 / vec2(textureSize(bloomTex, 0));
    vec2 depthTexelSize = 1.0 / vec2(depthSize);

    vec3 hdr = sceneColor(sceneScale, hdrTexSize);
    ivec2 depthCoord = sceneTexel(sceneScale, depthSize);
    float rawDepth = texelFetch(sceneDepth, depthCoord, 0).r;
    if (pc.aoBloom.x > 0.0 || pc.shaftColor.w > 0.0) {
        if (rawDepth < 0.99999) {
            vec2 halfUv = clampSubRect(uv, halfScale, halfTexelSize);
            vec2 occlusion = texture(ssaoTex, halfUv).rg;
            vec3 ssilBounce = texture(ssilTex, halfUv).rgb;
            float y = luma(hdr);
            float aoProtect = 1.0 - smoothstep(0.9, 2.6, y) * 0.5;
            hdr *= mix(1.0, occlusion.r, pc.aoBloom.x * aoProtect);
            float sunlit = smoothstep(0.08, 0.40, y);
            hdr *= mix(1.0, occlusion.g, 0.7 * sunlit * pc.shaftColor.w);
            // Screen-space indirect bounce (SSIL): grounds walls, characters and foliage shadows with real bounced colour.
            if (pc.aoBloom.x > 0.0) {
                vec3 surfaceAlbedoApprox = clamp(hdr / max(y + 0.14, 0.14), vec3(0.22), vec3(1.12));
                float ssilWeight = pc.aoBloom.x * 0.36 * (1.0 - smoothstep(0.55, 2.2, y) * 0.65);
                hdr += ssilBounce * surfaceAlbedoApprox * ssilWeight;
            }
        }
    }
    float backdropBlur = pc.aoBloom.z;
    if (backdropBlur > 0.0) {
        vec3 blurred = texture(bloomTex, clampSubRect(uv, halfScale, bloomTexelSize)).rgb * pc.aoBloom.w;
        hdr = mix(hdr, blurred, backdropBlur);
    } else if (pc.aoBloom.y > 0.0) {
        hdr += texture(bloomTex, clampSubRect(uv, halfScale, bloomTexelSize)).rgb * pc.aoBloom.y;
    }
    if (pc.shafts.z > 0.0) {
        bool skyPixel = rawDepth >= 0.99999;
        vec3 shafts = lightShafts(uv, sceneScale, depthTexelSize);
        hdr += shafts * (skyPixel ? 1.0 : 0.30);
        // Subtle volumetric sun-inscatter aerial depth haze separating mid/far silhouettes from foreground.
        if (!skyPixel && backdropBlur <= 0.0) {
            float depthHaze = smoothstep(0.92, 0.9994, rawDepth);
            float sunProx = pow(clamp(1.0 - length(pc.shafts.xy - uv) * 0.72, 0.0, 1.0), 2.5);
            hdr += pc.shaftColor.rgb * (depthHaze * sunProx * pc.shafts.z * 0.16);
        }
    }
    int postFlags = int(pc.gradeHighlight.w + 0.5);
    bool autoExposureOn = (postFlags & 8) != 0;
    bool lut3DOn = (postFlags & 16) != 0;
    bool filmicOn = (postFlags & 64) != 0;
    // Both curves grade the encoded colour and have no split tone.
    bool hableOn = (postFlags & 32) != 0 || filmicOn;
    float activeExposure = pc.exposureTone.x;
    if (activeExposure > 0.0) {
        if (autoExposureOn)
            activeExposure *= max(autoExposure.exposureData.x, 1e-4);
        hdr *= activeExposure;
        hdr = filmicOn ? filmicFilm(hdr) : hableOn ? hableFilm(hdr) : acesFilm(hdr);
        if (!hableOn && pc.exposureTone.y > 0.5) {
            float y = luma(hdr);
            hdr = mix(vec3(y), hdr, 1.10);
            vec3 shadowTone = vec3(0.96, 0.99, 1.04);
            vec3 highlightTone = vec3(1.03, 1.01, 0.97);
            hdr *= mix(shadowTone, highlightTone, smoothstep(0.12, 0.78, y));
        }
        if (pc.exposureTone.z > 0.0 || pc.exposureTone.w > 0.0) {
            vec2 ndc = uv * 2.0 - 1.0;
            float edge = smoothstep(0.45, 1.35, length(ndc));
            hdr = mix(hdr, vec3(0.42, 0.03, 0.02), edge * pc.exposureTone.w * 0.65);
            hdr *= 1.0 - edge * pc.exposureTone.z * 0.55;
        }
    }
    if (pc.grade.w > 0.5) {
        // The Hable path grades the encoded colour the screen shows; the ACES path keeps grading the linear one.
        vec3 graded = hableOn ? encodeSrgb(clamp(hdr, 0.0, 1.0)) : hdr;
        graded = lut3DOn ? applyColorLut3D(graded) : colorGrade(graded);
        hdr = hableOn ? decodeSrgb(clamp(graded, 0.0, 1.0)) : graded;
    }
    if (backdropBlur > 0.0) {
        float y = luma(hdr);
        hdr = mix(hdr, vec3(y), 0.45 * backdropBlur);
        hdr *= 1.0 - 0.45 * backdropBlur;
    } else if (activeExposure > 0.0) {
        // Triangular PDF noise of one 8-bit sRGB step removes banding uniformly across shadows and highlights without weave patterns.
        float tri = pixelHash(gl_FragCoord.xy) + pixelHash(gl_FragCoord.xy + vec2(113.0, 57.0)) - 1.0;
        hdr = decodeSrgb(clamp(encodeSrgb(clamp(hdr, 0.0, 1.0)) + vec3(tri / 255.0), 0.0, 1.0));
    }
    outColor = vec4(clamp(hdr, 0.0, 1.0), 1.0);
}
