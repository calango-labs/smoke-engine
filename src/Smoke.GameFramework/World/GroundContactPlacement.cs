using System.Numerics;

namespace Smoke.World;

/// <summary>Seats an authored prop on one contact or a plane through three terrain contacts.</summary>
public static class GroundContactPlacement
{
    public static bool TryFit(ReadOnlySpan<Vector3> offsets, ReadOnlySpan<Vector3> terrainContacts,
        out Quaternion tilt, out Vector3 origin)
    {
        tilt = Quaternion.Identity;
        origin = default;
        if (offsets.Length != terrainContacts.Length || offsets.Length is not (1 or 3))
            return false;
        if (offsets.Length == 3)
        {
            var sourceNormal = Vector3.Cross(offsets[1] - offsets[0], offsets[2] - offsets[0]);
            var terrainNormal = Vector3.Cross(terrainContacts[1] - terrainContacts[0], terrainContacts[2] - terrainContacts[0]);
            if (sourceNormal.LengthSquared() < 1e-8f || terrainNormal.LengthSquared() < 1e-8f)
                return false;
            sourceNormal = Vector3.Normalize(sourceNormal);
            terrainNormal = Vector3.Normalize(terrainNormal);
            var direction = Vector3.Cross(sourceNormal, terrainNormal);
            var agreement = Vector3.Dot(sourceNormal, terrainNormal);
            if (agreement <= 0f)
                return false;
            var angle = MathF.Atan2(direction.Length(), agreement);
            if (angle > 1e-5f)
                tilt = Quaternion.CreateFromAxisAngle(Vector3.Normalize(direction), Math.Min(angle, MathF.PI / 12f));
        }

        for (var i = 0; i < offsets.Length; i++)
            origin += terrainContacts[i] - Vector3.Transform(offsets[i], tilt);
        origin /= offsets.Length;
        return true;
    }
}
