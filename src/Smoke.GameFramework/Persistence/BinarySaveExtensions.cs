using System.Numerics;

namespace Smoke.Persistence;

/// <summary>
/// Reusable binary serialization extensions for engine math primitives and bounded collection counts.
/// </summary>
public static class BinarySaveExtensions
{
    public static void WriteVector2(this BinaryWriter writer, Vector2 value)
    {
        writer.Write(value.X);
        writer.Write(value.Y);
    }

    public static Vector2 ReadVector2(this BinaryReader reader) =>
        new(reader.ReadSingle(), reader.ReadSingle());

    public static void WriteVector3(this BinaryWriter writer, Vector3 value)
    {
        writer.Write(value.X);
        writer.Write(value.Y);
        writer.Write(value.Z);
    }

    public static Vector3 ReadVector3(this BinaryReader reader) =>
        new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());

    public static void WriteQuaternion(this BinaryWriter writer, Quaternion value)
    {
        writer.Write(value.X);
        writer.Write(value.Y);
        writer.Write(value.Z);
        writer.Write(value.W);
    }

    public static Quaternion ReadQuaternion(this BinaryReader reader) =>
        new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());

    public static int ReadBoundedCount(this BinaryReader reader, int maxCount, string sectionLabel)
    {
        var count = reader.ReadInt32();
        if (count < 0 || count > maxCount)
            throw new InvalidDataException($"Invalid {sectionLabel} count {count} (expected 0..{maxCount}).");
        return count;
    }
}
