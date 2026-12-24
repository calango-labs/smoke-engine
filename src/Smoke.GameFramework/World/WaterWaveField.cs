using Smoke.Extensions;
using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.World;

/// <summary>
/// Wind-driven swell above a water level: four travelling sine waves, deterministic in position and time, with an analytic
/// slope. Callers add <see cref="Height"/> to the baked <see cref="WaterDepthGrid.Level"/> so swimming, buoyancy and
/// splashes follow the same surface. Allocation-free and independent of rendering.
/// </summary>
public readonly struct WaterWaveField
{
    private const float Gravity = 9.81f;

    // Wavelength (m), crest height at full strength (m) and heading offset from the wind (radians).
    private static readonly Vector3[] Components =
    [
        new(14f, 0.16f, 0f),
        new(6.3f, 0.07f, 0.31f),
        new(3.1f, 0.028f, -0.47f),
        new(1.7f, 0.011f, 0.7f)
    ];

    private readonly Vector2 _wind;
    private readonly float _strength;

    /// <param name="windDirection">Ground direction the wind blows towards. Any non-zero length.</param>
    /// <param name="strength">0 is a flat surface and 1 is the strongest swell.</param>
    public WaterWaveField(Vector2 windDirection, float strength)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(windDirection);
        ArgumentOutOfRangeException.ThrowIfNotInRange(strength, 0f, 1f);
        _wind = windDirection.LengthSquared() > 1e-8f ? Vector2.Normalize(windDirection) : Vector2.UnitX;
        _strength = strength;
    }

    /// <summary>Horizontal wave vector, angular speed and scaled amplitude for a matching renderer.</summary>
    public Vector4 Harmonic(int index)
    {
        var component = Components[index];
        var (direction, k, omega) = Frequency(component);
        return new(direction * k, omega, component.Y * _strength);
    }

    public bool IsCalm => _strength <= 0f;

    /// <summary>Largest possible offset from the water level, in metres.</summary>
    public float MaximumHeight
    {
        get
        {
            var sum = 0f;
            foreach (var wave in Components)
                sum += wave.Y;
            return sum * _strength;
        }
    }

    /// <summary>Surface offset from the water level at a world position and time.</summary>
    public float Height(float x, float z, float seconds)
    {
        var height = 0f;
        foreach (var wave in Components)
        {
            var (direction, k, omega) = Frequency(wave);
            height += wave.Y * MathF.Sin(k * (direction.X * x + direction.Y * z) - omega * seconds);
        }
        return height * _strength;
    }

    /// <summary>Vertical speed of the surface at a world position and time, in metres per second.</summary>
    public float HeightRate(float x, float z, float seconds)
    {
        var rate = 0f;
        foreach (var wave in Components)
        {
            var (direction, k, omega) = Frequency(wave);
            rate -= wave.Y * omega * MathF.Cos(k * (direction.X * x + direction.Y * z) - omega * seconds);
        }
        return rate * _strength;
    }

    /// <summary>Surface gradient (dh/dx, dh/dz) at a world position and time.</summary>
    public Vector2 Slope(float x, float z, float seconds)
    {
        var slope = Vector2.Zero;
        foreach (var wave in Components)
        {
            var (direction, k, omega) = Frequency(wave);
            slope += direction * (wave.Y * k * MathF.Cos(k * (direction.X * x + direction.Y * z) - omega * seconds));
        }
        return slope * _strength;
    }

    private (Vector2 Direction, float K, float Omega) Frequency(Vector3 wave)
    {
        var (sin, cos) = MathF.SinCos(wave.Z);
        var direction = new Vector2(_wind.X * cos - _wind.Y * sin, _wind.X * sin + _wind.Y * cos);
        var k = MathF.Tau / wave.X;
        return (direction, k, MathF.Sqrt(Gravity * k));
    }
}
