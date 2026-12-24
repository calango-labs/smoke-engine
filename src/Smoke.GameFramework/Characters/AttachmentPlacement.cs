using System.Numerics;

namespace Smoke.Characters;

/// <summary>Places an authored attachment frame on a target frame in the caller's coordinate space.</summary>
public static class AttachmentPlacement
{
    public static bool TryAlign(in Matrix4x4 attachment, in Matrix4x4 target, out Matrix4x4 placement)
    {
        if (!Matrix4x4.Invert(attachment, out var inverse))
        {
            placement = default;
            return false;
        }

        placement = inverse * target;
        return true;
    }

    public static (float Axial, float Lateral) MeasureOffset(Vector3 anchor, Vector3 point, Vector3 unitAxis)
    {
        var offset = point - anchor;
        var axial = Vector3.Dot(offset, unitAxis);
        return (axial, (offset - unitAxis * axial).Length());
    }
}
