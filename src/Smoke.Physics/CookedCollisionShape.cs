using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Physics;

/// <summary>Primitive or compound collision shape discriminator for <see cref="CookedCollisionShape"/>.</summary>
public enum CookedShapeKind : byte
{
    Box = 1,
    Sphere = 2,
    Capsule = 3,
    Compound = 4
}

/// <summary>A single primitive child inside a cooked <see cref="CookedShapeKind.Compound"/> shape.</summary>
public readonly record struct CookedChildShape(
    CookedShapeKind Kind,
    Vector3 LocalPosition,
    Quaternion LocalOrientation,
    Vector3 Dimensions);

/// <summary>
/// Pre-cooked binary collision shape (<c>SMCS</c> v1) for zero-import-overhead static collider streaming.
/// </summary>
public sealed class CookedCollisionShape
{
    private const uint Magic = 0x53434D53; // "SMCS"
    private const uint FormatVersion = 1;

    private readonly CookedChildShape[] _children;

    private CookedCollisionShape(CookedShapeKind kind, Vector3 dimensions, CookedChildShape[] children)
    {
        Kind = kind;
        Dimensions = dimensions;
        _children = children;
    }

    public CookedShapeKind Kind { get; }
    public Vector3 Dimensions { get; }
    public ReadOnlySpan<CookedChildShape> Children => _children;

    public static CookedCollisionShape CreateBox(Vector3 size)
    {
        ValidatePrimitiveDimensions(CookedShapeKind.Box, size);
        return new CookedCollisionShape(CookedShapeKind.Box, size, []);
    }

    public static CookedCollisionShape CreateSphere(float radius)
    {
        var dims = new Vector3(radius, 0f, 0f);
        ValidatePrimitiveDimensions(CookedShapeKind.Sphere, dims);
        return new CookedCollisionShape(CookedShapeKind.Sphere, dims, []);
    }

    public static CookedCollisionShape CreateCapsule(float radius, float cylinderLength)
    {
        var dims = new Vector3(radius, cylinderLength, 0f);
        ValidatePrimitiveDimensions(CookedShapeKind.Capsule, dims);
        return new CookedCollisionShape(CookedShapeKind.Capsule, dims, []);
    }

    public static CookedCollisionShape CreateCompound(ReadOnlySpan<CookedChildShape> children)
    {
        if (children.IsEmpty)
            throw new ArgumentException("Compound cooked shape requires at least one child.", nameof(children));

        var copy = new CookedChildShape[children.Length];
        for (var i = 0; i < children.Length; i++)
        {
            ref readonly var child = ref children[i];
            if (child.Kind is not (CookedShapeKind.Box or CookedShapeKind.Sphere or CookedShapeKind.Capsule))
                throw new ArgumentException($"Unsupported compound child shape kind {child.Kind}.", nameof(children));

            ArgumentOutOfRangeException.ThrowIfNotFinite(child.LocalPosition);
            ArgumentOutOfRangeException.ThrowIfNotFinite(child.LocalOrientation);
            if (child.LocalOrientation.LengthSquared() <= 1e-6f)
                throw new ArgumentOutOfRangeException(nameof(children), "Child orientation must be non-zero.");

            ValidatePrimitiveDimensions(child.Kind, child.Dimensions);
            copy[i] = child with { LocalOrientation = Quaternion.Normalize(child.LocalOrientation) };
        }

        return new CookedCollisionShape(CookedShapeKind.Compound, Vector3.Zero, copy);
    }

    /// <summary>Serializes this cooked shape in <c>SMCS</c> v1 binary format.</summary>
    public void Write(BinaryWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);

        writer.Write(Magic);
        writer.Write(FormatVersion);
        writer.Write((byte)Kind);
        writer.Write(Dimensions.X);
        writer.Write(Dimensions.Y);
        writer.Write(Dimensions.Z);
        writer.Write(_children.Length);

        for (var i = 0; i < _children.Length; i++)
        {
            ref readonly var child = ref _children[i];
            writer.Write((byte)child.Kind);
            writer.Write(child.LocalPosition.X);
            writer.Write(child.LocalPosition.Y);
            writer.Write(child.LocalPosition.Z);
            writer.Write(child.LocalOrientation.X);
            writer.Write(child.LocalOrientation.Y);
            writer.Write(child.LocalOrientation.Z);
            writer.Write(child.LocalOrientation.W);
            writer.Write(child.Dimensions.X);
            writer.Write(child.Dimensions.Y);
            writer.Write(child.Dimensions.Z);
        }
    }

    /// <summary>Reads and validates a cooked shape from <c>SMCS</c> v1 binary format.</summary>
    public static CookedCollisionShape Read(BinaryReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);

        var magic = reader.ReadUInt32();
        if (magic != Magic)
            throw new InvalidDataException($"Invalid cooked shape magic 0x{magic:X8}.");

        var version = reader.ReadUInt32();
        if (version != FormatVersion)
            throw new InvalidDataException($"Unsupported cooked shape version {version}.");

        var kind = (CookedShapeKind)reader.ReadByte();
        var dimensions = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
        var childCount = reader.ReadInt32();
        if (childCount < 0)
            throw new InvalidDataException("Negative child shape count.");

        if (kind == CookedShapeKind.Compound)
        {
            if (childCount == 0)
                throw new InvalidDataException("Compound cooked shape has zero children.");

            var children = new CookedChildShape[childCount];
            for (var i = 0; i < childCount; i++)
            {
                var childKind = (CookedShapeKind)reader.ReadByte();
                var pos = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                var rot = new Quaternion(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                var dims = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                children[i] = new CookedChildShape(childKind, pos, rot, dims);
            }
            return CreateCompound(children);
        }

        if (childCount != 0)
            throw new InvalidDataException("Primitive cooked shape must not declare child shapes.");

        return kind switch
        {
            CookedShapeKind.Box => CreateBox(dimensions),
            CookedShapeKind.Sphere => CreateSphere(dimensions.X),
            CookedShapeKind.Capsule => CreateCapsule(dimensions.X, dimensions.Y),
            _ => throw new InvalidDataException($"Unknown cooked shape kind {kind}.")
        };
    }

    private static void ValidatePrimitiveDimensions(CookedShapeKind kind, Vector3 dimensions)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(dimensions);
        switch (kind)
        {
            case CookedShapeKind.Box:
                ArgumentOutOfRangeException.ThrowIfNotFinitePositive(dimensions.X);
                ArgumentOutOfRangeException.ThrowIfNotFinitePositive(dimensions.Y);
                ArgumentOutOfRangeException.ThrowIfNotFinitePositive(dimensions.Z);
                break;
            case CookedShapeKind.Sphere:
                ArgumentOutOfRangeException.ThrowIfNotFinitePositive(dimensions.X);
                break;
            case CookedShapeKind.Capsule:
                ArgumentOutOfRangeException.ThrowIfNotFinitePositive(dimensions.X);
                ArgumentOutOfRangeException.ThrowIfNotFinitePositive(dimensions.Y);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }
}
