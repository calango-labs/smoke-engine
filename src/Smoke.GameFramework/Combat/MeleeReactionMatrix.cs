using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Combat;

/// <summary>Tactical posture entered by a melee-capable combatant after receiving a close-quarters blow.</summary>
public enum MeleeReactionPosture : byte
{
    Neutral = 0,
    DirectionalBlock = 1,
    TacticalRetreat = 2,
    LightStagger = 3,
    HeavyStagger = 4,
    Knockdown = 5
}

/// <summary>Physical balance, mass, and directional block capability of a melee combatant.</summary>
public readonly record struct MeleeCombatantProfile
{
    public MeleeCombatantProfile(
        float massKg,
        float balanceThreshold,
        bool hasMeleeWeapon,
        float blockArcCosine = 0.45f)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(massKg);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(balanceThreshold);
        ArgumentOutOfRangeException.ThrowIfNotInRange(blockArcCosine, -1f, 1f);

        MassKg = massKg;
        BalanceThreshold = balanceThreshold;
        HasMeleeWeapon = hasMeleeWeapon;
        BlockArcCosine = blockArcCosine;
    }

    public float MassKg { get; }
    public float BalanceThreshold { get; }
    public bool HasMeleeWeapon { get; }
    public float BlockArcCosine { get; }
}

/// <summary>Incoming close-quarters blow parameters evaluated against <see cref="MeleeReactionState"/>.</summary>
public readonly record struct MeleeIncomingStrike
{
    public MeleeIncomingStrike(
        Vector3 attackDirection,
        float impactForce,
        float damage,
        float staggerSeconds,
        bool isHeavyOrBlunt)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(attackDirection);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(impactForce);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(damage);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(staggerSeconds);

        AttackDirection = attackDirection;
        ImpactForce = impactForce;
        Damage = damage;
        StaggerSeconds = staggerSeconds;
        IsHeavyOrBlunt = isHeavyOrBlunt;
    }

    public Vector3 AttackDirection { get; }
    public float ImpactForce { get; }
    public float Damage { get; }
    public float StaggerSeconds { get; }
    public bool IsHeavyOrBlunt { get; }
}

/// <summary>Resulting posture, damage/knockback scaling, stagger duration, and attack interruption outcome.</summary>
public readonly record struct MeleeReactionOutcome(
    MeleeReactionPosture Posture,
    float DamageMultiplier,
    float KnockbackMultiplier,
    float StaggerSeconds,
    Vector2 RetreatDirection,
    bool InterruptedAttack,
    bool TriggeredBlock);

/// <summary>
/// Allocation-free reactive melee posture and balance tracker for hostile AI.
/// Evaluates directional weapon blocks, tactical repositioning retreats, differentiated staggers, and knockdowns.
/// </summary>
public struct MeleeReactionState
{
    public float BalanceAccumulation { get; private set; }
    public MeleeReactionPosture ActivePosture { get; private set; }
    public float PostureRemainingSeconds { get; private set; }
    public Vector2 RetreatDirection { get; private set; }

    public readonly bool IsIncapacitated => ActivePosture == MeleeReactionPosture.Knockdown && PostureRemainingSeconds > 0f;

    public void Step(float deltaSeconds)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaSeconds);
        if (deltaSeconds <= 0f)
            return;

        BalanceAccumulation = MathF.Max(0f, BalanceAccumulation - 0.45f * deltaSeconds);
        if (PostureRemainingSeconds > 0f)
        {
            PostureRemainingSeconds = MathF.Max(0f, PostureRemainingSeconds - deltaSeconds);
            if (PostureRemainingSeconds <= 0f)
            {
                ActivePosture = MeleeReactionPosture.Neutral;
                RetreatDirection = Vector2.Zero;
            }
        }
    }

    public void Reset() => this = default;

    public MeleeReactionOutcome EvaluateIncomingHit(
        in MeleeCombatantProfile defender,
        Vector2 defenderFacing,
        in MeleeIncomingStrike strike,
        bool defenderWasPreparingAttack)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(defenderFacing);

        var attackXZ = new Vector2(strike.AttackDirection.X, strike.AttackDirection.Z);
        var attackDirXZ = attackXZ.LengthSquared() > 1e-8f ? Vector2.Normalize(attackXZ) : -Vector2.UnitY;
        var facing = defenderFacing.LengthSquared() > 1e-8f ? Vector2.Normalize(defenderFacing) : -attackDirXZ;

        if (defender.HasMeleeWeapon &&
            !IsIncapacitated &&
            ActivePosture is MeleeReactionPosture.Neutral or MeleeReactionPosture.DirectionalBlock &&
            !strike.IsHeavyOrBlunt &&
            Vector2.Dot(facing, -attackDirXZ) >= defender.BlockArcCosine)
        {
            BalanceAccumulation += (strike.ImpactForce / MathF.Max(35f, defender.MassKg)) * 0.35f;
            ActivePosture = MeleeReactionPosture.DirectionalBlock;
            PostureRemainingSeconds = 0.35f;
            RetreatDirection = Vector2.Zero;
            return new MeleeReactionOutcome(
                MeleeReactionPosture.DirectionalBlock,
                DamageMultiplier: 0.25f,
                KnockbackMultiplier: 0.40f,
                StaggerSeconds: 0.15f,
                RetreatDirection: Vector2.Zero,
                InterruptedAttack: false,
                TriggeredBlock: true);
        }

        var impulse = (strike.ImpactForce / MathF.Max(35f, defender.MassKg)) * (strike.IsHeavyOrBlunt ? 1.35f : 1.0f);
        BalanceAccumulation += impulse;

        if (BalanceAccumulation >= defender.BalanceThreshold * 1.45f)
        {
            var dur = MathF.Max(2.2f, strike.StaggerSeconds * 1.6f);
            BalanceAccumulation = 0f;
            ActivePosture = MeleeReactionPosture.Knockdown;
            PostureRemainingSeconds = dur;
            RetreatDirection = Vector2.Zero;
            return new MeleeReactionOutcome(
                MeleeReactionPosture.Knockdown,
                DamageMultiplier: 1.0f,
                KnockbackMultiplier: 1.25f,
                StaggerSeconds: dur,
                RetreatDirection: Vector2.Zero,
                InterruptedAttack: true,
                TriggeredBlock: false);
        }

        if (BalanceAccumulation >= defender.BalanceThreshold || strike.IsHeavyOrBlunt)
        {
            var dur = MathF.Max(0.75f, strike.StaggerSeconds * 1.2f);
            ActivePosture = MeleeReactionPosture.HeavyStagger;
            PostureRemainingSeconds = dur;
            RetreatDirection = Vector2.Zero;
            return new MeleeReactionOutcome(
                MeleeReactionPosture.HeavyStagger,
                DamageMultiplier: 1.0f,
                KnockbackMultiplier: 1.05f,
                StaggerSeconds: dur,
                RetreatDirection: Vector2.Zero,
                InterruptedAttack: true,
                TriggeredBlock: false);
        }

        if (defender.HasMeleeWeapon && BalanceAccumulation >= defender.BalanceThreshold * 0.55f)
        {
            ActivePosture = MeleeReactionPosture.TacticalRetreat;
            PostureRemainingSeconds = 0.70f;
            RetreatDirection = attackDirXZ;
            return new MeleeReactionOutcome(
                MeleeReactionPosture.TacticalRetreat,
                DamageMultiplier: 0.85f,
                KnockbackMultiplier: 0.85f,
                StaggerSeconds: 0.25f,
                RetreatDirection: attackDirXZ,
                InterruptedAttack: defenderWasPreparingAttack,
                TriggeredBlock: false);
        }

        var lightDur = MathF.Max(0.25f, strike.StaggerSeconds);
        ActivePosture = MeleeReactionPosture.LightStagger;
        PostureRemainingSeconds = lightDur;
        RetreatDirection = Vector2.Zero;
        return new MeleeReactionOutcome(
            MeleeReactionPosture.LightStagger,
            DamageMultiplier: 1.0f,
            KnockbackMultiplier: 1.0f,
            StaggerSeconds: lightDur,
            RetreatDirection: Vector2.Zero,
            InterruptedAttack: defenderWasPreparingAttack,
            TriggeredBlock: false);
    }
}
