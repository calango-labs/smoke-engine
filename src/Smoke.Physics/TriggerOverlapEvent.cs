namespace Smoke.Physics;

/// <summary>Semantic zone classification for volumetric non-blocking physics triggers.</summary>
public enum TriggerZoneKind : byte
{
    Generic = 0,
    Zone1 = 1,
    Zone2 = 2,
    Zone3 = 3
}

/// <summary>Zero-allocation overlap event emitted during <see cref="PhysicsWorld.Step"/> for volumetric trigger colliders.</summary>
public readonly record struct TriggerOverlapEvent(
    PhysicsStaticId TriggerStaticId,
    TriggerZoneKind ZoneKind,
    uint UserTag,
    PhysicsBodyId? Body,
    CharacterController? Character)
{
    public bool IsCharacter => Character is not null;
    public bool IsDynamicBody => Body.HasValue;
}
