using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Characters;

/// <summary>
/// Allocation-free directional dodge controller with invulnerability frames, ease-out burst speed,
/// encumbrance scaling, and recovery cooldown.
/// </summary>
public struct DodgeController
{
    public const float BaseDodgeSpeedMetersPerSecond = 8.4f;

    private float _speed;
    private float _falloffExponent;

    public bool IsActive { get; private set; }
    public readonly bool IsInvulnerable => IsActive && ElapsedSeconds <= InvulnerabilitySeconds;
    public float CooldownRemaining { get; private set; }
    public float ElapsedSeconds { get; private set; }
    public float DurationSeconds { get; private set; }
    public float InvulnerabilitySeconds { get; private set; }
    public readonly float Progress => DurationSeconds > 0f ? Math.Clamp(ElapsedSeconds / DurationSeconds, 0f, 1f) : 0f;
    public Vector2 Direction { get; private set; }

    /// <summary>
    /// Starts a directional dodge if ready and <paramref name="direction"/> is non-zero.
    /// </summary>
    public bool TryBegin(
        Vector2 direction,
        float speedScale = 1f,
        float durationSeconds = 0.36f,
        float invulnerabilitySeconds = 0.24f,
        float cooldownSeconds = 0.45f,
        float baseSpeed = BaseDodgeSpeedMetersPerSecond,
        float falloffExponent = 2f)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(direction);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(speedScale);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(durationSeconds);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(invulnerabilitySeconds);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(cooldownSeconds);

        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(baseSpeed);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(falloffExponent);
        var lenSq = direction.LengthSquared();
        if (IsActive || CooldownRemaining > 0f || lenSq < 1e-6f)
            return false;

        Direction = direction / MathF.Sqrt(lenSq);
        _falloffExponent = falloffExponent;
        _speed = baseSpeed * Math.Clamp(speedScale, 0.45f, 1.35f);
        DurationSeconds = durationSeconds;
        InvulnerabilitySeconds = MathF.Min(invulnerabilitySeconds, durationSeconds);
        ElapsedSeconds = 0f;
        CooldownRemaining = durationSeconds + cooldownSeconds;
        IsActive = true;
        return true;
    }

    /// <summary>Advances the dodge cooldown and active burst velocity.</summary>
    public bool Step(float deltaSeconds, out Vector2 velocity)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaSeconds);

        CooldownRemaining = MathF.Max(0f, CooldownRemaining - deltaSeconds);
        if (!IsActive)
        {
            velocity = Vector2.Zero;
            return false;
        }

        ElapsedSeconds += deltaSeconds;
        if (ElapsedSeconds >= DurationSeconds)
        {
            IsActive = false;
            velocity = Vector2.Zero;
            return false;
        }

        var t = ElapsedSeconds / DurationSeconds;
        var ease = _falloffExponent == 2f ? (1f - t) * (1f - t) : MathF.Pow(1f - t, _falloffExponent);
        velocity = Direction * (_speed * (0.35f + 0.65f * ease));
        return true;
    }

    /// <summary>Cancels an active dodge immediately.</summary>
    public void Cancel()
    {
        IsActive = false;
        ElapsedSeconds = 0f;
        DurationSeconds = 0f;
        InvulnerabilitySeconds = 0f;
        _speed = 0f;
    }
}
