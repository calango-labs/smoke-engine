// The radial falloff matches RainRegion.Sample in Smoke.
float rainDensity(vec2 position) {
    return 1.0 - smoothstep(0.36, 1.0, dot(position, position));
}

// Integrate the tapered rain across the part of a view ray inside the cell.
// origin and direction are in units of the horizontal radii, and travel is in metres.
float rainOpticalLength(vec2 origin, vec2 direction, float maxTravel) {
    float a = dot(direction, direction);
    if (a < 1e-10)
        return rainDensity(origin) * maxTravel;
    float b = dot(origin, direction);
    float discriminant = b * b - a * (dot(origin, origin) - 1.0);
    if (discriminant <= 0.0)
        return 0.0;

    float root = sqrt(discriminant);
    float entry = clamp((-b - root) / a, 0.0, maxTravel);
    float exitDistance = clamp((-b + root) / a, 0.0, maxTravel);
    float chord = exitDistance - entry;
    if (chord <= 0.0)
        return 0.0;

    vec2 middle = origin + direction * (entry + chord * 0.5);
    vec2 offset = direction * (chord * 0.3872983);
    float density = rainDensity(middle) * (4.0 / 9.0) +
        (rainDensity(middle - offset) + rainDensity(middle + offset)) * (5.0 / 18.0);
    return chord * density;
}
