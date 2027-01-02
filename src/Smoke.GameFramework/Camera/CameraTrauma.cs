using Smoke.Extensions;
using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.Camera;

/// <summary>Additive translational and angular shake offset produced by <see cref="CameraTrauma"/>.</summary>
public readonly record struct CameraShakeOffset(
    Vector3 Translation,
    float PitchRadians,
    float YawRadians,
    float RollRadians)
{
    /// <summary>Returns the camera moved along its own right, up and forward axes, and then turned in place: up, left and clockwise for positive angles.</summary>
    public Camera3D Apply(in Camera3D camera)
    {
        if (this == default)
            return camera;
        camera.ComputeBasis(out var right, out var up, out var forward);
        var eye = camera.Eye + right * Translation.X + up * Translation.Y + forward * Translation.Z;
        var turn = Quaternion.CreateFromAxisAngle(forward, RollRadians)
            * Quaternion.CreateFromAxisAngle(up, YawRadians)
            * Quaternion.CreateFromAxisAngle(right, PitchRadians);
        return camera with
        {
            Eye = eye,
            Target = eye + Vector3.Transform(forward, turn) * Vector3.Distance(camera.Eye, camera.Target),
            Up = Vector3.Transform(up, turn)
        };
    }
}

/// <summary>
/// Perlin-noise quadratic camera trauma/shake generator with deterministic decay and zero allocations.
/// </summary>
public struct CameraTrauma
{
    private float _trauma;
    private float _time;

    /// <summary>Creates a camera trauma generator with tuned default amplitudes and decay.</summary>
    public CameraTrauma()
    {
        DecayRate = 1.5f;
        Frequency = 18f;
        MaxTranslation = 0.15f;
        MaxPitchRadians = 0.04f;
        MaxYawRadians = 0.04f;
        MaxRollRadians = 0.06f;
        Seed = 1337;
    }

    public float DecayRate { get; set; }
    public float Frequency { get; set; }
    public float MaxTranslation { get; set; }
    public float MaxPitchRadians { get; set; }
    public float MaxYawRadians { get; set; }
    public float MaxRollRadians { get; set; }
    public int Seed { get; set; }

    /// <summary>Current normalized trauma level in [0, 1].</summary>
    public readonly float Trauma => _trauma;

    /// <summary>Adds non-negative trauma clamped to [0, 1].</summary>
    public void AddTrauma(float amount)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(amount);
        _trauma = Math.Clamp(_trauma + amount, 0f, 1f);
    }

    /// <summary>Resets trauma and accumulated noise time to zero.</summary>
    public void Reset()
    {
        _trauma = 0f;
        _time = 0f;
    }

    /// <summary>Advances the shake clock and decays trauma linearly by <see cref="DecayRate"/>.</summary>
    public void Step(float dt)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(dt);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(DecayRate);

        if (_trauma <= 0f)
        {
            _trauma = 0f;
            return;
        }

        _time += dt;
        _trauma = MathF.Max(0f, _trauma - DecayRate * dt);
    }

    /// <summary>Evaluates the current quadratic (<c>Trauma²</c>) translational and rotational shake offset.</summary>
    public readonly CameraShakeOffset Evaluate()
    {
        if (_trauma <= 0f)
            return default;

        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(Frequency);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(MaxTranslation);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(MaxPitchRadians);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(MaxYawRadians);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(MaxRollRadians);

        var intensity = _trauma * _trauma;
        var sampleX = _time * Frequency;

        var tx = Noise2D.Sample(sampleX, 0.5f, Seed) * MaxTranslation * intensity;
        var ty = Noise2D.Sample(sampleX, 11.5f, Seed) * MaxTranslation * intensity;
        var tz = Noise2D.Sample(sampleX, 23.5f, Seed) * MaxTranslation * intensity;

        var pitch = Noise2D.Sample(sampleX, 37.5f, Seed) * MaxPitchRadians * intensity;
        var yaw = Noise2D.Sample(sampleX, 53.5f, Seed) * MaxYawRadians * intensity;
        var roll = Noise2D.Sample(sampleX, 71.5f, Seed) * MaxRollRadians * intensity;

        return new CameraShakeOffset(new Vector3(tx, ty, tz), pitch, yaw, roll);
    }
}
