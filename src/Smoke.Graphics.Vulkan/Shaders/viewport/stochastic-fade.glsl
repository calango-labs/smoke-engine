// Coverage threshold of a fading object at a pixel: a 4x4 ordered pattern that steps through eight levels with the temporal
// anti-aliasing jitter, whose x is a permutation of eighths of a pixel, so the resolve averages the holes into real transparency.
// Without the jitter the pattern stands still. The depth pre-pass and the scene shader must agree on every pixel.
float stochasticFadeThreshold(ivec2 pixel, float jitterX, float width) {
    const float bayer4[16] = float[16](
         0.5 / 16.0,  8.5 / 16.0,  2.5 / 16.0, 10.5 / 16.0,
        12.5 / 16.0,  4.5 / 16.0, 14.5 / 16.0,  6.5 / 16.0,
         3.5 / 16.0, 11.5 / 16.0,  1.5 / 16.0,  9.5 / 16.0,
        15.5 / 16.0,  7.5 / 16.0, 13.5 / 16.0,  5.5 / 16.0
    );
    ivec2 cell = pixel & 3;
    float phase = floor(jitterX * width * 8.0 + 0.5) / 16.0;
    return fract(bayer4[cell.y * 4 + cell.x] + phase);
}
