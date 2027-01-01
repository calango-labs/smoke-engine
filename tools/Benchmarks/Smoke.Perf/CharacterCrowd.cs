using Smoke.Animation;
using Smoke.Assets;
using Smoke.Characters;
using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.Physics;
using System.Numerics;

namespace Smoke.Perf;

/// <summary>
/// Characters built in code: 53 joints with one rotation track each, about 10,000 triangles and two blended clips, close to what a game
/// imports. Each one walks or runs in place at its own speed, so no two share a pose.
/// </summary>
internal sealed class CharacterCrowd
{
    private const int Slices = 12;
    private const int Stacks = 9;
    private const int Keys = 31;

    private readonly AnimatedCharacter[] _characters;
    private readonly CharacterState[] _states;

    public CharacterCrowd(GameScene scene, int count, int seed, bool levelsOfDetail)
    {
        var set = CreateSet(levelsOfDetail);
        var random = new Random(seed);
        var grid = (int)Math.Ceiling(Math.Sqrt(count));
        _characters = new AnimatedCharacter[count];
        _states = new CharacterState[count];
        for (var i = 0; i < count; i++)
        {
            var position = new Vector3((i % grid - grid * 0.5f) * 1.4f, 0f, (i / grid - grid * 0.5f) * 1.4f);
            var tint = new Vector3(0.3f + random.NextSingle() * 0.6f, 0.3f + random.NextSingle() * 0.6f, 0.3f + random.NextSingle() * 0.6f);
            _characters[i] = new AnimatedCharacter(scene, set, position, tint);
            _states[i] = new CharacterState(position, new Vector3(0f, 0f, 1.5f + random.NextSingle() * 2.5f), true, Vector3.UnitY);
        }
    }

    public void Update(float deltaTime)
    {
        for (var i = 0; i < _characters.Length; i++)
        {
            _characters[i].Advance(deltaTime, in _states[i], Vector3.UnitZ);
            _characters[i].Commit();
        }
    }

    private static CharacterAnimationSet CreateSet(bool levelsOfDetail)
    {
        var names = new List<string>();
        var parents = new List<int>();
        var positions = new List<Vector3>();
        var radii = new List<float>();

        int Joint(string name, int parent, Vector3 position, float radius)
        {
            names.Add(name);
            parents.Add(parent);
            positions.Add(position);
            radii.Add(radius);
            return names.Count - 1;
        }

        var hips = Joint("Hips", -1, new(0f, 0.95f, 0f), 0.15f);
        var chest = hips;
        for (var i = 0; i < 4; i++)
            chest = Joint($"Spine{i}", chest, new(0f, 1.05f + i * 0.11f, 0f), 0.14f);
        var neck = Joint("Neck", chest, new(0f, 1.5f, 0f), 0.07f);
        Joint("Head", neck, new(0f, 1.65f, 0f), 0.13f);
        foreach (var side in (ReadOnlySpan<int>)[-1, 1])
        {
            var arm = chest;
            for (var i = 0; i < 4; i++)
                arm = Joint($"Arm{side}_{i}", arm, new(side * (0.16f + i * 0.16f), 1.4f, 0f), 0.06f);
            for (var finger = 0; finger < 5; finger++)
            {
                var parent = arm;
                for (var i = 0; i < 3; i++)
                    parent = Joint($"Finger{side}_{finger}_{i}", parent, new(side * (0.7f + i * 0.03f), 1.4f, (finger - 2) * 0.02f), 0.012f);
            }
            var leg = hips;
            for (var i = 0; i < 4; i++)
                leg = Joint($"Leg{side}_{i}", leg, new(side * 0.1f, 0.85f - i * 0.25f, 0f), 0.08f);
        }

        var joints = names.Count;
        var rest = new JointTransform[joints];
        var inverseBind = new Matrix4x4[joints];
        for (var joint = 0; joint < joints; joint++)
        {
            var parent = parents[joint] < 0 ? Vector3.Zero : positions[parents[joint]];
            rest[joint] = JointTransform.Identity with { Translation = positions[joint] - parent };
            inverseBind[joint] = Matrix4x4.CreateTranslation(-positions[joint]);
        }
        var skeleton = new Skeleton(names.ToArray(), parents.ToArray(), rest, inverseBind);

        AnimationClip[] clips = [CreateClip("Walk", joints, 1f, 0.25f), CreateClip("Run", joints, 0.7f, 0.5f)];
        var mesh = CreateMesh(positions, radii);
        if (levelsOfDetail)
            mesh = SkinnedMeshSimplifier.AddLods(mesh, new(0.25f, 0.5f), new(0.12f, 0.2f));
        var model = new SkinnedModelAsset(mesh, skeleton, [], [], clips, []);
        return new CharacterAnimationSet(model, new LocomotionBlend(skeleton, [new(clips[0], 1.5f), new(clips[1], 4f)], 1.5f, 0f));
    }

    private static AnimationClip CreateClip(string name, int joints, float duration, float swing)
    {
        var tracks = new AnimationTrack[joints];
        var times = new float[Keys];
        var values = new Vector4[Keys];
        for (var joint = 0; joint < joints; joint++)
        {
            for (var key = 0; key < Keys; key++)
            {
                var phase = key / (Keys - 1f);
                times[key] = phase * duration;
                var angle = swing * MathF.Sin(MathF.Tau * phase + joint * 0.4f);
                values[key] = new Vector4(MathF.Sin(angle * 0.5f), 0f, 0f, MathF.Cos(angle * 0.5f));
            }
            tracks[joint] = new AnimationTrack(joint, AnimationPath.Rotation, AnimationInterpolation.Linear, times, values);
        }
        return new AnimationClip(name, joints, tracks);
    }

    /// <summary>One sphere per joint, each vertex shared with the next joint so that all of them blend two influences.</summary>
    private static SkinnedMeshData CreateMesh(List<Vector3> positions, List<float> radii)
    {
        var vertices = new List<MeshVertex>();
        var weights = new List<MeshSkinWeights>();
        var indices = new List<uint>();
        for (var joint = 0; joint < positions.Count; joint++)
        {
            var first = (uint)vertices.Count;
            var other = (ushort)(joint == 0 ? 0 : joint - 1);
            for (var stack = 0; stack <= Stacks; stack++)
            {
                var (sinTheta, cosTheta) = MathF.SinCos(MathF.PI * stack / Stacks);
                for (var slice = 0; slice <= Slices; slice++)
                {
                    var (sinPhi, cosPhi) = MathF.SinCos(MathF.Tau * slice / Slices);
                    var normal = new Vector3(sinTheta * cosPhi, cosTheta, sinTheta * sinPhi);
                    var position = positions[joint] + normal * radii[joint];
                    vertices.Add(new MeshVertex(position.X, position.Y, position.Z, 1f, 1f, 1f, normal.X, normal.Y, normal.Z));
                    weights.Add(new MeshSkinWeights((ushort)joint, other, 0, 0, 0.9f, 0.1f, 0f, 0f));
                }
            }
            for (var stack = 0u; stack < Stacks; stack++)
            {
                for (var slice = 0u; slice < Slices; slice++)
                {
                    var a = first + stack * (Slices + 1) + slice;
                    var b = a + Slices + 1;
                    indices.AddRange([a, a + 1, b + 1, a, b + 1, b]);
                }
            }
        }
        return new SkinnedMeshData(new MeshData("PerfCharacter", vertices.ToArray(), indices.ToArray()), weights.ToArray(), positions.Count);
    }
}
