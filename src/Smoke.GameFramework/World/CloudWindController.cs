using Smoke.Extensions;
using Smoke.Graphics.Abstractions;
using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.World;

/// <summary>Speed of each cloud noise octave in metres per second at a wind of length 1.</summary>
public readonly record struct CloudWindSpeeds(float ExtraLarge, float Large, float Medium, float Small)
{
    public static CloudWindSpeeds Default { get; } = new(10f, 12f, 15f, 18f);
}

/// <summary>Accumulates wind displacement in metres modulo the period of each field.</summary>
public sealed class CloudWindController
{
    private VolumetricCloudDrift _offset;

    /// <summary>Converts a horizontal wind into velocities, including convection in the fine detail.</summary>
    public VolumetricCloudDrift Advance(in VolumetricCloudSettings settings, Vector2 wind, in CloudWindSpeeds speeds, float deltaSeconds)
    {
        var direction = new Vector3(wind.X, 0, wind.Y);
        var velocity = new VolumetricCloudDrift(direction * speeds.ExtraLarge, direction * speeds.Large,
            direction * speeds.Medium, direction * speeds.Small + Vector3.UnitY * MathF.Abs(speeds.Small), wind);
        return Advance(in settings, in velocity, deltaSeconds);
    }

    /// <summary>Advects each field independently. XYZ values are metres per second. WindDirection controls shear.</summary>
    public VolumetricCloudDrift Advance(in VolumetricCloudSettings settings, in VolumetricCloudDrift velocity, float deltaSeconds)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaSeconds);
        ArgumentOutOfRangeException.ThrowIfNotFinite(velocity.WindDirection);
        _offset = new(
            Move(_offset.ExtraLarge, velocity.ExtraLarge, settings.ExtraLargeNoiseScale, deltaSeconds),
            Move(_offset.Large, velocity.Large, settings.LargeNoiseScale, deltaSeconds),
            Move(_offset.Medium, velocity.Medium, settings.MediumNoiseScale, deltaSeconds),
            Move(_offset.Small, velocity.Small, settings.SmallNoiseScale, deltaSeconds),
            velocity.WindDirection);
        return _offset;
    }

    private static Vector3 Move(Vector3 origin, Vector3 velocity, float period, float seconds)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(velocity);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(period);
        return new((float)Math.IEEERemainder(origin.X + (double)velocity.X * seconds, period),
            (float)Math.IEEERemainder(origin.Y + (double)velocity.Y * seconds, period),
            (float)Math.IEEERemainder(origin.Z + (double)velocity.Z * seconds, period));
    }
}
