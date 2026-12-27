// Aerial perspective shared by everything that ends in the distance: the scene, the grass, custom surfaces and the part of the
// sky below the horizon. They must agree, or a far hill shows an outline against the air it should fade into.

#ifndef SMOKE_ATMOSPHERE_GLSL
#define SMOKE_ATMOSPHERE_GLSL

// Colour of the air along a view ray that leaves the camera. fog.w is the sun glow; the air brightens and takes the colour of
// the sun toward it, in a wide lobe around the horizon and a narrow one near the disc.
vec3 smokeAirColor(vec4 fog, vec3 ray, vec3 toSun, vec3 sunColor) {
    if (fog.w <= 0.0)
        return fog.rgb;
    float cosSun = dot(ray, toSun);
    float forward = max(cosSun, 0.0);
    forward *= forward;
    forward *= forward;
    forward *= forward;
    float wide = cosSun * 0.5 + 0.5;
    wide *= wide * wide;
    return fog.rgb + sunColor * (fog.w * (forward * 0.35 + wide * 0.50));
}

// Fog amount at a distance: the ramp between the start (x) and end (y) of the fog, over a thin haze (w - 1, the renderer's
// AerialHaze) that is there from the first metre and separates near, middle and far ground before the ramp begins.
float smokeFogAmount(vec4 fogDistances, float metres) {
    float ramp = smoothstep(fogDistances.x, fogDistances.y, metres);
    float haze = exp((1.0 - fogDistances.w) * metres / max(fogDistances.y, 1.0));
    return 1.0 - (1.0 - ramp) * haze;
}

// Share of the air in each channel for a scalar fog amount. Air scatters blue first, so hills turn blue before they fade.
vec3 smokeAirShare(float fog) {
    return 1.0 - pow(vec3(clamp(1.0 - fog, 0.0, 1.0)), vec3(0.90, 1.0, 1.12));
}

#endif
