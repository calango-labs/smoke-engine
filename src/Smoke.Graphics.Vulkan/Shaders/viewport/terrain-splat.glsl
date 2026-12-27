// Terrain splat: shared tuning. Layers blend by height inside SPLAT_BAND of the best score, and a second, larger-scale sample
// takes over with distance to hide tiling.
const float SPLAT_BAND = 0.2;
const float SPLAT_DETILE_SCALE = 0.23;

// Array splat with a control map. Each control texel names a base layer, an overlay layer and the overlay
// weight; the four texels around the fragment are blended bilinearly into per-layer weights, so layer indices are never
// filtered and the paint resolution is the texel size instead of the vertex spacing. Layers then blend by height exactly
// like the atlas path. Tiling size is per layer; arrays have no padding or atlas maths, the sampler repeats.
const int SPLAT_ARRAY_LAYERS = 8;

int splatRockLayer() {
    return clamp(int(material.foliagePalette[2].w + 0.5), 0, SPLAT_ARRAY_LAYERS - 1);
}

float splatLayerMeters(int k) {
    return material.splatMeters[k >> 2][k & 3];
}

vec4 splatArrayTile(sampler2DArray tex, int k, vec2 uv, vec2 dx, vec2 dy) {
    float meters = splatLayerMeters(k);
    return textureGrad(tex, vec3(uv / meters, float(k)), dx / meters, dy / meters);
}

vec2 hexHash(vec2 p) {
    vec3 p3 = fract(vec3(p.xyx) * vec3(0.1031, 0.1030, 0.0973));
    p3 += dot(p3, p3.yzx + 33.33);
    return fract((p3.xx + p3.yz) * p3.zy);
}

// Hex tiling (Mikkelsen, "Practical real-time hex-tiling"): computes the three randomized triangle-grid offsets and
// sharpened weights once so albedo, height, normal and roughness share identical anti-tiled coordinates.
void splatHexBasis(vec2 uv, float meters, out vec2 uv1, out vec2 uv2, out vec2 uv3, out vec3 w) {
    vec2 st = uv / meters;
    vec2 grid = st * 2.0;
    vec2 skew = vec2(grid.x, -0.57735027 * grid.x + 1.15470054 * grid.y);
    vec2 baseId = floor(skew);
    vec3 t = vec3(fract(skew), 0.0);
    t.z = 1.0 - t.x - t.y;
    vec2 v1, v2, v3;
    if (t.z > 0.0) {
        w = vec3(t.z, t.y, t.x);
        v1 = baseId;
        v2 = baseId + vec2(0.0, 1.0);
        v3 = baseId + vec2(1.0, 0.0);
    } else {
        w = vec3(-t.z, 1.0 - t.y, 1.0 - t.x);
        v1 = baseId + vec2(1.0, 1.0);
        v2 = baseId + vec2(1.0, 0.0);
        v3 = baseId + vec2(0.0, 1.0);
    }
    w = pow(w, vec3(7.0));
    w /= w.x + w.y + w.z;
    uv1 = st + hexHash(v1);
    uv2 = st + hexHash(v2);
    uv3 = st + hexHash(v3);
}

vec4 splatSampleHex(sampler2DArray tex, int k, vec2 uv1, vec2 uv2, vec2 uv3, vec3 w, vec2 d1, vec2 d2) {
    float layer = float(k);
    return textureGrad(tex, vec3(uv1, layer), d1, d2) * w.x
         + textureGrad(tex, vec3(uv2, layer), d1, d2) * w.y
         + textureGrad(tex, vec3(uv3, layer), d1, d2) * w.z;
}

// Subtle procedural micro-grain normal (zero extra texture fetches) for tactile close-up dirt, gravel and rock.
vec2 proceduralGroundMicroNormal(vec2 worldXZ) {
    const float eps = 0.025;
    vec2 p1 = worldXZ * 6.5;
    vec2 p2 = worldXZ * 18.0 + vec2(11.3, 4.7);
    float c = splatValueNoise(p1) * 0.65 + splatValueNoise(p2) * 0.35;
    float cx = splatValueNoise(p1 + vec2(eps * 6.5, 0.0)) * 0.65 + splatValueNoise(p2 + vec2(eps * 18.0, 0.0)) * 0.35;
    float cy = splatValueNoise(p1 + vec2(0.0, eps * 6.5)) * 0.65 + splatValueNoise(p2 + vec2(0.0, eps * 18.0)) * 0.35;
    return vec2(c - cx, c - cy) * 1.15;
}

// Analytical macro-relief normal (zero texture fetches) so medium/distant hills stay sculpted under low sun.
vec2 proceduralTerrainMacroNormal(vec2 worldXZ) {
    const float eps = 0.35;
    vec2 p1 = worldXZ * 0.055 + vec2(3.7, 9.1);
    vec2 p2 = worldXZ * 0.165 + vec2(19.4, 6.2);
    float c = splatValueNoise(p1) * 0.68 + splatValueNoise(p2) * 0.32;
    float cx = splatValueNoise(p1 + vec2(eps * 0.055, 0.0)) * 0.68 + splatValueNoise(p2 + vec2(eps * 0.165, 0.0)) * 0.32;
    float cz = splatValueNoise(p1 + vec2(0.0, eps * 0.055)) * 0.68 + splatValueNoise(p2 + vec2(0.0, eps * 0.165)) * 0.32;
    return vec2(c - cx, c - cz) * 3.2;
}

// shoreHeight: metres of ground above nearby water, 1 or more away from it (alpha, MeshMaterial.SplatShoreHeightMeters).
void splatControlWeights(vec2 worldXZ, out float w[SPLAT_ARRAY_LAYERS], out float shoreHeight) {
    for (int k = 0; k < SPLAT_ARRAY_LAYERS; k++)
        w[k] = 0.0;
    shoreHeight = 0.0;
    ivec2 size = textureSize(splatControlMap, 0);
    // The map holds one texel every 2 m. Bending the lookup frays the borders between grounds below that size.
    vec2 fray = vec2(splatValueNoise(worldXZ * 0.9 + vec2(3.1, 7.7)), splatValueNoise(worldXZ * 0.9 + vec2(41.3, 19.2))) * 1.5
              + vec2(splatValueNoise(worldXZ * 3.7 + vec2(23.9, 5.4)), splatValueNoise(worldXZ * 3.7 + vec2(8.6, 61.2))) * 0.6 - 1.05;
    vec2 p = (worldXZ + fray - material.splatControl.xy) / material.splatControl.zw * vec2(size) - 0.5;
    vec2 cell = floor(p);
    vec2 f = p - cell;
    ivec2 origin = ivec2(cell);
    for (int j = 0; j < 4; j++) {
        ivec2 o = ivec2(j & 1, j >> 1);
        float cw = (o.x == 1 ? f.x : 1.0 - f.x) * (o.y == 1 ? f.y : 1.0 - f.y);
        vec4 t = texelFetch(splatControlMap, clamp(origin + o, ivec2(0), size - 1), 0);
        int baseLayer = min(int(t.r * 255.0 + 0.5), SPLAT_ARRAY_LAYERS - 1);
        int overLayer = min(int(t.g * 255.0 + 0.5), SPLAT_ARRAY_LAYERS - 1);
        w[baseLayer] += cw * (1.0 - t.b);
        w[overLayer] += cw * t.b;
        shoreHeight += cw * t.a;
    }
}

void splatLayerWeights(vec2 uv, float rockSlope, out float w[SPLAT_ARRAY_LAYERS], out float shoreHeight) {
    splatControlWeights(uv, w, shoreHeight);
    // Thin soil: the grass layer (0) opens onto soil (1) where the grass field stops placing blades.
    float opened = w[0] * groundBareness(uv, material.foliagePalette[3].w);
    w[0] -= opened;
    w[1] += opened;
    // Steep slopes turn to rock whatever the paint says.
    int rockLayer = splatRockLayer();
    float toRock = max(rockSlope - w[rockLayer], 0.0);
    for (int k = 0; k < SPLAT_ARRAY_LAYERS; k++)
        w[k] *= 1.0 - toRock;
    w[rockLayer] += toRock;
}

vec3 sampleDistantSplat(vec2 uv, vec2 dx, vec2 dy, float w[SPLAT_ARRAY_LAYERS]) {
    vec3 albedo = vec3(0.0);
    for (int k = 0; k < SPLAT_ARRAY_LAYERS; k++) {
        if (w[k] > 0.0)
            albedo += splatArrayTile(splatAlbedoArray, k, uv, dx, dy).rgb * w[k];
    }
    return albedo;
}

// Relief: the layer heights carve the ground below the camera, so stones cover what is behind them and shade what is beside them.
// The surface sits at SPLAT_RELIEF_LEVEL of the height range, which leaves feet neither floating nor buried.
const float SPLAT_RELIEF_LEVEL = 0.6;
const float SPLAT_RELIEF_GRAIN = 0.012;
const float SPLAT_BROAD_SCALE = 0.13;

// Up to two layers of up to three hex tiles, all shifted by the same offset. The tiles are only translated, never turned, so a
// ray that keeps the weights of its own pixel stays on the scan it started on.
struct SplatRelief {
    vec3 tile[6]; // uv, layer
    vec2 weight[6]; // weight, 1 / metres
    float lod[6];
    int count;
};

void addSplatRelief(inout SplatRelief relief, int k, vec2 uv, vec2 dx, vec2 dy, float weight) {
    float meters = splatLayerMeters(k);
    vec2 uvs[3];
    vec3 w;
    splatHexBasis(uv, meters, uvs[0], uvs[1], uvs[2], w);
    // Drop the faint tiles, continuously, to spend about one fetch per step.
    w = max(w - 0.12, 0.0);
    w /= w.x + w.y + w.z;
    // Grains under a centimetre are texture, not relief: raised, they turn into needles.
    float grain = max(1.5 * sqrt(length(dx) * length(dy)), SPLAT_RELIEF_GRAIN);
    float lod = log2(max(grain / meters * float(textureSize(splatAlbedoArray, 0).x), 1.0));
    for (int i = 0; i < 3; i++) {
        if (w[i] <= 0.0)
            continue;
        relief.tile[relief.count] = vec3(uvs[i], float(k));
        relief.weight[relief.count] = vec2(w[i] * weight, 1.0 / meters);
        relief.lod[relief.count] = lod;
        relief.count++;
    }
}

float splatReliefHeight(in SplatRelief relief, vec2 offset) {
    float height = 0.0;
    for (int i = 0; i < relief.count; i++)
        height += textureLod(splatAlbedoArray, vec3(relief.tile[i].xy + offset * relief.weight[i].y, relief.tile[i].z), relief.lod[i]).a
                * relief.weight[i].x;
    return height;
}

// Offset in metres (xy) of the ground seen through this pixel, and how much of the sun reaches it past the neighbouring relief (z).
vec3 traceSplatRelief(vec2 uv, vec2 dx, vec2 dy, float w[SPLAT_ARRAY_LAYERS], vec3 geomN, vec3 toEye, vec3 toSun, float depth, float noise) {
    int first = 0;
    int second = 0;
    float firstWeight = -1.0;
    float secondWeight = -1.0;
    for (int k = 0; k < SPLAT_ARRAY_LAYERS; k++) {
        if (w[k] > firstWeight) {
            second = first;
            secondWeight = firstWeight;
            first = k;
            firstWeight = w[k];
        } else if (w[k] > secondWeight) {
            second = k;
            secondWeight = w[k];
        }
    }
    SplatRelief relief;
    relief.count = 0;
    secondWeight = max(secondWeight - 0.15, 0.0);
    addSplatRelief(relief, first, uv, dx, dy, firstWeight / (firstWeight + secondWeight));
    if (secondWeight > 0.0)
        addSplatRelief(relief, second, uv, dx, dy, secondWeight / (firstWeight + secondWeight));

    // Horizontal travel for each metre the ray sinks. Capped, or the last metres before the horizon would smear.
    float eyeCosine = max(dot(toEye, geomN), 0.05);
    vec2 slide = -(toEye - geomN * eyeCosine).xz / max(eyeCosine, 0.18) * depth;
    float steps = mix(14.0, 6.0, eyeCosine);
    float stepSize = 1.0 / steps;
    float level = 1.0;
    float previousLevel = 1.0;
    float previousGap = 1.0 - SPLAT_RELIEF_LEVEL;
    level -= stepSize * noise;
    float height = 1.0;
    for (int i = 0; i < 16; i++) {
        height = splatReliefHeight(relief, slide * (SPLAT_RELIEF_LEVEL - level));
        float gap = level - height;
        if (gap <= 0.0) {
            level = mix(level, previousLevel, -gap / max(previousGap - gap, 1e-4));
            break;
        }
        previousGap = gap;
        previousLevel = level;
        if (level <= 0.0)
            break;
        level = max(level - stepSize, 0.0);
    }
    vec2 offset = slide * (SPLAT_RELIEF_LEVEL - level);

    float sunCosine = dot(toSun, geomN);
    float sunlit = 1.0;
    if (sunCosine > 0.02) {
        vec2 climb = (toSun - geomN * sunCosine).xz / max(sunCosine, 0.2) * depth;
        float blocked = 0.0;
        for (int i = 0; i < 6; i++) {
            float rise = (float(i) + noise + 0.15) / 6.0;
            rise *= rise * (1.0 - level);
            float over = splatReliefHeight(relief, offset + climb * rise) - (level + rise);
            // Farther blockers leave a softer edge.
            blocked = max(blocked, over / (0.05 + 0.35 * rise));
        }
        sunlit = 1.0 - clamp(blocked, 0.0, 1.0);
    }
    return vec3(offset, sunlit);
}

void sampleSplatArrays(vec2 uv, vec2 dx, vec2 dy, vec2 reliefOffset, float broad, vec3 scenePos, vec3 sceneDx, vec3 sceneDy, vec3 geomN,
                       float w[SPLAT_ARRAY_LAYERS], float normalScale, float viewDistance,
                       out vec3 albedo, out float roughness, out vec3 tNormal, out float sideRock, out vec3 sideRockNormal,
                       out float splatHeight) {
    float detile = smoothstep(10.0, 60.0, viewDistance) * 0.72;
    vec2 farUv = uv * SPLAT_DETILE_SCALE + vec2(0.37, 0.61);

    // Side projections for rock on slopes (skip beyond 80 m where distant detail is negligible).
    vec3 blend = pow(abs(geomN), vec3(4.0));
    blend /= max(dot(blend, vec3(1.0)), 1e-4);
    bool triplanar = blend.y < 0.97 && viewDistance < 70.0;
    bool useHexTiling = viewDistance < 42.0;
    bool useHexNormals = viewDistance < 22.0;
    float weightCutoff = mix(0.002, 0.025, smoothstep(30.0, 85.0, viewDistance));
    vec2 uvX = scenePos.zy;
    vec2 uvZ = scenePos.xy;

    // Anti-tiling: albedo and near normals share identical hex offsets (aligned relief + zero tiling).
    vec4 samples[SPLAT_ARRAY_LAYERS];
    vec2 hexUv1[SPLAT_ARRAY_LAYERS];
    vec2 hexUv2[SPLAT_ARRAY_LAYERS];
    vec2 hexUv3[SPLAT_ARRAY_LAYERS];
    vec3 hexW[SPLAT_ARRAY_LAYERS];
    float score[SPLAT_ARRAY_LAYERS];
    float best = -1.0;
    for (int k = 0; k < SPLAT_ARRAY_LAYERS; k++) {
        score[k] = -1.0;
        if (w[k] <= weightCutoff)
            continue;
        float meters = splatLayerMeters(k);
        vec4 s;
        if (useHexTiling) {
            splatHexBasis(uv, meters, hexUv1[k], hexUv2[k], hexUv3[k], hexW[k]);
            vec2 shift = reliefOffset / meters;
            hexUv1[k] += shift;
            hexUv2[k] += shift;
            hexUv3[k] += shift;
            s = splatSampleHex(splatAlbedoArray, k, hexUv1[k], hexUv2[k], hexUv3[k], hexW[k], dx / meters, dy / meters);
        } else {
            s = splatArrayTile(splatAlbedoArray, k, uv, dx, dy);
        }
        // Past the hex tiling this larger copy is all that hides the repeat.
        if (detile > 0.04) {
            vec4 far =splatArrayTile(splatAlbedoArray, k, farUv, dx * SPLAT_DETILE_SCALE, dy * SPLAT_DETILE_SCALE);
            s.rgb = mix(s.rgb, far.rgb, detile);
            s.a = mix(s.a, far.a, detile * 0.5);
        }
        if (k == splatRockLayer() && triplanar) {
            vec4 rockX = splatArrayTile(splatAlbedoArray, k, uvX, sceneDx.zy, sceneDy.zy);
            vec4 rockZ = splatArrayTile(splatAlbedoArray, k, uvZ, sceneDx.xy, sceneDy.xy);
            s = s * blend.y + rockX * blend.x + rockZ * blend.z;
        }
        samples[k] = s;
        score[k] = s.a * 0.72 + w[k];
        best = max(best, score[k]);
    }

    // Crisp height blend (inspired by Terrain3D): layers settle into crevices near the camera and soften gracefully with distance.
    float band = mix(SPLAT_BAND * 0.85, 0.40, smoothstep(18.0, 75.0, viewDistance));
    float total = 0.0;
    for (int k = 0; k < SPLAT_ARRAY_LAYERS; k++) {
        float diff = max(score[k] - (best - band), 0.0);
        score[k] = diff * diff;
        total += score[k];
    }

    albedo = vec3(0.0);
    roughness = 0.0;
    tNormal = vec3(0.0);
    sideRock = 0.0;
    sideRockNormal = geomN;
    splatHeight = 0.0;
    for (int k = 0; k < SPLAT_ARRAY_LAYERS; k++) {
        if (score[k] <= 0.0)
            continue;
        float wk = score[k] / max(total, 1e-4);
        albedo += samples[k].rgb * wk;
        splatHeight += samples[k].a * wk;
        float meters = splatLayerMeters(k);
        if (broad > 0.0) {
            // Trodden ground: the same scan, several times larger, as shallow bumps with dusty tops and darker hollows.
            vec2 broadUv = uv * SPLAT_BROAD_SCALE + vec2(0.71, 0.19);
            vec2 broadDx = dx * SPLAT_BROAD_SCALE * 4.0;
            vec2 broadDy = dy * SPLAT_BROAD_SCALE * 4.0;
            float swell = splatArrayTile(splatAlbedoArray, k, broadUv, broadDx, broadDy).a - 0.5;
            albedo *= 1.0 + clamp(swell * 1.1, -0.30, 0.22) * wk * broad;
            tNormal.xy += (splatArrayTile(splatNormalArray, k, broadUv, broadDx, broadDy).ag * 2.0 - 1.0) * (0.55 * wk * broad);
        }
        vec4 nr = useHexNormals
            ? splatSampleHex(splatNormalArray, k, hexUv1[k], hexUv2[k], hexUv3[k], hexW[k], dx / meters, dy / meters)
            : splatArrayTile(splatNormalArray, k, uv, dx, dy);
        // Dual-scale macro normal detail (Terrain3D style) keeps distant hills and dirt tracks sculpted.
        if (detile > 0.04 && useHexTiling) {
            vec4 farNr = splatArrayTile(splatNormalArray, k, farUv, dx * SPLAT_DETILE_SCALE, dy * SPLAT_DETILE_SCALE);
            nr = mix(nr, farNr, detile * 0.65);
        }
        // The normal array is packed for BC3: roughness in R, normal Y in G, normal X in A.
        vec2 xy = (nr.ag * 2.0 - 1.0) * normalScale;
        tNormal += vec3(xy, sqrt(max(1.0 - dot(xy, xy), 0.0))) * wk;
        roughness += nr.r * wk;
        if (k == splatRockLayer() && triplanar) {
            vec2 xyX = (splatArrayTile(splatNormalArray, k, uvX, sceneDx.zy, sceneDy.zy).ag * 2.0 - 1.0) * normalScale;
            vec2 xyZ = (splatArrayTile(splatNormalArray, k, uvZ, sceneDx.xy, sceneDy.xy).ag * 2.0 - 1.0) * normalScale;
            vec3 nX = vec3(xyX, sqrt(max(1.0 - dot(xyX, xyX), 0.0)));
            vec3 nZ = vec3(xyZ, sqrt(max(1.0 - dot(xyZ, xyZ), 0.0)));
            vec3 worldX = vec3(0.0, nX.y, nX.x) * sign(geomN.x);
            vec3 worldZ = vec3(nZ.x, nZ.y, 0.0) * sign(geomN.z);
            sideRockNormal = normalize(geomN + worldX * blend.x + worldZ * blend.z);
            sideRock = (1.0 - blend.y) * wk;
        }
    }
    tNormal = normalize(tNormal);
}
