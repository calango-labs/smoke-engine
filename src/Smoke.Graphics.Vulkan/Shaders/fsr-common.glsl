// Shared perceptual-space helpers and 12-tap AMD FidelityFX FSR 1 EASU kernel.
float fsrLuma(vec3 c) {
    return dot(c, vec3(0.2126, 0.7152, 0.0722));
}

vec3 compressHdr(vec3 c) {
    vec3 safe = max(c, vec3(0.0));
    return safe / (1.0 + fsrLuma(safe));
}

vec3 expandHdr(vec3 c) {
    vec3 clamped = clamp(c, vec3(0.0), vec3(0.9999));
    return clamped / max(1.0 - fsrLuma(clamped), 1e-4);
}

// EASU and RCAS operate in a perceptual curve so bright HDR specular texels do not dominate edge weights.
vec3 toPerceptual(vec3 c) {
    return sqrt(compressHdr(c));
}

vec3 fromPerceptual(vec3 c) {
    return expandHdr(c * c);
}

vec3 easuFetch(sampler2D srcTex, ivec2 texel, ivec2 maxTexel) {
    return toPerceptual(texelFetch(srcTex, clamp(texel, ivec2(0), maxTexel), 0).rgb);
}

void easuAccumulateDirection(
    float wQuad,
    vec3 cL, vec3 cC, vec3 cR,
    vec3 cT, vec3 cB,
    inout vec2 dir,
    inout float len)
{
    float lL = fsrLuma(cL);
    float lC = fsrLuma(cC);
    float lR = fsrLuma(cR);
    float lT = fsrLuma(cT);
    float lB = fsrLuma(cB);

    float dirX = lR - lL;
    float lenX = max(abs(lR - lC), abs(lC - lL));
    float normX = clamp(abs(dirX) / max(lenX, 1e-5), 0.0, 1.0);

    float dirY = lB - lT;
    float lenY = max(abs(lB - lC), abs(lC - lT));
    float normY = clamp(abs(dirY) / max(lenY, 1e-5), 0.0, 1.0);

    dir += vec2(dirX, dirY) * wQuad;
    len += (normX * normX + normY * normY) * wQuad;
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

// Evaluates the 12-tap perceptual EASU kernel and returns the upscaled colour in perceptual [0, 1] space.
vec3 fsr1EasuSample(sampler2D srcTex, vec2 viewportUv, ivec2 activeInputSize) {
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
    vec3 b  = easuFetch(srcTex, p + ivec2( 0, -1), maxTexel);
    vec3 c  = easuFetch(srcTex, p + ivec2( 1, -1), maxTexel);
    vec3 e  = easuFetch(srcTex, p + ivec2(-1,  0), maxTexel);
    vec3 f0 = easuFetch(srcTex, p + ivec2( 0,  0), maxTexel);
    vec3 g  = easuFetch(srcTex, p + ivec2( 1,  0), maxTexel);
    vec3 h  = easuFetch(srcTex, p + ivec2( 2,  0), maxTexel);
    vec3 i  = easuFetch(srcTex, p + ivec2(-1,  1), maxTexel);
    vec3 j  = easuFetch(srcTex, p + ivec2( 0,  1), maxTexel);
    vec3 k  = easuFetch(srcTex, p + ivec2( 1,  1), maxTexel);
    vec3 l  = easuFetch(srcTex, p + ivec2( 2,  1), maxTexel);
    vec3 n  = easuFetch(srcTex, p + ivec2( 0,  2), maxTexel);
    vec3 o  = easuFetch(srcTex, p + ivec2( 1,  2), maxTexel);

    vec2 dir = vec2(0.0);
    float len = 0.0;
    easuAccumulateDirection((1.0 - f.x) * (1.0 - f.y), e, f0, g, b, j, dir, len);
    easuAccumulateDirection(f.x * (1.0 - f.y), f0, g, h, c, k, dir, len);
    easuAccumulateDirection((1.0 - f.x) * f.y, i, j, k, f0, n, dir, len);
    easuAccumulateDirection(f.x * f.y, j, k, l, g, o, dir, len);

    float dirLenSq = dot(dir, dir);
    dir = dirLenSq < 1e-6 ? vec2(1.0, 0.0) : dir * inversesqrt(dirLenSq);
    // Squaring keeps the kernel round on noisy texture and stretches it only along clear edges.
    float aniso = clamp(len * 0.5, 0.0, 1.0);
    aniso *= aniso;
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
