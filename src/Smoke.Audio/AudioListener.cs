using Smoke.Extensions;
using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.Audio;

/// <summary>Orthonormal world-space listener frame aligned with <see cref="Camera3D"/> conventions.</summary>
public readonly record struct AudioListener(
    Vector3 Position,
    Vector3 Forward,
    Vector3 Up,
    Vector3 Right,
    Vector3 Velocity)
{
    public static AudioListener Default { get; } = Create(Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY);

    public static AudioListener Create(Vector3 position, Vector3 forward, Vector3 up, Vector3 velocity = default)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(position);
        ArgumentOutOfRangeException.ThrowIfNotFinite(forward);
        ArgumentOutOfRangeException.ThrowIfNotFinite(up);
        ArgumentOutOfRangeException.ThrowIfNotFinite(velocity);

        var normalizedForward = forward.LengthSquared() > 1e-12f ? Vector3.Normalize(forward) : -Vector3.UnitZ;
        var referenceUp = up.LengthSquared() > 1e-12f ? Vector3.Normalize(up) : Vector3.UnitY;
        if (MathF.Abs(Vector3.Dot(normalizedForward, referenceUp)) > 0.999f)
            referenceUp = MathF.Abs(normalizedForward.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitZ;

        var right = Vector3.Normalize(Vector3.Cross(normalizedForward, referenceUp));
        var orthoUp = Vector3.Cross(right, normalizedForward);
        return new AudioListener(position, normalizedForward, orthoUp, right, velocity);
    }

    /// <summary>Creates a listener positioned at the camera eye using the camera orientation.</summary>
    public static AudioListener FromCamera(in Camera3D camera, Vector3 velocity = default) =>
        FromCameraOrientation(camera.Eye, in camera, velocity);

    /// <summary>Creates a listener at an explicit world position using the camera's right/up/forward basis.</summary>
    public static AudioListener FromCameraOrientation(Vector3 position, in Camera3D camera, Vector3 velocity = default)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(position);
        ArgumentOutOfRangeException.ThrowIfNotFinite(velocity);

        camera.ComputeBasis(out var right, out var up, out var forward);
        return new AudioListener(position, forward, up, right, velocity);
    }
}
