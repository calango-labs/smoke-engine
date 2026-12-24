using Smoke.Physics;
using System.Numerics;

namespace Smoke.Combat;

/// <summary>Checks the reach and physical clearance of a melee contact.</summary>
public static class MeleeContact
{
    public static bool CanHit(in MeleeArcQuery reach, IRaycastSource world, Vector3 attackerFeet,
        Vector3 targetFeet, float contactHeight, float endpointMargin)
    {
        return reach.Contains(targetFeet - attackerFeet) &&
            HasClearance(world, attackerFeet, targetFeet, contactHeight, endpointMargin);
    }

    public static bool HasClearance(IRaycastSource world, Vector3 attackerFeet, Vector3 targetFeet,
        float contactHeight, float endpointMargin)
    {
        var origin = attackerFeet + Vector3.UnitY * contactHeight;
        var delta = targetFeet - attackerFeet;
        var distance = delta.Length();
        return distance <= MathF.Max(0.01f, endpointMargin) ||
            !world.Raycast(origin, delta, MathF.Max(endpointMargin, distance - endpointMargin),
                CollisionLayer.WorldStatic | CollisionLayer.WorldDynamic, out _);
    }
}
