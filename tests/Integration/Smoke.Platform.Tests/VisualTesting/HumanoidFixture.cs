using Smoke.Animation;
using Smoke.Assets;
using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.Platform.Tests.VisualTesting;

/// <summary>A humanoid of any build that looks along +Z, with its arms out to the sides and one rounded volume per body part.</summary>
/// <param name="Height">From the soles to the top of the head, in metres.</param>
/// <param name="Girth">Scales the thickness of every part.</param>
internal sealed record HumanoidFixture(float Height = 1.78f, float Girth = 1f)
{
    public static readonly string[] JointNames =
    [
        "Hips", "Spine", "Chest", "Neck", "Head", "UpperArm.L", "LowerArm.L", "Hand.L", "UpperArm.R", "LowerArm.R", "Hand.R",
        "UpperLeg.L", "LowerLeg.L", "Foot.L", "UpperLeg.R", "LowerLeg.R", "Foot.R"
    ];

    private static readonly int[] Parents = [-1, 0, 1, 2, 3, 2, 5, 6, 2, 8, 9, 0, 11, 12, 0, 14, 15];

    // For a height of 1.
    private static readonly Vector3[] Joints =
    [
        new(0f, 0.53f, 0f), new(0f, 0.59f, 0f), new(0f, 0.66f, 0f), new(0f, 0.83f, 0f), new(0f, 0.87f, 0f),
        new(0.115f, 0.81f, 0f), new(0.275f, 0.81f, 0f), new(0.42f, 0.81f, 0f), new(-0.115f, 0.81f, 0f), new(-0.275f, 0.81f, 0f), new(-0.42f, 0.81f, 0f),
        new(0.055f, 0.5f, 0f), new(0.055f, 0.275f, 0f), new(0.055f, 0.05f, 0f), new(-0.055f, 0.5f, 0f), new(-0.055f, 0.275f, 0f), new(-0.055f, 0.05f, 0f)
    ];

    public Skeleton CreateSkeleton(HumanoidRigProfile? profile = null, string[]? names = null)
    {
        var rest = new JointTransform[Joints.Length];
        var inverse = new Matrix4x4[Joints.Length];
        for (var i = 0; i < rest.Length; i++)
        {
            rest[i] = new((Joints[i] - (Parents[i] < 0 ? default : Joints[Parents[i]])) * Height, Quaternion.Identity, Vector3.One);
            inverse[i] = Matrix4x4.CreateTranslation(-Joints[i] * Height);
        }
        return new(names ?? JointNames, Parents, rest, inverse, profile: profile);
    }

    public SkinnedModelAsset CreateModel(params ReadOnlySpan<AnimationClip> clips)
    {
        var vertices = new List<MeshVertex>();
        var weights = new List<MeshSkinWeights>();
        var indices = new List<uint>();
        var (skin, shirt, trousers, shoes) = (new Vector3(0.85f, 0.62f, 0.48f), new Vector3(0.2f, 0.4f, 0.75f), new Vector3(0.25f, 0.25f, 0.3f), new Vector3(0.12f, 0.1f, 0.1f));
        Add(0, new(0f, 0.48f, 0f), new(0f, 0.61f, 0f), 0.085f, 0.06f, trousers);
        Add(1, new(0f, 0.57f, 0f), new(0f, 0.69f, 0f), 0.08f, 0.056f, shirt);
        Add(2, new(0f, 0.63f, 0f), new(0f, 0.835f, 0f), 0.1f, 0.062f, shirt);
        Add(3, new(0f, 0.81f, 0f), new(0f, 0.89f, 0f), 0.03f, 0.03f, skin);
        Add(4, new(0f, 0.865f, 0f), new(0f, 1f, 0f), 0.045f, 0.055f, skin);
        // A nose shows where the head looks.
        Add(4, new(0f, 0.925f, 0.05f), new(0f, 0.925f, 0.07f), 0.008f, 0.01f, new(0.9f, 0.3f, 0.2f));
        foreach (var (side, arm, leg) in (ReadOnlySpan<(float, int, int)>)[(1f, 5, 11), (-1f, 8, 14)])
        {
            Add(arm, new(0.1f * side, 0.81f, 0f), new(0.285f * side, 0.81f, 0f), 0.03f, 0.03f, shirt);
            Add(arm + 1, new(0.265f * side, 0.81f, 0f), new(0.43f * side, 0.81f, 0f), 0.024f, 0.024f, skin);
            Add(arm + 2, new(0.41f * side, 0.81f, 0f), new(0.5f * side, 0.81f, 0f), 0.014f, 0.026f, skin);
            Add(leg, new(0.055f * side, 0.525f, 0f), new(0.055f * side, 0.255f, 0f), 0.046f, 0.046f, trousers);
            Add(leg + 1, new(0.055f * side, 0.295f, 0f), new(0.055f * side, 0.03f, 0f), 0.034f, 0.034f, trousers);
            Add(leg + 2, new(0.055f * side, 0.025f, -0.035f), new(0.055f * side, 0.025f, 0.11f), 0.028f, 0.025f, shoes, fixedThickness: true);
        }
        var mesh = MeshData.CreateFromOwnedArrays($"humanoid-{Height}-{Girth}", [.. vertices], [.. indices], [new MeshPrimitive(0, (uint)indices.Count, 0)], [MeshMaterial.PreviewDefault]);
        return new(new SkinnedMeshData(mesh, [.. weights], Joints.Length), CreateSkeleton(), [], [], clips, [], 0.6f);

        // A tube with an elliptical section and round ends.
        void Add(int joint, Vector3 from, Vector3 to, float radiusX, float radiusZ, Vector3 color, bool fixedThickness = false)
        {
            const int Sides = 20, Rings = 14;
            var (start, end) = (from * Height, to * Height);
            var scale = Height * (fixedThickness ? 1f : Girth);
            var axis = Vector3.Normalize(end - start);
            var depth = MathF.Abs(axis.Z) > 0.9f ? Vector3.UnitY : Vector3.UnitZ;
            var across = Vector3.Cross(axis, depth);
            var first = (uint)vertices.Count;
            for (var ring = 0; ring <= Rings; ring++)
            {
                var along = 0.5f - 0.5f * MathF.Cos(MathF.PI * ring / Rings);
                // A super-ellipse keeps the middle thick.
                var thickness = MathF.Pow(MathF.Max(0f, 1f - MathF.Pow(MathF.Abs(2f * along - 1f), 4f)), 0.25f);
                for (var side = 0; side < Sides; side++)
                {
                    var (sine, cosine) = MathF.SinCos(MathF.Tau * side / Sides);
                    var position = Vector3.Lerp(start, end, along) + (across * (cosine * radiusX) + depth * (sine * radiusZ)) * (thickness * scale);
                    var slope = MathF.Pow(2f * along - 1f, 3f);
                    var normal = Vector3.Normalize(across * (cosine * thickness) + depth * (sine * thickness) + axis * slope);
                    vertices.Add(new(position.X, position.Y, position.Z, color.X, color.Y, color.Z, normal.X, normal.Y, normal.Z));
                    weights.Add(new((ushort)joint, 0, 0, 0, 1f, 0f, 0f, 0f));
                    if (ring == Rings)
                        continue;
                    var a = first + (uint)(ring * Sides + side);
                    var b = first + (uint)(ring * Sides + (side + 1) % Sides);
                    indices.AddRange([a, b, b + Sides, a, b + Sides, a + Sides]);
                }
            }
        }
    }

    /// <summary>A clip whose joints turn to the given model-space rotations at each key.</summary>
    public static AnimationClip Clip(string name, float duration, params ReadOnlySpan<(string Joint, Quaternion[] Keys)> tracks)
    {
        var result = new List<AnimationTrack>();
        foreach (var (joint, keys) in tracks)
        {
            var times = Enumerable.Range(0, keys.Length).Select(i => keys.Length == 1 ? 0f : duration * i / (keys.Length - 1)).ToArray();
            var values = keys.Select(static q => new Vector4(q.X, q.Y, q.Z, q.W)).ToArray();
            if (keys.Length == 1)
                (times, values) = ([0f, duration], [values[0], values[0]]);
            result.Add(new(Array.IndexOf(JointNames, joint), AnimationPath.Rotation, AnimationInterpolation.Linear, times, values));
        }
        return new(name, JointNames.Length, [.. result]);
    }

    /// <summary>A rotation about X, then Y, then Z, in degrees.</summary>
    public static Quaternion Turn(float x, float y = 0f, float z = 0f) =>
        Quaternion.CreateFromAxisAngle(Vector3.UnitZ, float.DegreesToRadians(z)) *
        Quaternion.CreateFromAxisAngle(Vector3.UnitY, float.DegreesToRadians(y)) *
        Quaternion.CreateFromAxisAngle(Vector3.UnitX, float.DegreesToRadians(x));
}
