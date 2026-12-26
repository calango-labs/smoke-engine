using Smoke.AI;
using Smoke.Assets;
using Smoke.Inventory;
using Smoke.Navigation;
using Smoke.World;
using Smoke.Characters;
using Smoke.Combat;
using System.IO.Compression;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class OptionalGameplayTests
{
    [Fact]
    public void RecoveryThresholdIsLocalToEachPool()
    {
        var early = StaminaPool.Create(100, 0.1f);
        var late = StaminaPool.Create(100, 0.5f);
        Assert.True(early.TryConsume(100, 0));
        Assert.True(late.TryConsume(100, 0));
        early.Recover(30, 1);
        late.Recover(30, 1);
        Assert.False(early.Exhausted);
        Assert.True(late.Exhausted);
    }

    [Fact]
    public void CharacterMechanicsWorkWithoutAHost()
    {
        var health = 10f;
        Assert.True(Vitality.ApplyDamage(ref health, 20));
        Assert.False(Vitality.ApplyDamage(ref health, 20));
        var dodge = new DodgeController();
        Assert.True(dodge.TryBegin(Vector2.UnitX));
        Assert.True(dodge.Step(0.01f, out var velocity));
        Assert.True(velocity.X > 0 && dodge.IsInvulnerable);
        Assert.True(SurfaceSwimming.IsSwimming(true, 1.1f, 1));
        Assert.False(SurfaceSwimming.IsSwimming(false, 1.1f, 1));
        Assert.True(VehicleExit.StandLocal(Vector3.One, VehicleExitSide.Driver).X < -0.5f);
        Assert.Equal(Vector2.Zero, AimSwaySampler.Sample(1, default, default, Vector2.One, Vector2.One));
    }

    [Fact]
    public void TerrainDecodeRequiresExactSampleCountAndLeavesStreamOpen()
    {
        using var data = new MemoryStream();
        using (var encoder = new ZstandardStream(data, CompressionMode.Compress, leaveOpen: true))
            encoder.Write([1, 0, 2, 0]);
        data.Position = 0;
        var samples = new ushort[2];
        HeightmapDecoder.Decode(data, samples);
        Assert.Equal(new ushort[] { 1, 2 }, samples);
        HeightmapDecoder.Decode(data.GetBuffer().AsSpan(0, (int)data.Length), samples);
        Assert.Equal(new ushort[] { 1, 2 }, samples);
        Assert.Throws<InvalidDataException>(() => HeightmapDecoder.Decode(data.ToArray(), new ushort[3]));
        data.Position = 0;
        Assert.Throws<InvalidDataException>(() => HeightmapDecoder.Decode(data, new ushort[1]));
        data.Position = 0;
        Assert.Throws<EndOfStreamException>(() => HeightmapDecoder.Decode(data, new ushort[3]));
    }

    [Fact]
    public void IndependentTuningDoesNotChangeDefaults()
    {
        var pool = StaminaPool.Create(consumptionScale: 2, recoveryScale: 0.5f);
        Assert.True(pool.TryConsume(10, 0));
        Assert.True(pool.Drain(5, 1, 0));
        pool.Recover(10, 1);
        Assert.Equal(75f, pool.Current);
        var dodge = new DodgeController();
        Assert.True(dodge.TryBegin(Vector2.UnitX, durationSeconds: 1, baseSpeed: 10, falloffExponent: 1));
        Assert.True(dodge.Step(0.5f, out var velocity));
        Assert.Equal(6.75f, velocity.X, 4);
        var swim = SwimmingProfile.Default with { EnterDepth = 2, MaxSpeed = 1 };
        Assert.False(swim.IsSwimming(false, 1.5f, 1));
        Assert.True(SurfaceSwimming.IsSwimming(false, 1.5f, 1));
        Assert.Equal(1, swim.HorizontalVelocity(new(10, 0)).X, 4);
        var exit = VehicleExitGeometry.Default with { SeatZ = 1 };
        Assert.Equal(1, exit.SillLocal(Vector3.One, VehicleExitSide.Driver).Z);
    }

    [Fact]
    public void OptionalMechanicsCanBeUsedIndividually()
    {
        var cycle = new FirearmCycle(3, 1, 1);
        Assert.Equal(DischargeResult.Fired, cycle.TryDischarge(0, false));
        Assert.Equal(DischargeResult.Empty, cycle.TryDischarge(0, false));
        var pool = StaminaPool.Create();
        var aim = new SteadyAimController();
        Assert.True(aim.Step(true, ref pool, 5, 1, default, default).IsSteady);
        Assert.Equal(95, pool.Current);
        var access = new ContainerAccessController();
        Assert.True(access.TryBegin(ContainerAccessProfile.BodyHolsterQuick(), 7, false));
        access.Step(1, false, false, out var completed, out var tag);
        Assert.True(completed);
        Assert.Equal(7, tag);
        var population = new RegionalPopulation(2);
        population.Add(0, 5);
        population.Move(0, 1, 2);
        Assert.Equal(3, population[0]);
        Assert.Equal(2, population[1]);
        Assert.Equal(Vector2.Zero, TerrainTraversalRules.ComputeSlopeSlideVelocity(Vector3.UnitY));
        Assert.True(StanceProfile.Crouched.SpeedMultiplier < StanceProfile.Standing.SpeedMultiplier);
    }

    [Fact]
    public void TilePayloadBudgetRejectsOverrunsBeforeLoading()
    {
        var bytes = NavMeshTileSet.Empty.ToArray();
        Assert.Equal(NavMeshTileSet.Empty.SerializedSizeBytes, bytes.Length);
        Assert.True(NavMeshTileSet.Read(bytes, bytes.Length).IsEmpty);
        Assert.Throws<InvalidDataException>(() => NavMeshTileSet.Read(bytes, bytes.Length - 1));
    }

    private sealed class TestStreamer(NavMeshWorld world, NavMeshBuildSettings settings)
        : GridNavMeshStreamer(world, settings, 4, 2, NavMeshWorld.TileWorldSize(settings), null, 1, maxResidentChunks: 2)
    {
        public List<GridChunkCoord> Captured { get; } = [];
        protected override int Priority(GridChunkCoord coord, GridChunkCoord center) => -coord.X;
        protected override bool IsNeighbourhoodSettled(GridChunkCoord coord) => true;
        protected override Func<NavMeshGeometryBuilder> CaptureGeometry(GridChunkCoord coord)
        {
            Captured.Add(coord);
            return static () => new NavMeshGeometryBuilder();
        }
    }

    [Fact]
    public void StreamingUsesBudgetAndCallerPriorityEvenWhenTheWindowMoves()
    {
        var settings = new NavMeshBuildSettings();
        var world = NavMeshWorld.CreateStreaming(Vector2.Zero, in settings, 64);
        using var streamer = new TestStreamer(world, settings);
        streamer.LoadBlocking(new(1, 0), 1);
        Assert.Equal(new GridChunkCoord(2, 0), streamer.Captured[0]);
        Assert.Equal(2, streamer.ResidentChunkCount);
        streamer.LoadBlocking(new(2, 0), 1);
        Assert.Equal(new GridChunkCoord(3, 0), streamer.Captured[2]);
        Assert.Equal(2, streamer.ResidentChunkCount);
        Assert.Equal(0, streamer.BakeFailures);
        Assert.False(streamer.IsBusy);
    }
}
