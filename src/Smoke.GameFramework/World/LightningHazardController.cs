using Smoke.Extensions;
using System.Numerics;

namespace Smoke.World;

/// <summary>Zero-allocation outcome of evaluating one lightning strike against an antenna.</summary>
public readonly record struct LightningSurgeResult(
    bool StrikeEvaluated,
    bool SurgeAbsorbedByGround,
    bool BurnedOutRadio,
    float DistanceMeters);

/// <summary>
/// Tracks an antenna grounding knife-switch and burnout state against nearby lightning strikes.
/// Grounding protects the radio electronics from surges at the cost of disconnecting reception.
/// </summary>
public struct AntennaGroundingState
{
    public bool IsGrounded { get; private set; }
    public bool IsBurnedOut { get; private set; }
    public float BurnoutSeverity01 { get; private set; }
    public uint LastStrikeSequence { get; private set; }

    public void ToggleGroundSwitch() => IsGrounded = !IsGrounded;

    public void SetGrounded(bool grounded) => IsGrounded = grounded;

    public void Restore(bool isGrounded, bool isBurnedOut)
    {
        IsGrounded = isGrounded;
        IsBurnedOut = isBurnedOut;
        BurnoutSeverity01 = isBurnedOut ? 1f : 0f;
    }

    public bool TryRepairBurnout()
    {
        if (!IsBurnedOut)
            return false;

        IsBurnedOut = false;
        BurnoutSeverity01 = 0f;
        return true;
    }

    public LightningSurgeResult EvaluateStrike(
        in LightningStrike strike,
        Vector3 antennaPosition,
        float dangerRadiusMeters = 160f)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(antennaPosition);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(dangerRadiusMeters);

        if (strike.Sequence == 0 || strike.Sequence == LastStrikeSequence)
            return default;

        LastStrikeSequence = strike.Sequence;
        var dx = strike.Origin.X - antennaPosition.X;
        var dz = strike.Origin.Z - antennaPosition.Z;
        var distance = MathF.Sqrt(dx * dx + dz * dz);
        if (distance > dangerRadiusMeters)
            return new LightningSurgeResult(true, false, false, distance);

        if (IsGrounded)
            return new LightningSurgeResult(true, true, false, distance);

        IsBurnedOut = true;
        BurnoutSeverity01 = 1f;
        return new LightningSurgeResult(true, false, true, distance);
    }
}
