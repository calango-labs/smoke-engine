using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.Characters;

/// <summary>Rigid adjustment of an attachment in object space. Translation is in millimetres.</summary>
public readonly record struct AttachmentAdjustment(Vector3 Millimeters, Vector3 Degrees)
{
    public Transform3 Apply(Transform3 anchor)
    {
        var rotation = Quaternion.CreateFromYawPitchRoll(float.DegreesToRadians(Degrees.Y),
            float.DegreesToRadians(Degrees.X), float.DegreesToRadians(Degrees.Z));
        return anchor with
        {
            Position = anchor.Position + Millimeters * 0.001f,
            Orientation = Degrees == Vector3.Zero ? anchor.Orientation : Quaternion.Normalize(rotation * anchor.Orientation)
        };
    }
}
