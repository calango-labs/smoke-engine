using Smoke.Animation;
using Smoke.Assets;
using Smoke.Assets.Gltf;
using Smoke.Graphics.Abstractions;
using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Smoke.Platform.Tests.VisualTesting;

/// <summary>
/// A 2.1 m rectangular column with three joints, generated as a GLB and read back through <see cref="GlbMeshImporter"/>.
/// </summary>
/// <remarks>
/// The palette order (Tip, Root, Mid) differs from the hierarchy order and the armature carries the -90 degree X rotation
/// that Blender exports, so a wrong joint order or a dropped inverse bind matrix changes the result.
/// </remarks>
internal sealed class SkinnedColumnFixture
{
    public const float Height = 2.1f;
    public const float SegmentHeight = 0.7f;
    public const float HalfWidth = 0.18f;
    public const float HalfDepth = 0.12f;
    private const float BlendHalfSpan = 0.2f;
    private const int RingsPerSegment = 7;

    public static readonly Vector3 BindMin = new(-HalfWidth, 0f, -HalfDepth);
    public static readonly Vector3 BindMax = new(HalfWidth, Height, HalfDepth);
    public static readonly string[] PaletteJointNames = ["Tip", "Root", "Mid"];
    public static readonly (string Name, float Duration)[] ClipSpecs = [("Idle", 2f), ("Walk", 1f), ("Run", 0.6f), ("Aim", 0.5f)];

    private static readonly Quaternion ArmatureRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI / 2f);

    private readonly Dictionary<string, AnimationClip> _clips;

    public ImportedScene Scene { get; }
    public Skeleton Skeleton { get; }
    public SkinnedMeshData Mesh { get; }
    public AssetSocketBinding Socket { get; }

    /// <summary>A box that holds the skinned vertices of every clip, unlike the bind pose box.</summary>
    public Vector3 AnimatedMin { get; }
    public Vector3 AnimatedMax { get; }

    private SkinnedColumnFixture(ImportedScene scene)
    {
        Scene = scene;
        Skeleton = scene.CreateSkeleton(0);
        var node = Array.FindIndex(scene.Nodes.ToArray(), static n => n.SkinIndex is not null);
        Mesh = scene.CreateSkinnedMesh(node);
        Socket = scene.FindAttachment("Hand_R", 0);
        _clips = Enumerable.Range(0, scene.Animations.Length)
            .Select(i => scene.CreateAnimationClip(i, 0)).ToDictionary(static c => c.Name);

        var min = BindMin;
        var max = BindMax;
        foreach (var clip in _clips.Values)
            for (var step = 0; step < 32; step++)
                foreach (ref readonly var vertex in SkinOnCpu(SamplePalette(clip.Name, clip.Duration * step / 32f)).Vertices.Span)
                {
                    min = Vector3.Min(min, new(vertex.X, vertex.Y, vertex.Z));
                    max = Vector3.Max(max, new(vertex.X, vertex.Y, vertex.Z));
                }
        AnimatedMin = min - new Vector3(0.05f);
        AnimatedMax = max + new Vector3(0.05f);
    }

    public static SkinnedColumnFixture Create() => new(GlbMeshImporter.LoadScene(BuildGlb(), "skinned-column"));

    public AnimationClip Clip(string name) => _clips[name];

    /// <summary>Samples a clip through the shipping animation path.</summary>
    public Matrix4x4[] SamplePalette(string clip, float time)
    {
        var palette = new Matrix4x4[Skeleton.JointCount];
        SkeletonPose.EvaluateLoopingPalette(Skeleton, _clips[clip], time, new JointTransform[Skeleton.JointCount],
            new Matrix4x4[Skeleton.JointCount], palette);
        return palette;
    }

    public Matrix4x4[] RestPalette()
    {
        var local = new JointTransform[Skeleton.JointCount];
        var palette = new Matrix4x4[Skeleton.JointCount];
        SkeletonPose.CopyRestPose(Skeleton, local);
        SkeletonPose.EvaluatePalette(Skeleton, local, new Matrix4x4[Skeleton.JointCount], palette);
        return palette;
    }

    /// <summary>
    /// Independent reference: transforms each vertex by every influencing joint on the CPU and returns a static mesh.
    /// Normals use the inverse transpose of the blended matrix. <paramref name="quantizeWeights"/> applies the renderer's 8-bit
    /// weight packing first, which separates its rounding from real errors.
    /// </summary>
    public MeshData SkinOnCpu(ReadOnlySpan<Matrix4x4> palette, bool keepBindNormals = false, bool quantizeWeights = false)
    {
        var source = Mesh.Mesh.Vertices.Span;
        var weights = Mesh.Weights.Span;
        var vertices = new MeshVertex[source.Length];
        for (var i = 0; i < source.Length; i++)
        {
            var v = source[i];
            var w = weights[i];
            if (quantizeWeights)
            {
                var q = CompressedSkinWeights.From(in w);
                w = new(q.Joint0, q.Joint1, q.Joint2, q.Joint3, q.Weight0 / 255f, q.Weight1 / 255f, q.Weight2 / 255f, q.Weight3 / 255f);
            }
            var bind = new Vector3(v.X, v.Y, v.Z);
            var position = Vector3.Transform(bind, palette[w.Joint0]) * w.Weight0 + Vector3.Transform(bind, palette[w.Joint1]) * w.Weight1 +
                Vector3.Transform(bind, palette[w.Joint2]) * w.Weight2 + Vector3.Transform(bind, palette[w.Joint3]) * w.Weight3;
            var normal = new Vector3(v.NX, v.NY, v.NZ);
            if (!keepBindNormals)
            {
                var blend = palette[w.Joint0] * w.Weight0 + palette[w.Joint1] * w.Weight1 + palette[w.Joint2] * w.Weight2 + palette[w.Joint3] * w.Weight3;
                blend.Translation = Vector3.Zero;
                blend.M44 = 1f;
                if (!Matrix4x4.Invert(blend, out var inverse))
                    throw new InvalidOperationException("The blended joint matrix is singular.");
                normal = Vector3.Normalize(Vector3.TransformNormal(normal, Matrix4x4.Transpose(inverse)));
            }
            vertices[i] = new MeshVertex(position.X, position.Y, position.Z, v.R, v.G, v.B, normal.X, normal.Y, normal.Z, v.U, v.V, tw: v.TW);
        }
        return MeshData.CreateFromOwnedArrays("cpu-skinned", vertices, Mesh.Mesh.Indices.ToArray(),
            Mesh.Mesh.Primitives.ToArray(), Mesh.Mesh.Materials.ToArray());
    }

    /// <summary>Bends toward +X (degrees) and twists about the column at Mid, and bends at Tip, for one key.</summary>
    private readonly record struct Key(float Time, float MidBend, float MidTwist, float TipBend);

    private static Key[] KeysOf(string clip) => clip switch
    {
        "Idle" => [new(0f, 0f, 0f, 0f), new(1f, 6f, 0f, 8f), new(2f, 0f, 0f, 0f)],
        "Walk" => [new(0f, 35f, 0f, 20f), new(0.5f, -35f, 0f, -20f), new(1f, 35f, 0f, 20f)],
        "Run" => [new(0f, 60f, 25f, 40f), new(0.3f, -60f, -25f, -40f), new(0.6f, 60f, 25f, 40f)],
        "Aim" => [new(0f, 85f, 0f, 0f), new(0.25f, 90f, 0f, 5f), new(0.5f, 85f, 0f, 0f)],
        _ => throw new ArgumentOutOfRangeException(nameof(clip))
    };

    /// <summary>Builds the file. <paramref name="edit"/> changes its JSON first, for example to break a rule on purpose.</summary>
    public static byte[] BuildGlb(Action<JsonObject>? edit = null)
    {
        using var bin = new MemoryStream();
        var views = new List<object>();
        var accessors = new List<object>();

        int AddView(ReadOnlySpan<byte> bytes)
        {
            while (bin.Length % 4 != 0)
                bin.WriteByte(0);
            views.Add(new { buffer = 0, byteOffset = (int)bin.Length, byteLength = bytes.Length });
            bin.Write(bytes);
            return views.Count - 1;
        }
        int AddFloats(float[] values, string type, int components)
        {
            var bytes = new byte[values.Length * sizeof(float)];
            for (var i = 0; i < values.Length; i++)
                BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * sizeof(float)), values[i]);
            var view = AddView(bytes);
            accessors.Add(new { bufferView = view, componentType = 5126, count = values.Length / components, type });
            return accessors.Count - 1;
        }

        var primitives = new List<object>();
        for (var segment = 0; segment < 3; segment++)
        {
            var positions = new List<float>();
            var normals = new List<float>();
            var joints = new List<byte>();
            var weights = new List<float>();
            var indices = new List<ushort>();

            void AddVertex(Vector3 position, Vector3 normal)
            {
                positions.AddRange([position.X, position.Y, position.Z]);
                normals.AddRange([normal.X, normal.Y, normal.Z]);
                // Smooth weights around each inner joint, rigid elsewhere.
                var mid = Smooth(position.Y - SegmentHeight);
                var tip = Smooth(position.Y - 2f * SegmentHeight);
                float root = 1f - mid;
                joints.AddRange([1, 2, 0, 0]);
                weights.AddRange([root, mid - tip, tip, 0f]);
            }
            void AddQuad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 normal)
            {
                if (Vector3.Dot(Vector3.Cross(b - a, c - a), normal) < 0f)
                    (b, d) = (d, b);
                var first = (ushort)(positions.Count / 3);
                AddVertex(a, normal);
                AddVertex(b, normal);
                AddVertex(c, normal);
                AddVertex(d, normal);
                indices.AddRange([first, (ushort)(first + 1), (ushort)(first + 2), first, (ushort)(first + 2), (ushort)(first + 3)]);
            }

            Vector2[] corners = [new(HalfWidth, HalfDepth), new(-HalfWidth, HalfDepth), new(-HalfWidth, -HalfDepth), new(HalfWidth, -HalfDepth)];
            Vector3[] faceNormals = [Vector3.UnitZ, -Vector3.UnitX, -Vector3.UnitZ, Vector3.UnitX];
            for (var ring = 0; ring < RingsPerSegment; ring++)
            {
                var low = segment * SegmentHeight + ring * SegmentHeight / RingsPerSegment;
                var high = segment * SegmentHeight + (ring + 1) * SegmentHeight / RingsPerSegment;
                for (var side = 0; side < 4; side++)
                {
                    var p = corners[side];
                    var q = corners[(side + 1) % 4];
                    AddQuad(new(p.X, low, p.Y), new(q.X, low, q.Y), new(q.X, high, q.Y), new(p.X, high, p.Y), faceNormals[side]);
                }
            }
            if (segment is 0 or 2)
            {
                var y = segment == 0 ? 0f : Height;
                AddQuad(new(corners[0].X, y, corners[0].Y), new(corners[1].X, y, corners[1].Y), new(corners[2].X, y, corners[2].Y),
                    new(corners[3].X, y, corners[3].Y), segment == 0 ? -Vector3.UnitY : Vector3.UnitY);
            }

            var position = AddFloats([.. positions], "VEC3", 3);
            var normalAccessor = AddFloats([.. normals], "VEC3", 3);
            var jointView = AddView(joints.ToArray());
            accessors.Add(new { bufferView = jointView, componentType = 5121, count = joints.Count / 4, type = "VEC4" });
            var jointAccessor = accessors.Count - 1;
            var weightAccessor = AddFloats([.. weights], "VEC4", 4);
            var indexBytes = new byte[indices.Count * sizeof(ushort)];
            for (var i = 0; i < indices.Count; i++)
                BinaryPrimitives.WriteUInt16LittleEndian(indexBytes.AsSpan(i * sizeof(ushort)), indices[i]);
            var indexView = AddView(indexBytes);
            accessors.Add(new { bufferView = indexView, componentType = 5123, count = indices.Count, type = "SCALAR" });
            primitives.Add(new
            {
                attributes = new { POSITION = position, NORMAL = normalAccessor, JOINTS_0 = jointAccessor, WEIGHTS_0 = weightAccessor },
                indices = accessors.Count - 1,
                material = segment
            });
        }

        // World bind matrices of Tip, Root and Mid. glTF column-major order equals System.Numerics row order.
        var inverseBinds = new List<float>();
        foreach (var y in (ReadOnlySpan<float>)[2f * SegmentHeight, 0f, SegmentHeight])
        {
            Matrix4x4.Invert(Matrix4x4.CreateFromQuaternion(ArmatureRotation) * Matrix4x4.CreateTranslation(0f, y, 0f), out var m);
            inverseBinds.AddRange([m.M11, m.M12, m.M13, m.M14, m.M21, m.M22, m.M23, m.M24, m.M31, m.M32, m.M33, m.M34, m.M41, m.M42, m.M43, m.M44]);
        }
        var inverseBind = AddFloats([.. inverseBinds], "MAT4", 16);

        const int RootNode = 2, MidNode = 3, TipNode = 4;
        var animations = new List<object>();
        foreach (var (name, _) in ClipSpecs)
        {
            var keys = KeysOf(name);
            var input = AddFloats([.. keys.Select(static k => k.Time)], "SCALAR", 1);
            // In place: the root track holds one position.
            var root = AddFloats([.. keys.SelectMany(static _ => (float[])[0f, 0f, 0f])], "VEC3", 3);
            var mid = AddFloats([.. keys.SelectMany(static k => Rotation(k.MidBend, k.MidTwist))], "VEC4", 4);
            var tip = AddFloats([.. keys.SelectMany(static k => Rotation(k.TipBend, 0f))], "VEC4", 4);
            animations.Add(new
            {
                name,
                samplers = new[] { new { input, output = root }, new { input, output = mid }, new { input, output = tip } },
                channels = new[]
                {
                    new { sampler = 0, target = new { node = RootNode, path = "translation" } },
                    new { sampler = 1, target = new { node = MidNode, path = "rotation" } },
                    new { sampler = 2, target = new { node = TipNode, path = "rotation" } }
                }
            });
        }

        float[] offset = [0f, 0f, SegmentHeight];
        object Material(string name, float r, float g, float b) => new
        {
            name,
            pbrMetallicRoughness = new { baseColorFactor = (float[])[r, g, b, 1f], metallicFactor = 0f, roughnessFactor = 0.8f }
        };
        var gltf = new
        {
            asset = new { version = "2.0" },
            scene = 0,
            scenes = new[] { new { nodes = (int[])[0, 1] } },
            nodes = new object[]
            {
                new { name = "Column", mesh = 0, skin = 0 },
                new { name = "Armature", rotation = (float[])[ArmatureRotation.X, ArmatureRotation.Y, ArmatureRotation.Z, ArmatureRotation.W], children = (int[])[RootNode] },
                new { name = "Root", children = (int[])[MidNode] },
                new { name = "Mid", translation = offset, children = (int[])[TipNode] },
                new { name = "Tip", translation = offset, children = (int[])[5] },
                new { name = "Hand_R", translation = offset }
            },
            meshes = new[] { new { name = "ColumnMesh", primitives } },
            materials = (object[])[Material("RootSegment", 0.85f, 0.08f, 0.06f), Material("MidSegment", 0.08f, 0.75f, 0.12f), Material("TipSegment", 0.08f, 0.2f, 0.95f)],
            skins = new[] { new { name = "ColumnSkin", joints = (int[])[TipNode, RootNode, MidNode], inverseBindMatrices = inverseBind } },
            animations,
            buffers = new[] { new { byteLength = (int)bin.Length } },
            bufferViews = views,
            accessors
        };
        var json = JsonSerializer.SerializeToNode(gltf)!.AsObject();
        edit?.Invoke(json);
        return Pack(JsonSerializer.SerializeToUtf8Bytes(json), bin.ToArray());

        static float Smooth(float distance)
        {
            var t = Math.Clamp((distance + BlendHalfSpan) / (2f * BlendHalfSpan), 0f, 1f);
            return t * t * (3f - 2f * t);
        }

        // The armature maps local Z to world up and local Y to world -Z, so a positive angle about local Y leans toward +X.
        static float[] Rotation(float bendDegrees, float twistDegrees)
        {
            var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, bendDegrees * MathF.PI / 180f) *
                Quaternion.CreateFromAxisAngle(Vector3.UnitZ, twistDegrees * MathF.PI / 180f);
            return [q.X, q.Y, q.Z, q.W];
        }
    }

    private static byte[] Pack(byte[] json, byte[] bin)
    {
        var jsonLength = (json.Length + 3) & ~3;
        var binLength = (bin.Length + 3) & ~3;
        var result = new byte[12 + 8 + jsonLength + 8 + binLength];
        var span = result.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(span, 0x46546C67u);
        BinaryPrimitives.WriteUInt32LittleEndian(span[4..], 2u);
        BinaryPrimitives.WriteUInt32LittleEndian(span[8..], (uint)result.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(span[12..], (uint)jsonLength);
        BinaryPrimitives.WriteUInt32LittleEndian(span[16..], 0x4E4F534Au);
        json.CopyTo(span[20..]);
        span[(20 + json.Length)..(20 + jsonLength)].Fill((byte)' ');
        var offset = 20 + jsonLength;
        BinaryPrimitives.WriteUInt32LittleEndian(span[offset..], (uint)binLength);
        BinaryPrimitives.WriteUInt32LittleEndian(span[(offset + 4)..], 0x004E4942u);
        bin.CopyTo(span[(offset + 8)..]);
        return result;
    }
}
