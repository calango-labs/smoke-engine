vec3 perturbNormalFromGradients(vec3 normal, vec4 tangentAttr, vec3 tNormal,
                               vec3 dp1, vec3 dp2, vec2 duv1, vec2 duv2) {
    if (dot(tangentAttr.xyz, tangentAttr.xyz) > 0.25) {
        vec3 t = tangentAttr.xyz - normal * dot(normal, tangentAttr.xyz);
        float tLenSq = dot(t, t);
        if (tLenSq > 1e-8) {
            t *= inversesqrt(tLenSq);
            vec3 b = normalize(cross(normal, t)) * tangentAttr.w;
            return normalize(t * tNormal.x + b * tNormal.y + normal * tNormal.z);
        }
    }
    float det = duv1.x * duv2.y - duv2.x * duv1.y;
    if (abs(det) <= 1e-12)
        return normal;
    float invDet = 1.0 / det;
    vec3 tRaw = (dp1 * duv2.y - dp2 * duv1.y) * invDet;
    vec3 bRaw = -(dp2 * duv1.x - dp1 * duv2.x) * invDet;
    vec3 t = tRaw - normal * dot(normal, tRaw);
    vec3 b = bRaw - normal * dot(normal, bRaw);
    float tLenSq = dot(t, t);
    float bLenSq = dot(b, b);
    if (tLenSq <= 1e-12 || bLenSq <= 1e-12)
        return normal;
    t *= inversesqrt(tLenSq);
    b *= inversesqrt(bLenSq);
    return normalize(t * tNormal.x + b * tNormal.y + normal * tNormal.z);
}

vec3 perturbNormal(vec3 position, vec3 normal, vec2 uv, vec4 tangentAttr, vec3 tNormal) {
    return perturbNormalFromGradients(normal, tangentAttr, tNormal, dFdx(position), dFdy(position), dFdx(uv), dFdy(uv));
}

// Derivative-based screen-space bump mapping (Mikkelsen 2010): perturbs the geometric normal from the base-color
// luminance gradient when no authored normal map is bound.
vec3 applyMicroBump(vec3 position, vec3 normal, vec3 texelRgb, float strength) {
    if (strength <= 1e-4)
        return normal;
    float height = dot(texelRgb, vec3(0.299, 0.587, 0.114));
    vec3 dpdx = dFdx(position);
    vec3 dpdy = dFdy(position);
    float dhdx = dFdx(height);
    float dhdy = dFdy(height);
    vec3 r1 = cross(dpdy, normal);
    vec3 r2 = cross(normal, dpdx);
    float det = dot(dpdx, r1);
    if (abs(det) <= 1e-8)
        return normal;
    vec3 surfGrad = sign(det) * (dhdx * r1 + dhdy * r2);
    return normalize(abs(det) * normal - strength * surfGrad);
}
