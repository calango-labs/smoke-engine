using System.Numerics;
using System.Runtime.CompilerServices;

namespace Smoke.Extensions;

/// <summary>Finiteness checks shared across math, animation, physics, and graphics contracts.</summary>
public static class NumericsExtensions
{
    extension(Vector2 value)
    {
        public bool IsAllFinite
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => float.IsFinite(value.X) && float.IsFinite(value.Y);
        }
    }

    extension(Vector3 value)
    {
        public bool IsAllFinite
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get =>
                ((BitConverter.SingleToUInt32Bits(value.X) & 0x7F80_0000u) != 0x7F80_0000u) &&
                ((BitConverter.SingleToUInt32Bits(value.Y) & 0x7F80_0000u) != 0x7F80_0000u) &&
                ((BitConverter.SingleToUInt32Bits(value.Z) & 0x7F80_0000u) != 0x7F80_0000u);
        }
    }

    extension(Vector4 value)
    {
        public bool IsAllFinite =>
            float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z) && float.IsFinite(value.W);
    }

    extension(Quaternion value)
    {
        public bool IsAllFinite =>
            float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z) && float.IsFinite(value.W);
    }

    extension(in Matrix4x4 value)
    {
        public bool IsAllFinite =>
            float.IsFinite(value.M11) && float.IsFinite(value.M12) && float.IsFinite(value.M13) && float.IsFinite(value.M14) &&
            float.IsFinite(value.M21) && float.IsFinite(value.M22) && float.IsFinite(value.M23) && float.IsFinite(value.M24) &&
            float.IsFinite(value.M31) && float.IsFinite(value.M32) && float.IsFinite(value.M33) && float.IsFinite(value.M34) &&
            float.IsFinite(value.M41) && float.IsFinite(value.M42) && float.IsFinite(value.M43) && float.IsFinite(value.M44);
    }
}
