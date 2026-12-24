using Smoke.Extensions;
using Smoke.Graphics.Abstractions;
using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.World;

/// <summary>Speed of each cloud noise octave in metres per second at a wind of length 1. Defaults are the ones of SunshineClouds2.</summary>
public readonly record struct CloudWindSpeeds(float ExtraLarge, float Large, float Medium, float Small)
{
    public static CloudWindSpeeds Default { get; } = new(140f, 100f, 40f, 12f);
}

/// <summary>
/// Carries the noise octaves of the volumetric clouds with the wind. Each octave moves at its own speed, so the clouds change
/// shape as they travel, and the smallest one also rises. Offsets wrap at the noise period, which keeps their precision.
/// </summary>
public sealed class CloudWindController
{
    private Vector3 _extraLarge, _large, _medium, _small;

    /// <summary>Advances the drift. The length of <paramref name="wind"/> scales both the speed and how far billows lean.</summary>
    public VolumetricCloudDrift Advance(in VolumetricCloudSettings settings, Vector2 wind, in CloudWindSpeeds speeds, float deltaSeconds)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(wind);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaSeconds);
        var step = new Vector3(wind.X, 0f, wind.Y) * deltaSeconds;
        _extraLarge = Wrap(_extraLarge + step * speeds.ExtraLarge, settings.ExtraLargeNoiseScale);
        _large = Wrap(_large + step * speeds.Large, settings.LargeNoiseScale);
        _medium = Wrap(_medium + step * speeds.Medium, settings.MediumNoiseScale);
        _small = Wrap(_small + step * speeds.Small + new Vector3(0f, MathF.Abs(speeds.Small) * deltaSeconds, 0f), settings.SmallNoiseScale);
        return new VolumetricCloudDrift(_extraLarge, _large, _medium, _small, wind);
    }

    private static Vector3 Wrap(Vector3 offset, float period) => new(
        MathF.IEEERemainder(offset.X, period), MathF.IEEERemainder(offset.Y, period), MathF.IEEERemainder(offset.Z, period));
}
