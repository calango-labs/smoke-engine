namespace Smoke.Platform;

/// <summary>
/// Pointer look for an orbit camera: converts pointer movement into yaw and pitch angles and decides when the pointer
/// should be captured. The tuning (angle per pixel and pitch limits) belongs to the caller.
/// </summary>
/// <param name="RadiansPerPixel">The angle one pixel of pointer movement turns at sensitivity one.</param>
/// <param name="MinPitch">The lowest pitch in radians. It must not exceed <paramref name="MaxPitch"/>.</param>
/// <param name="MaxPitch">The highest pitch in radians.</param>
public readonly record struct OrbitLook(float RadiansPerPixel, float MinPitch, float MaxPitch)
{
    /// <summary>
    /// The pointer is captured only while a person is playing (not in profile or scripted runs), the window has focus,
    /// and no menu page is open, so every menu keeps a visible pointer that can hover and click.
    /// </summary>
    public static bool ShouldCapture(bool mouseLook, bool windowFocused, bool menuOpen) =>
        mouseLook && windowFocused && !menuOpen;

    /// <summary>
    /// Applies a pointer movement in pixels to the orbit angles. Moving right turns the yaw down and moving down lowers the
    /// pitch, which <paramref name="invertY"/> flips. The pitch is clamped to the limits, and a non-finite movement leaves
    /// both angles unchanged.
    /// </summary>
    /// <param name="yaw">The current yaw in radians.</param>
    /// <param name="pitch">The current pitch in radians.</param>
    /// <param name="deltaX">The horizontal pointer movement in pixels.</param>
    /// <param name="deltaY">The vertical pointer movement in pixels, positive downward.</param>
    /// <param name="sensitivity">The player's multiplier on <see cref="RadiansPerPixel"/>.</param>
    /// <param name="invertY">Flips the pitch direction.</param>
    public (float Yaw, float Pitch) Apply(float yaw, float pitch, float deltaX, float deltaY, float sensitivity, bool invertY)
    {
        if (!float.IsFinite(deltaX) || !float.IsFinite(deltaY))
            return (yaw, pitch);
        var invert = invertY ? -1f : 1f;
        return (yaw - deltaX * RadiansPerPixel * sensitivity,
            Math.Clamp(pitch - deltaY * RadiansPerPixel * sensitivity * invert, MinPitch, MaxPitch));
    }
}
