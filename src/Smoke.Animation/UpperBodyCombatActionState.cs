namespace Smoke.Animation;

/// <summary>Highest-priority active upper-body combat action for the current frame.</summary>
public enum UpperBodyCombatActionKind : byte
{
    None = 0,
    Shoot = 1,
    Unjam = 2,
    Reload = 3,
    Melee = 4,
    Throw = 5
}

/// <summary>Zero-allocation per-frame evaluation of upper-body weapon/combat action timers and weights.</summary>
public readonly record struct UpperBodyCombatActionSnapshot(
    float WeaponClock,
    float LayerWeight,
    float AimWeight,
    UpperBodyCombatActionKind ActiveAction,
    float ActionTime,
    float ActionWeight,
    bool ReleasesSupportHand);

/// <summary>
/// Allocation-free state machine for upper-body combat actions (shoot, unjam, reload, melee, throw)
/// and weapon/aim layer weight smoothing.
/// </summary>
public struct UpperBodyCombatActionState
{
    private float _weaponClock;
    private float _layerWeight;
    private float _aimWeight;
    private float _shootActionTime;
    private float _reloadActionTime;
    private float _unjamActionTime;
    private float _meleeActionTime;
    private float _throwActionTime;

    public static UpperBodyCombatActionState Create() => new()
    {
        _shootActionTime = float.PositiveInfinity,
        _reloadActionTime = float.PositiveInfinity,
        _unjamActionTime = float.PositiveInfinity,
        _meleeActionTime = float.PositiveInfinity,
        _throwActionTime = float.PositiveInfinity
    };

    private readonly bool IsReloading(float reloadDuration) =>
        reloadDuration > 1e-4f && _reloadActionTime < reloadDuration;

    private readonly bool IsUnjamming(float unjamDuration) =>
        unjamDuration > 1e-4f && _unjamActionTime < unjamDuration;

    public void TriggerShoot()
    {
        _shootActionTime = 0f;
        _reloadActionTime = float.PositiveInfinity;
        _unjamActionTime = float.PositiveInfinity;
    }

    public void TriggerReload()
    {
        _reloadActionTime = 0f;
        _unjamActionTime = float.PositiveInfinity;
    }

    public void TriggerUnjam()
    {
        _unjamActionTime = 0f;
        _reloadActionTime = float.PositiveInfinity;
    }

    public void TriggerMelee() => _meleeActionTime = 0f;
    public void CancelMelee() => _meleeActionTime = float.PositiveInfinity;

    public void TriggerThrow() => _throwActionTime = 0f;

    public void CancelActions()
    {
        _shootActionTime = float.PositiveInfinity;
        _reloadActionTime = float.PositiveInfinity;
        _unjamActionTime = float.PositiveInfinity;
        _meleeActionTime = float.PositiveInfinity;
        _throwActionTime = float.PositiveInfinity;
    }

    public UpperBodyCombatActionSnapshot Step(
        bool holdingFirearm,
        bool holdingMelee,
        bool canThrow,
        bool isAimHeld,
        bool isSprinting,
        bool hasHoldPose,
        float shootDuration,
        float reloadDuration,
        float unjamDuration,
        float meleeDuration,
        float throwDuration,
        float visualFrameDt,
        float? meleeSimulationSeconds = null)
    {
        var dt = Math.Clamp(visualFrameDt, 0f, 0.1f);
        var instant = visualFrameDt <= 0f;
        _weaponClock += dt;

        if (!holdingFirearm)
        {
            _shootActionTime = float.PositiveInfinity;
            _reloadActionTime = float.PositiveInfinity;
            _unjamActionTime = float.PositiveInfinity;
        }
        if (!holdingMelee)
            _meleeActionTime = float.PositiveInfinity;
        if (!canThrow)
            _throwActionTime = float.PositiveInfinity;

        var shootActive = holdingFirearm && shootDuration > 1e-4f && _shootActionTime < shootDuration;
        var unjamActive = holdingFirearm && !shootActive && unjamDuration > 1e-4f && _unjamActionTime < unjamDuration;
        var reloadActive = holdingFirearm && !shootActive && !unjamActive && reloadDuration > 1e-4f && _reloadActionTime < reloadDuration;
        var meleeActive = holdingMelee && meleeDuration > 1e-4f &&
            (meleeSimulationSeconds ?? _meleeActionTime) < meleeDuration;
        var throwActive = canThrow && throwDuration > 1e-4f && _throwActionTime < throwDuration;

        if (shootActive) _shootActionTime += dt; else _shootActionTime = float.PositiveInfinity;
        if (unjamActive) _unjamActionTime += dt; else _unjamActionTime = float.PositiveInfinity;
        if (reloadActive) _reloadActionTime += dt; else _reloadActionTime = float.PositiveInfinity;
        if (meleeActive) _meleeActionTime += dt * 1.45f; else _meleeActionTime = float.PositiveInfinity;
        if (throwActive) _throwActionTime += dt; else _throwActionTime = float.PositiveInfinity;

        var hasActivePose = throwActive || (holdingFirearm
            ? hasHoldPose
            : holdingMelee
                ? (meleeActive || hasHoldPose)
                : false);

        var targetLayerWeight = (holdingFirearm, holdingMelee, throwActive, hasActivePose) switch
        {
            (_, _, true, _) => 1f,
            (true, _, _, true) => 1f,
            (_, true, _, true) when meleeActive => 1f,
            (_, true, _, true) => isSprinting ? 0.55f : 1f,
            _ => 0f
        };

        var targetAimWeight = !throwActive && holdingFirearm && (isAimHeld || shootActive) ? 1f : 0f;
        if (instant)
        {
            _layerWeight = targetLayerWeight;
            _aimWeight = targetAimWeight;
        }
        else
        {
            _layerWeight += (targetLayerWeight - _layerWeight) * Math.Min(1f, dt * 12f);
            _aimWeight += (targetAimWeight - _aimWeight) * Math.Min(1f, dt * 14f);
        }

        UpperBodyCombatActionKind kind = UpperBodyCombatActionKind.None;
        float actionTime = 0f;
        float actionWeight = 0f;
        if (throwActive)
        {
            kind = UpperBodyCombatActionKind.Throw;
            actionTime = Math.Clamp(_throwActionTime, 0f, throwDuration);
            actionWeight = ActionEnvelope(actionTime, throwDuration, fadeInSeconds: 0.05f, fadeOutSeconds: 0.16f);
        }
        else if (shootActive)
        {
            kind = UpperBodyCombatActionKind.Shoot;
            actionTime = Math.Clamp(_shootActionTime, 0f, shootDuration);
            actionWeight = ActionEnvelope(actionTime, shootDuration, fadeInSeconds: 0.02f, fadeOutSeconds: 0.14f);
        }
        else if (unjamActive)
        {
            kind = UpperBodyCombatActionKind.Unjam;
            actionTime = Math.Clamp(_unjamActionTime, 0f, unjamDuration);
            actionWeight = ActionEnvelope(actionTime, unjamDuration, fadeInSeconds: 0.06f, fadeOutSeconds: 0.14f);
        }
        else if (reloadActive)
        {
            kind = UpperBodyCombatActionKind.Reload;
            actionTime = Math.Clamp(_reloadActionTime, 0f, reloadDuration);
            actionWeight = ActionEnvelope(actionTime, reloadDuration, fadeInSeconds: 0.10f, fadeOutSeconds: 0.16f);
        }
        else if (meleeActive)
        {
            kind = UpperBodyCombatActionKind.Melee;
            actionTime = Math.Clamp(meleeSimulationSeconds ?? _meleeActionTime, 0f, meleeDuration);
            actionWeight = ActionEnvelope(actionTime, meleeDuration, fadeInSeconds: 0.05f,
                fadeOutSeconds: meleeSimulationSeconds.HasValue ? 0.075f : 0.18f);
        }


        return new UpperBodyCombatActionSnapshot(
            _weaponClock,
            _layerWeight,
            _aimWeight,
            kind,
            actionTime,
            actionWeight,
            ReleasesSupportHand: IsUnjamming(unjamDuration) || IsReloading(reloadDuration));
    }

    public static float ActionEnvelope(float time, float duration, float fadeInSeconds, float fadeOutSeconds)
    {
        var inWeight = fadeInSeconds > 1e-4f ? Math.Clamp(time / fadeInSeconds, 0f, 1f) : 1f;
        var outWeight = fadeOutSeconds > 1e-4f ? Math.Clamp((duration - time) / fadeOutSeconds, 0f, 1f) : 1f;
        return MathF.Min(inWeight, outWeight);
    }
}
