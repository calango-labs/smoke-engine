using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Xunit;

namespace Smoke.Physics.Tests;

/// <summary>Compares default characters with a trajectory recorded before moving platforms and jump forgiveness existed.</summary>
/// <remarks>
/// To record again, check out the revision to compare with, run this test there and copy the fingerprint, hash and
/// samples from the failure message. The course uses only literals and exact operations, so the C runtime of the
/// platform does not affect it. Bepu's bits still depend on the processor, so the hash applies to machines whose
/// fingerprint matches the recording one and the samples apply everywhere.
/// </remarks>
public sealed class CharacterReferenceTrajectoryTests
{
    private const float StepSeconds = 1f / 60;
    private const int StepsPerLeg = 180;
    private const int StepsPerSample = 60;
    private const float SampleTolerance = 0.02f;
    private const uint RecordedFingerprint = 0x0A396D29;
    private const ulong RecordedHash = 0x79DB26DBEBF5C239;

    // Start, walking velocity and whether the jump stays requested for the whole leg instead of one step.
    private static readonly (Vector3 Start, Vector2 Velocity, bool HoldJump)[] s_legs =
    [
        (new(-20, 0, -20), new(3, 1), true),
        (new(-3, 0, -10), new(3, 0), false),
        (new(-2, 0, 0), new(3, 0.25f), false),
        (new(-2, 0, 8), new(3, 0), false),
        (new(12, 0, 14), new(2, 2.5f), false),
        (new(-14, 0, 4), new(2.5f, 0), false),
        (new(-16, 2, 20), new(2, 0.5f), false)
    ];

    private static readonly Vector3[] s_recordedSamples =
    [
        new(-17.000046f, 0.09341622f, -19.000015f),
        new(-14.000053f, 0.1708579f, -18.00003f),
        new(-11.000042f, 0.24557461f, -17.000046f),
        new(-0.3873006f, 4.656613E-09f, -10f),
        new(0.54718715f, 1.1023924f, -10f),
        new(2.6000001f, 0.29999998f, -10f),
        new(0.9497015f, 0.16681476f, 0.25383434f),
        new(3.667264f, 2.281735f, 0.52939737f),
        new(6.397327f, 3.3120031f, 0.80496037f),
        new(0.459659f, 4.656613E-09f, 8f),
        new(1.0748736f, 1.0944169f, 8f),
        new(0.45965898f, -8.707866E-08f, 8f),
        new(14.000026f, 4.656613E-09f, 16.1f),
        new(16.000051f, 1.0944169f, 16.1f),
        new(18.000021f, -2.8871E-08f, 16.1f),
        new(-11.611803f, 4.656613E-09f, 4f),
        new(-9.840123f, 1.1083488f, 4.000005f),
        new(-7.3667593f, -9.778887E-09f, 4.000015f),
        new(-14.001308f, 0.318143f, 20.504093f),
        new(-12.016471f, 1.3828454f, 21.011042f),
        new(-10.0438795f, 0.26112694f, 21.545965f)
    ];

    [Fact]
    public void DefaultCharactersReproduceTheRecordedTrajectory()
    {
        using var world = CreateCourse(out var crate);
        var settings = new CharacterControllerSettings { Radius = 0.4f, PushForce = 200 };
        using var character = new CharacterController(world, settings, Vector3.Zero);
        using var bystander = new CharacterController(world, settings with { EnableCharacterContacts = true }, new(-8.6f, 0, 4));
        var hash = 14695981039346656037UL;
        var samples = new List<Vector3>();
        int airborne = 0, sloped = 0, stepped = 0;
        foreach (var (start, velocity, holdJump) in s_legs)
        {
            character.Teleport(start);
            for (var step = 0; step < StepsPerLeg; step++)
            {
                var state = character.Step(new CharacterInput(velocity, holdJump || step == 100), StepSeconds);
                Add(ref hash, state);
                Add(ref hash, bystander.Step(default, StepSeconds));
                world.Step(StepSeconds);
                Add(ref hash, world.GetBodyState(crate).Position);
                airborne += state.IsGrounded ? 0 : 1;
                sloped += state.IsGrounded && state.GroundNormal.Y < 0.99f ? 1 : 0;
                stepped += state.IsGrounded && MathF.Abs(state.Position.Y - 0.3f) < 0.001f ? 1 : 0;
                if ((step + 1) % StepsPerSample == 0)
                    samples.Add(state.Position);
            }
        }

        Assert.True(airborne > 100 && sloped > 50 && stepped > 20, $"airborne {airborne}, sloped {sloped}, stepped {stepped}");
        Assert.True(world.GetBodyState(crate).Position.X > -9.5f, $"crate {world.GetBodyState(crate).Position}");
        var recording = $"fingerprint 0x{Fingerprint():X8}, hash 0x{hash:X16}, samples\n" +
            string.Join(",\n", samples.Select(sample => FormattableString.Invariant($"new({sample.X:R}f, {sample.Y:R}f, {sample.Z:R}f)")));
        Assert.True(samples.Count == s_recordedSamples.Length, recording);
        for (var i = 0; i < samples.Count; i++)
            Assert.True(Vector3.Distance(samples[i], s_recordedSamples[i]) <= SampleTolerance, $"sample {i}: {recording}");
        if (Fingerprint() == RecordedFingerprint)
            Assert.True(hash == RecordedHash, recording);
    }

    private static PhysicsWorld CreateCourse(out PhysicsBodyId crate)
    {
        var world = new PhysicsWorld(new(0, -9.81f, 0), workerThreadCount: 1);
        world.AddStaticBox(new(80, 1, 80), new(0, -0.5f, 0));
        // A climbable step followed by one above the limit.
        world.AddStaticBox(new(3, 0.3f, 4), new(1.5f, 0.15f, -10));
        world.AddStaticBox(new(3, 1.2f, 4), new(4.5f, 0.6f, -10));
        // A 30 degree ramp and a 60 degree one.
        world.AddStaticBox(new(8, 1, 4), new(3.5f, 1, 0), new Quaternion(0, 0, 0.25881905f, 0.9659258f));
        world.AddStaticBox(new(8, 1, 4), new(3, 3, 8), new Quaternion(0, 0, 0.5f, 0.8660254f));
        // A wall across the path.
        world.AddStaticBox(new(20, 3, 1), new(16, 1.5f, 17));
        crate = world.AddDynamicBox(Vector3.One, new(-11, 0.5f, 4), 5);
        // Bumpy terrain, which takes the static mesh paths.
        var descriptor = WorldHeightmapDescriptor.CreateExactChunkAligned(17, 16, 1, 0, 2);
        var heights = new ushort[17 * 17];
        for (var i = 0; i < heights.Length; i++)
            heights[i] = (ushort)(i * 7919 % 13 * 1200);
        world.AddStaticHeightmapChunk(descriptor, 0, 0, heights, origin: new(-18, 0, 18));
        return world;
    }

    private static void Add(ref ulong hash, in CharacterState state)
    {
        Add(ref hash, state.Position);
        Add(ref hash, state.Velocity);
        Add(ref hash, state.GroundNormal);
        hash = (hash ^ (state.IsGrounded ? 1UL : 0UL)) * 1099511628211UL;
    }

    private static void Add(ref ulong hash, Vector3 value)
    {
        foreach (var bits in MemoryMarshal.Cast<Vector3, uint>(new ReadOnlySpan<Vector3>(in value)))
            hash = (hash ^ bits) * 1099511628211UL;
    }

    /// <summary>Tells apart vector widths and the vendor specific bits of the reciprocal estimates.</summary>
    private static uint Fingerprint()
    {
        var fingerprint = (uint)Vector<float>.Count * 16777619u ^ (uint)RuntimeInformation.ProcessArchitecture;
        if (!Sse.IsSupported)
            return fingerprint;
        var values = Vector128.Create(1.1f, 2.7f, 5.3f, 9.9f);
        var estimates = Sse.Reciprocal(values).AsUInt32() ^ Sse.ReciprocalSqrt(values).AsUInt32();
        for (var i = 0; i < 4; i++)
            fingerprint = (fingerprint ^ estimates[i]) * 16777619u;
        return fingerprint ^ (Avx512F.IsSupported ? 1u : 0u);
    }
}
