#version 450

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
    // rgb: highlight tint, w: flags (mode | (isUpscaling ? 4 : 0) | (autoExposure ? 8 : 0) | (lut3D ? 16 : 0) | (hable ? 32 : 0) | (filmic ? 64 : 0)).
    vec4 gradeHighlight;
    // xy: scene UV scale (renderExtent / maxRenderExtent), zw: half-res UV scale (activeHalf / maxHalf).
    vec4 uvScales;
} pc;

float luma(vec3 c) {
    return dot(c, vec3(0.2126, 0.7152, 0.0722));
}

vec3 compressHdr(vec3 c) {
    vec3 safe = max(c, vec3(0.0));
    return safe / (1.0 + luma(safe));
}

vec3 expandHdr(vec3 c) {
    vec3 clamped = clamp(c, vec3(0.0), vec3(0.9999));
    return clamped / max(1.0 - luma(clamped), 1e-4);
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

vec3 decodeSrgb(vec3 c) {
    return mix(pow((max(c, vec3(0.04045)) + 0.055) / 1.055, vec3(2.4)), c / 12.92, lessThan(c, vec3(0.04045)));
}

vec3 applyCas(vec3 cLinear, vec2 viewportUv, vec2 sceneScale, vec2 hdrTexelSize, vec2 activeStep, float sharpness) {
    vec3 e = compressHdr(texture(hdrColor, clampSubRect(viewportUv + vec2(activeStep.x, 0.0), sceneScale, hdrTexelSize)).rgb);
    vec3 w = compressHdr(texture(hdrColor, clampSubRect(viewportUv - vec2(activeStep.x, 0.0), sceneScale, hdrTexelSize)).rgb);
    vec3 n = compressHdr(texture(hdrColor, clampSubRect(viewportUv + vec2(0.0, activeStep.y), sceneScale, hdrTexelSize)).rgb);
    vec3 s = compressHdr(texture(hdrColor, clampSubRect(viewportUv - vec2(0.0, activeStep.y), sceneScale, hdrTexelSize)).rgb);
    vec3 c = compressHdr(cLinear);

    vec3 mn = min(c, min(min(e, w), min(n, s)));
    vec3 mx = max(c, max(max(e, w), max(n, s)));
    vec3 span = mx - mn;
    if (max(span.r, max(span.g, span.b)) < 1e-6)
        return cLinear;

    vec3 amp = sqrt(clamp(min(mn, 1.0 - mx) / max(mx, vec3(1e-5)), vec3(0.0), vec3(1.0)));
    float peak = -0.20 * clamp(sharpness, 0.0, 1.0);
    vec3 weight = amp * peak;
    vec3 sharpened = (c + (e + w + n + s) * weight) / max(vec3(1.0) + 4.0 * weight, vec3(1e-4));
    return expandHdr(clamp(sharpened, mn, mx));
}

void easuAccumulateDirection(
    vec2 f,
    float wQuad,
    vec3 cL, vec3 cC, vec3 cR,
    vec3 cT, vec3 cB,
    inout vec2 dir,
    inout float len)
{
    float lL = luma(compressHdr(cL));
    float lC = luma(compressHdr(cC));
    float lR = luma(compressHdr(cR));
    float lT = luma(compressHdr(cT));
    float lB = luma(compressHdr(cB));

    float dirX = lR - lL;
    float lenX = max(abs(lR - lC), abs(lC - lL));
    float normX = clamp(abs(dirX) / max(lenX, 1e-5), 0.0, 1.0);

    float dirY = lB - lT;
    float lenY = max(abs(lB - lC), abs(lC - lT));
    float normY = clamp(abs(dirY) / max(lenY, 1e-5), 0.0, 1.0);

    dir += vec2(dirX, dirY) * wQuad;
    len += (normX * normX + normY * normY) * 0.5 * wQuad;
}

void easuTap(
    inout vec3 accumColor,
    inout float accumWeight,
    vec2 offset,
    vec2 dir,
    vec2 len2,
    float lob,
    float clp,
    vec3 color)
{
    float u = offset.x * dir.x + offset.y * dir.y;
    float v = -offset.x * dir.y + offset.y * dir.x;
    float d2 = min(u * u * len2.x + v * v * len2.y, clp);
    float wB = 0.4 * d2 - 1.0;
    float wA = lob * d2 - 1.0;
    wB = 1.5625 * wB * wB - 0.5625;
    float w = wB * (wA * wA);
    accumColor += color * w;
    accumWeight += w;
}

vec3 fsr1Easu(vec2 viewportUv, ivec2 activeInputSize) {
    ivec2 maxTexel = max(activeInputSize - 1, ivec2(0));
    vec2 pp = viewportUv * vec2(activeInputSize) - 0.5;
    vec2 fp = floor(pp);
    vec2 f = pp - fp;
    ivec2 p = ivec2(fp);

    // 12-tap neighborhood:
    //     b  c
    //  e  f  g  h
    //  i  j  k  l
    //     n  o
    vec3 b = texelFetch(hdrColor, clamp(p + ivec2( 0, -1), ivec2(0), maxTexel), 0).rgb;
    vec3 c = texelFetch(hdrColor, clamp(p + ivec2( 1, -1), ivec2(0), maxTexel), 0).rgb;
    vec3 e = texelFetch(hdrColor, clamp(p + ivec2(-1,  0), ivec2(0), maxTexel), 0).rgb;
    vec3 f0 = texelFetch(hdrColor, clamp(p + ivec2( 0,  0), ivec2(0), maxTexel), 0).rgb;
    vec3 g = texelFetch(hdrColor, clamp(p + ivec2( 1,  0), ivec2(0), maxTexel), 0).rgb;
    vec3 h = texelFetch(hdrColor, clamp(p + ivec2( 2,  0), ivec2(0), maxTexel), 0).rgb;
    vec3 i = texelFetch(hdrColor, clamp(p + ivec2(-1,  1), ivec2(0), maxTexel), 0).rgb;
    vec3 j = texelFetch(hdrColor, clamp(p + ivec2( 0,  1), ivec2(0), maxTexel), 0).rgb;
    vec3 k = texelFetch(hdrColor, clamp(p + ivec2( 1,  1), ivec2(0), maxTexel), 0).rgb;
    vec3 l = texelFetch(hdrColor, clamp(p + ivec2( 2,  1), ivec2(0), maxTexel), 0).rgb;
    vec3 n = texelFetch(hdrColor, clamp(p + ivec2( 0,  2), ivec2(0), maxTexel), 0).rgb;
    vec3 o = texelFetch(hdrColor, clamp(p + ivec2( 1,  2), ivec2(0), maxTexel), 0).rgb;

    vec2 dir = vec2(0.0);
    float len = 0.0;
    easuAccumulateDirection(f, (1.0 - f.x) * (1.0 - f.y), e, f0, g, b, j, dir, len);
    easuAccumulateDirection(f, f.x * (1.0 - f.y), f0, g, h, c, k, dir, len);
    easuAccumulateDirection(f, (1.0 - f.x) * f.y, i, j, k, f0, n, dir, len);
    easuAccumulateDirection(f, f.x * f.y, j, k, l, g, o, dir, len);

    float dirLenSq = dot(dir, dir);
    dir = dirLenSq < 1e-6 ? vec2(1.0, 0.0) : dir * inversesqrt(dirLenSq);
    float aniso = clamp(len, 0.0, 1.0);
    float stretch = 1.0 / max(abs(dir.x), abs(dir.y));
    vec2 len2 = vec2(1.0 + (stretch - 1.0) * aniso, 1.0 - 0.5 * aniso);
    float lob = 0.5 + ((0.25 - 0.04) - 0.5) * aniso;
    float clp = 1.0 / lob;

    vec3 aC = vec3(0.0);
    float aW = 0.0;
    easuTap(aC, aW, vec2( 0.0, -1.0) - f, dir, len2, lob, clp, b);
    easuTap(aC, aW, vec2( 1.0, -1.0) - f, dir, len2, lob, clp, c);
    easuTap(aC, aW, vec2(-1.0,  0.0) - f, dir, len2, lob, clp, e);
    easuTap(aC, aW, vec2( 0.0,  0.0) - f, dir, len2, lob, clp, f0);
    easuTap(aC, aW, vec2( 1.0,  0.0) - f, dir, len2, lob, clp, g);
    easuTap(aC, aW, vec2( 2.0,  0.0) - f, dir, len2, lob, clp, h);
    easuTap(aC, aW, vec2(-1.0,  1.0) - f, dir, len2, lob, clp, i);
    easuTap(aC, aW, vec2( 0.0,  1.0) - f, dir, len2, lob, clp, j);
    easuTap(aC, aW, vec2( 1.0,  1.0) - f, dir, len2, lob, clp, k);
    easuTap(aC, aW, vec2( 2.0,  1.0) - f, dir, len2, lob, clp, l);
    easuTap(aC, aW, vec2( 0.0,  2.0) - f, dir, len2, lob, clp, n);
    easuTap(aC, aW, vec2( 1.0,  2.0) - f, dir, len2, lob, clp, o);

    vec3 min4 = min(min(f0, g), min(j, k));
    vec3 max4 = max(max(f0, g), max(j, k));
    return clamp(aC / max(aW, 1e-5), min4, max4);
}

vec3 applyRcas(vec3 cLinear, vec2 viewportUv, vec2 sceneScale, vec2 hdrTexelSize, vec2 activeStep, float sharpness) {
    vec3 e = compressHdr(texture(hdrColor, clampSubRect(viewportUv + vec2(activeStep.x, 0.0), sceneScale, hdrTexelSize)).rgb);
    vec3 w = compressHdr(texture(hdrColor, clampSubRect(viewportUv - vec2(activeStep.x, 0.0), sceneScale, hdrTexelSize)).rgb);
    vec3 n = compressHdr(texture(hdrColor, clampSubRect(viewportUv + vec2(0.0, activeStep.y), sceneScale, hdrTexelSize)).rgb);
    vec3 s = compressHdr(texture(hdrColor, clampSubRect(viewportUv - vec2(0.0, activeStep.y), sceneScale, hdrTexelSize)).rgb);
    vec3 c = compressHdr(cLinear);

    vec3 mn4 = min(min(e, w), min(n, s));
    vec3 mx4 = max(max(e, w), max(n, s));
    vec3 mn = min(c, mn4);
    vec3 mx = max(c, mx4);
    vec3 span = mx - mn;
    if (max(span.r, max(span.g, span.b)) < 1e-6)
        return cLinear;

    vec3 hitMin = -mn / max(4.0 * mx4, vec3(1e-5));
    vec3 hitMax = (mx - 1.0) / max(4.0 * (1.0 - mn4), vec3(1e-5));
    vec3 lobeVec = max(hitMin, hitMax);
    float lobe = max(-0.20 * clamp(sharpness, 0.0, 1.0), max(max(lobeVec.r, lobeVec.g), lobeVec.b));
    lobe = clamp(lobe, -0.20 * clamp(sharpness, 0.0, 1.0), 0.0);

    vec3 sharpened = (c + lobe * (e + w + n + s)) / max(1.0 + 4.0 * lobe, 1e-4);
    return expandHdr(clamp(sharpened, mn, mx));
}

vec3 sceneColor(vec2 sceneScale, ivec2 hdrTexSize) {
    vec2 hdrTexelSize = 1.0 / vec2(hdrTexSize);
    ivec2 activeInputSize = max(ivec2(floor(vec2(hdrTexSize) * sceneScale + 0.5)), ivec2(1));
    vec2 activeStep = 1.0 / vec2(activeInputSize);

    int modeFlags = int(pc.gradeHighlight.w + 0.5);
    int upscalerMode = modeFlags & 3;
    bool isUpscaling = (modeFlags & 4) != 0;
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
        return applyCas(c, uv, sceneScale, hdrTexelSize, activeStep, sharpness);
    }

    vec3 baseColor = isUpscaling
        ? fsr1Easu(uv, activeInputSize)
        : texture(hdrColor, clampSubRect(uv, sceneScale, hdrTexelSize)).rgb;
    if (sharpness <= 0.0)
        return baseColor;
    return applyRcas(baseColor, uv, sceneScale, hdrTexelSize, activeStep, sharpness);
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
        // Perceptual sRGB-scaled 8-bit debanding + subtle midtone film grain so dark shadows stay clean with no stippling.
        float g1 = fract(52.9829189 * fract(dot(gl_FragCoord.xy, vec2(0.06711056, 0.00583715))));
        float g2 = fract(52.9829189 * fract(dot(gl_FragCoord.xy + vec2(17.0, 31.0), vec2(0.06711056, 0.00583715))));
        float tri = g1 + g2 - 1.0;
        vec3 baseLinear = max(hdr, vec3(0.0));
        vec3 srgbStep = pow(baseLinear, vec3(1.0 / 2.2)) + vec3(1.0 / 255.0);
        vec3 linearLsb = pow(srgbStep, vec3(2.2)) - baseLinear;
        float y = luma(baseLinear);
        float midMask = (1.0 - smoothstep(0.55, 0.98, y)) * smoothstep(0.015, 0.12, y);
        hdr += linearLsb * (tri * (0.75 + 1.25 * midMask));
    }
    outColor = vec4(clamp(hdr, 0.0, 1.0), 1.0);
}
