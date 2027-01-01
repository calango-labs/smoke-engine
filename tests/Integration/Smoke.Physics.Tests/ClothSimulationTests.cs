using Smoke.Physics;
using System.Numerics;
using Xunit;

namespace Smoke.Physics.Tests;

public sealed class ClothSimulationTests
{
    private const float Step = 1f / 60f;

    /// <summary>A cape 1 m wide and 1.5 m long that starts level, so that it has to fall, held by its first row.</summary>
    private static ClothSimulation CreateCape(ClothSettings? settings = null)
    {
        var cape = new ClothSimulation(9, 13, new(-0.5f, 2f, 0f), Vector3.UnitX, new(0f, 0f, -1.5f), settings);
        CarryTo(cape, 0f);
        return cape;
    }

    private static void CarryTo(ClothSimulation cape, float z)
    {
        for (var column = 0; column < cape.Columns; column++)
            cape.Pin(column, 0, new(-0.5f + column / (cape.Columns - 1f), 2f, z));
    }

    private static Vector3 Average(ReadOnlySpan<Vector3> positions)
    {
        var sum = Vector3.Zero;
        foreach (var position in positions)
            sum += position;
        return sum / positions.Length;
    }

    private static void Run(ClothSimulation cloth, int steps, Vector3 wind = default, params ReadOnlySpan<ClothCapsule> capsules)
    {
        for (var i = 0; i < steps; i++)
            cloth.Step(Step, wind, capsules);
    }

    [Fact]
    public void HangsFromItsPinsWithoutStretching()
    {
        var cape = CreateCape();
        Run(cape, 600);
        for (var column = 0; column < cape.Columns; column++)
        {
            Assert.Equal(new Vector3(-0.5f + column / 8f, 2f, 0f), cape.Positions[column]);
            var hem = cape.Positions[12 * cape.Columns + column];
            Assert.InRange(hem.Y, 2f - 1.5f * 1.03f, 2f - 1.5f * 0.97f);
            Assert.InRange(MathF.Abs(hem.Z), 0f, 0.1f);
        }
    }

    [Fact]
    public void WindLiftsTheHemAndStillAirDoesNot()
    {
        var calm = CreateCape();
        var windy = CreateCape();
        Run(calm, 300);
        Run(windy, 300, new(0f, 0f, -8f));
        Assert.InRange(Average(calm.Positions).Z, -0.05f, 0.05f);
        Assert.True(Average(windy.Positions).Z < -0.3f, $"The wind moved the cloth to {Average(windy.Positions)}.");

        // Without drag the same wind does nothing.
        var ignoring = CreateCape(new ClothSettings { AirDrag = 0f });
        var reference = CreateCape(new ClothSettings { AirDrag = 0f });
        Run(ignoring, 60, new(0f, 0f, -8f));
        Run(reference, 60);
        Assert.True(ignoring.Positions.SequenceEqual(reference.Positions));
    }

    [Fact]
    public void StaysOutsideCapsulesWhileCarriedThroughThem()
    {
        var settings = new ClothSettings();
        var cape = CreateCape(settings);
        var body = new ClothCapsule(new(0f, 0.6f, 0.35f), new(0f, 1.6f, 0.35f), 0.25f);
        Run(cape, 120, default, body);
        var touched = false;
        for (var step = 0; step < 60; step++)
        {
            CarryTo(cape, 0.35f * step / 59f);
            cape.Step(Step, default, [body]);
            foreach (var position in cape.Positions[cape.Columns..])
            {
                var nearest = new Vector3(0f, Math.Clamp(position.Y, 0.6f, 1.6f), 0.35f);
                var distance = Vector3.Distance(position, nearest);
                Assert.True(distance >= body.Radius + settings.Thickness - 1e-4f, $"Step {step}: {position} is {distance} m from the axis.");
                touched |= distance < body.Radius + settings.Thickness + 1e-3f;
            }
        }
        Assert.True(touched, "The cloth never reached the capsule.");
    }

    [Fact]
    public void SofterClothFoldsMore()
    {
        // Held by the middle of its first row, the sides of a stiff cloth droop less.
        static float Droop(float softness)
        {
            var cloth = new ClothSimulation(9, 9, new(-0.5f, 2f, 0f), Vector3.UnitX, new(0f, 0f, -1f), new ClothSettings { Softness = softness, Damping = 0.9f });
            for (var row = 0; row < 9; row++)
                cloth.Pin(4, row, cloth.Positions[row * 9 + 4]);
            Run(cloth, 600);
            return 2f - cloth.Positions[4 * 9].Y;
        }
        Assert.True(Droop(1f) > Droop(0f) * 1.1f, $"soft={Droop(1f)} stiff={Droop(0f)}");
    }

    private static float LongestThread(ClothSimulation cape)
    {
        var longest = 0f;
        for (var i = cape.Columns; i < cape.Positions.Length; i++)
            longest = MathF.Max(longest, Vector3.Distance(cape.Positions[i], cape.Positions[i - cape.Columns]));
        return longest / (cape.Length / (cape.Rows - 1));
    }

    [Fact]
    public void SuddenStartsAndStopsBarelyStretchIt()
    {
        var cape = CreateCape();
        Run(cape, 120);
        var (z, worst) = (0f, 0f);
        for (var step = 0; step < 180; step++)
        {
            // Half a second at 10 m/s, then half a second standing.
            z += step / 30 % 2 == 0 ? 10f * Step : 0f;
            CarryTo(cape, z);
            cape.Step(Step);
            worst = MathF.Max(worst, LongestThread(cape));
        }
        Assert.InRange(worst, 1f, 1.25f);
    }

    [Fact]
    public void RecoversFromViolentShaking()
    {
        var cape = CreateCape();
        for (var step = 0; step < 300; step++)
        {
            CarryTo(cape, MathF.Sin(step * 0.3f) * 3f);
            cape.Step(Step, new(0f, 0f, 60f), [new(Vector3.Zero, Vector3.Zero, 1f)]);
        }
        CarryTo(cape, 0f);
        Run(cape, 600);
        Assert.InRange(LongestThread(cape), 0.95f, 1.05f);
        Assert.InRange(cape.Positions[^1].Y, 0.4f, 0.6f);
    }

    [Fact]
    public void UnpinnedClothFallsAndRestartPutsItBack()
    {
        var cape = CreateCape();
        Run(cape, 60);
        for (var column = 0; column < cape.Columns; column++)
            cape.Unpin(column, 0);
        Run(cape, 60);
        Assert.True(cape.Positions[0].Y < 0f);

        cape.Restart(new(5f, 1f, 0f), new(0f, 0f, 3f), -Vector3.UnitY);
        Assert.Equal(new Vector3(5f, 1f, 0f), cape.Positions[0]);
        Assert.Equal(0f, Vector3.Distance(new(5f, -0.5f, 1f), cape.Positions[^1]), 1e-5f);
    }

    [Fact]
    public void StepsRepeatExactlyWithoutAllocating()
    {
        var first = CreateCape();
        var second = CreateCape();
        ClothCapsule[] capsules = [new(new(0f, 0.5f, 0f), new(0f, 1.5f, 0f), 0.2f)];
        first.Step(Step, Vector3.UnitZ, capsules);
        second.Step(Step, Vector3.UnitZ, capsules);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
            first.Step(Step, Vector3.UnitZ, capsules);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        for (var i = 0; i < 100; i++)
            second.Step(Step, Vector3.UnitZ, capsules);
        Assert.True(first.Positions.SequenceEqual(second.Positions));
    }

    [Fact]
    public void RejectsInvalidInput()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ClothSimulation(1, 4, default, Vector3.UnitX, Vector3.UnitY));
        Assert.Throws<ArgumentException>(() => new ClothSimulation(4, 4, default, Vector3.UnitX, Vector3.UnitX));
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateCape(new ClothSettings { Softness = 2f }));
        var cape = CreateCape();
        Assert.Throws<ArgumentOutOfRangeException>(() => cape.Pin(9, 0, default));
        Assert.Throws<ArgumentOutOfRangeException>(() => cape.Pin(0, 0, new(float.NaN, 0f, 0f)));
        Assert.Throws<ArgumentOutOfRangeException>(() => cape.Step(-1f));
        Assert.Throws<ArgumentOutOfRangeException>(() => cape.Step(Step, default, [new(default, default, float.NaN)]));
    }
}
