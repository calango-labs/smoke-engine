using Smoke.Animation;
using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.Assets;

/// <summary>Transfers a mesh in humanoid bind space to a compatible skeleton before rendering.</summary>
/// <remarks>Both rigs use the same up and forward conventions. The caller still supplies body coverage for the fitted mesh.</remarks>
public sealed class SkinnedMeshFitter
{
    private readonly record struct JointFit(ushort Target, Matrix4x4 Transform, Matrix4x4 NormalTransform);
    private readonly JointFit[] _fits;
    private readonly int _targetCount;

    public SkinnedMeshFitter(Skeleton source, Skeleton target,
        ReadOnlySpan<SkinnedMeshData> sourceBody = default, ReadOnlySpan<SkinnedMeshData> targetBody = default)
    {
        _targetCount = target.JointCount;
        _fits = new JointFit[source.JointCount];
        var sourceBind = new Matrix4x4[source.JointCount];
        var targetBind = new Matrix4x4[target.JointCount];
        SkeletonPose.ComputeModelTransforms(source, source.RestPose, sourceBind);
        SkeletonPose.ComputeModelTransforms(target, target.RestPose, targetBind);

        var map = new int[source.JointCount];
        Array.Fill(map, -1);
        foreach (var (targetJoint, sourceJoint) in HumanoidRetargeter.CreateBindJointMap(source, target))
            map[sourceJoint] = targetJoint;
        for (var joint = 0; joint < map.Length; joint++)
        {
            var exact = target.IndexOf(source.Names[joint]);
            if (exact >= 0)
                map[joint] = exact;
        }

        var primaryChild = new int[map.Length];
        Array.Fill(primaryChild, -1);
        foreach (var joint in source.EvaluationOrder)
        {
            var parent = source.Parents[joint];
            if (parent >= 0 && map[parent] >= 0 && map[joint] >= 0 &&
                target.Parents[map[joint]] == map[parent] &&
                (primaryChild[parent] < 0 || IsTrunkContinuation(source.Names[joint])))
                primaryChild[parent] = joint;
        }

        var sourceRadii = ReadRadii(sourceBody, sourceBind, primaryChild);
        var targetChildren = new int[target.JointCount];
        Array.Fill(targetChildren, -1);
        for (var joint = 0; joint < map.Length; joint++)
        {
            if (map[joint] >= 0 && primaryChild[joint] is var child && child >= 0)
                targetChildren[map[joint]] = map[child];
        }
        var targetRadii = ReadRadii(targetBody, targetBind, targetChildren);

        foreach (var joint in source.EvaluationOrder)
        {
            if (map[joint] < 0)
            {
                var parent = source.Parents[joint];
                _fits[joint] = parent >= 0 ? _fits[parent] : new(0, Matrix4x4.Identity, Matrix4x4.Identity);
                continue;
            }

            var from = sourceBind[joint].Translation;
            var to = targetBind[map[joint]].Translation;
            var transform = Matrix4x4.Identity;
            var srcR = sourceRadii[joint];
            var dstR = targetRadii[map[joint]];
            if (primaryChild[joint] is var child && child >= 0)
            {
                var sourceSegment = sourceBind[child].Translation - from;
                var targetSegment = targetBind[map[child]].Translation - to;
                var widthX = srcR.X > 1e-4f && dstR.X > 1e-4f
                    ? Math.Clamp(dstR.X / srcR.X, 0.7f, 1.4f)
                    : 1f;
                var widthZ = srcR.Z > 1e-4f && dstR.Z > 1e-4f
                    ? Math.Clamp(dstR.Z / srcR.Z, 0.7f, 1.4f)
                    : widthX;
                transform = IsAnisotropicTrunkJoint(source.Names[joint])
                    ? SegmentTransformAnisotropic(sourceSegment, targetSegment, widthX, widthZ)
                    : SegmentTransform(sourceSegment, targetSegment, widthX);
            }
            else if (srcR.Uniform > 1e-4f && dstR.Uniform > 1e-4f)
            {
                // Leaf joints (Head, Hands, Feet) scale uniformly to match the target body extremity size.
                var leafScale = Math.Clamp(dstR.Uniform / srcR.Uniform, 0.75f, 1.35f);
                transform = Matrix4x4.CreateScale(leafScale);
            }
            transform.Translation = to - Vector3.TransformNormal(from, transform);
            if (!Matrix4x4.Invert(transform, out var inverse))
                throw new ArgumentException($"Joint '{source.Names[joint]}' has a noninvertible fit transform.");
            _fits[joint] = new((ushort)map[joint], transform, Matrix4x4.Transpose(inverse));
        }
    }

    public SkinnedMeshData Fit(SkinnedMeshData source, MeshMaterial[]? materials = null)
    {
        if (source.JointCount != _fits.Length)
            throw new ArgumentException("The mesh must use the source skeleton's palette.", nameof(source));

        var data = source.Mesh;
        var vertices = data.Vertices.ToArray();
        var weights = source.Weights.ToArray();
        for (var i = 0; i < vertices.Length; i++)
        {
            var v = vertices[i];
            var w = weights[i];
            var p = new Vector3(v.X, v.Y, v.Z);
            var n = new Vector3(v.NX, v.NY, v.NZ);
            var t = new Vector3(v.TX, v.TY, v.TZ);
            var position = Vector3.Zero;
            var normal = Vector3.Zero;
            var tangent = Vector3.Zero;
            var j0 = Apply(w.Joint0, w.Weight0);
            var j1 = Apply(w.Joint1, w.Weight1);
            var j2 = Apply(w.Joint2, w.Weight2);
            var j3 = Apply(w.Joint3, w.Weight3);
            var w0 = w.Weight0;
            var w1 = w.Weight1;
            var w2 = w.Weight2;
            var w3 = w.Weight3;

            // Collapse duplicate target joints so unmapped source bones inheriting the same parent sum cleanly.
            if (w1 > 0f && j1 == j0) { w0 += w1; w1 = 0f; j1 = 0; }
            if (w2 > 0f)
            {
                if (j2 == j0) { w0 += w2; w2 = 0f; j2 = 0; }
                else if (w1 > 0f && j2 == j1) { w1 += w2; w2 = 0f; j2 = 0; }
            }
            if (w3 > 0f)
            {
                if (j3 == j0) { w0 += w3; w3 = 0f; j3 = 0; }
                else if (w1 > 0f && j3 == j1) { w1 += w3; w3 = 0f; j3 = 0; }
                else if (w2 > 0f && j3 == j2) { w2 += w3; w3 = 0f; j3 = 0; }
            }

            normal = normal.LengthSquared() > 1e-10f ? Vector3.Normalize(normal) : n;
            tangent -= normal * Vector3.Dot(tangent, normal);
            tangent = tangent.LengthSquared() > 1e-10f ? Vector3.Normalize(tangent) : Vector3.Zero;
            vertices[i] = new(position.X, position.Y, position.Z, v.R, v.G, v.B, normal.X, normal.Y, normal.Z,
                v.U, v.V, tangent.X, tangent.Y, tangent.Z, v.TW);
            weights[i] = new(j0, j1, j2, j3, w0, w1, w2, w3);

            ushort Apply(ushort index, float weight)
            {
                if (weight <= 0f)
                    return 0;

                ref readonly var fit = ref _fits[index];
                if (fit.Transform == default)
                    throw new ArgumentException($"No compatible target joint for source joint {index}.", nameof(source));

                position += Vector3.Transform(p, fit.Transform) * weight;
                normal += Vector3.TransformNormal(n, fit.NormalTransform) * weight;
                tangent += Vector3.TransformNormal(t, fit.Transform) * weight;
                return fit.Target;
            }
        }

        var mesh = MeshData.CreateFromOwnedArrays(data.Name, vertices, data.Indices.ToArray(), data.Primitives.ToArray(),
            materials ?? data.Materials.ToArray());
        return SkinnedMeshData.CreateFromOwnedArrays(mesh, weights, _targetCount);
    }

    private static bool IsTrunkContinuation(string name)
    {
        var canonical = name.AsSpan();
        if (canonical.StartsWith("mixamorig:", StringComparison.Ordinal))
            canonical = canonical["mixamorig:".Length..];
        return canonical is "Spine" or "Spine1" or "Spine2" or "Chest" or "Neck" or "Head";
    }

    private static bool IsAnisotropicTrunkJoint(string name)
    {
        var canonical = name.AsSpan();
        if (canonical.StartsWith("mixamorig:", StringComparison.Ordinal))
            canonical = canonical["mixamorig:".Length..];
        return canonical is "Hips" or "pelvis" or "Spine" or "Spine1" or "Spine2" or "Chest";
    }

    private readonly record struct JointRadii(float Uniform, float X, float Z);

    private static JointRadii[] ReadRadii(ReadOnlySpan<SkinnedMeshData> bodies, Matrix4x4[] bind, int[] children)
    {
        var radii = new JointRadii[bind.Length];
        if (bodies.IsEmpty)
            return radii;

        var axes = new Vector3[bind.Length];
        var samples = new List<float>?[bind.Length];
        var samplesX = new List<float>?[bind.Length];
        var samplesZ = new List<float>?[bind.Length];
        for (var i = 0; i < axes.Length; i++)
        {
            if (children[i] < 0)
                continue;
            var segment = bind[children[i]].Translation - bind[i].Translation;
            if (segment.LengthSquared() > 1e-10f)
                axes[i] = Vector3.Normalize(segment);
        }

        foreach (var body in bodies)
        {
            if (body.JointCount != bind.Length)
                throw new ArgumentException("The body must use the corresponding fit skeleton.", nameof(bodies));
            var vertices = body.Mesh.Vertices.Span;
            var weights = body.Weights.Span;
            for (var i = 0; i < vertices.Length; i++)
            {
                var w = weights[i];
                var joint = w.Weight0 >= MathF.Max(w.Weight1, MathF.Max(w.Weight2, w.Weight3)) ? w.Joint0 :
                    w.Weight1 >= MathF.Max(w.Weight2, w.Weight3) ? w.Joint1 :
                    w.Weight2 >= w.Weight3 ? w.Joint2 : w.Joint3;
                var v = vertices[i];
                var offset = new Vector3(v.X, v.Y, v.Z) - bind[joint].Translation;
                if (axes[joint] == Vector3.Zero)
                {
                    (samples[joint] ??= []).Add(offset.Length());
                }
                else
                {
                    (samples[joint] ??= []).Add(Vector3.Cross(offset, axes[joint]).Length());
                    (samplesX[joint] ??= []).Add(MathF.Abs(offset.X));
                    (samplesZ[joint] ??= []).Add(MathF.Abs(offset.Z));
                }
            }
        }

        for (var i = 0; i < radii.Length; i++)
        {
            var uniform = Percentile75(samples[i]);
            var x = Percentile75(samplesX[i]);
            var z = Percentile75(samplesZ[i]);
            radii[i] = new(uniform, x > 1e-4f ? x : uniform, z > 1e-4f ? z : uniform);
        }
        return radii;

        static float Percentile75(List<float>? values)
        {
            if (values is not { Count: >= 8 })
                return 0f;
            values.Sort();
            return values[values.Count * 3 / 4];
        }
    }

    private static Matrix4x4 SegmentTransformAnisotropic(Vector3 source, Vector3 target, float widthX, float widthZ)
    {
        var sourceLength = source.Length();
        var targetLength = target.Length();
        if (sourceLength < 1e-5f || targetLength < 1e-5f)
            return Matrix4x4.Identity;

        var a = source / sourceLength;
        if (MathF.Abs(a.Y) < 0.7f)
            return SegmentTransform(source, target, (widthX + widthZ) * 0.5f);

        var b = target / targetLength;
        var dot = Math.Clamp(Vector3.Dot(a, b), -1f, 1f);
        var axis = Vector3.Cross(a, b);
        if (dot < -0.9999f)
            axis = Vector3.Cross(a, Vector3.UnitX);

        var scale = Matrix4x4.CreateScale(widthX, targetLength / sourceLength, widthZ);
        return axis.LengthSquared() > 1e-10f
            ? scale * Matrix4x4.CreateFromAxisAngle(Vector3.Normalize(axis), MathF.Acos(dot))
            : scale;
    }

    private static Matrix4x4 SegmentTransform(Vector3 source, Vector3 target, float width)
    {
        var sourceLength = source.Length();
        var targetLength = target.Length();
        if (sourceLength < 1e-5f || targetLength < 1e-5f)
            return Matrix4x4.Identity;

        var a = source / sourceLength;
        var b = target / targetLength;
        var dot = Math.Clamp(Vector3.Dot(a, b), -1f, 1f);
        var axis = Vector3.Cross(a, b);
        if (dot < -0.9999f)
            axis = Vector3.Cross(a, MathF.Abs(a.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX);

        var stretch = targetLength / sourceLength - width;
        var scale = Matrix4x4.CreateScale(width);
        scale.M11 += stretch * a.X * a.X;
        scale.M12 += stretch * a.X * a.Y;
        scale.M13 += stretch * a.X * a.Z;
        scale.M21 = scale.M12;
        scale.M22 += stretch * a.Y * a.Y;
        scale.M23 += stretch * a.Y * a.Z;
        scale.M31 = scale.M13;
        scale.M32 = scale.M23;
        scale.M33 += stretch * a.Z * a.Z;

        return axis.LengthSquared() > 1e-10f
            ? scale * Matrix4x4.CreateFromAxisAngle(Vector3.Normalize(axis), MathF.Acos(dot))
            : scale;
    }
}
