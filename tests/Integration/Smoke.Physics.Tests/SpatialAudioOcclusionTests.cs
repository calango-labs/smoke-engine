using System.Numerics;
using Xunit;

namespace Smoke.Physics.Tests;

public sealed class SpatialAudioOcclusionTests
{
    [Fact]
    public void WallBetweenListenerAndSourceOccludesAndOpenAirDoesNot()
    {
        using var physics = new PhysicsWorld(Vector3.Zero);
        physics.AddStaticBox(new Vector3(0.2f, 2f, 2f), new Vector3(5f, 1f, 0f));
        var listener = new Vector3(0f, 1.5f, 0f);

        Assert.Equal(0.7f, SpatialAudioOcclusion.Evaluate(physics, listener, new Vector3(10f, 1.5f, 0f), 0.75f, 0.35f, 0.7f));
        Assert.Equal(0f, SpatialAudioOcclusion.Evaluate(physics, listener, new Vector3(-10f, 1.5f, 0f), 0.75f, 0.35f, 0.7f));
        Assert.Equal(0f, SpatialAudioOcclusion.Evaluate(null, listener, new Vector3(10f, 1.5f, 0f), 0.75f, 0.35f, 0.7f));
    }

    [Fact]
    public void RoofOverheadMarksListenerCoveredOnlyWithinProbe()
    {
        using var physics = new PhysicsWorld(Vector3.Zero);
        physics.AddStaticBox(new Vector3(2f, 0.2f, 2f), new Vector3(0f, 3f, 0f));

        Assert.True(SpatialAudioOcclusion.IsCovered(physics, new Vector3(0f, 1.5f, 0f), 8f));
        Assert.False(SpatialAudioOcclusion.IsCovered(physics, new Vector3(6f, 1.5f, 0f), 8f));
        Assert.False(SpatialAudioOcclusion.IsCovered(physics, new Vector3(0f, 1.5f, 0f), 1f));
        Assert.False(SpatialAudioOcclusion.IsCovered(null, Vector3.Zero, 8f));
    }

    [Fact]
    public void SampleInteriorConfinementClassifiesOpenAirSmallRoomLargeHallAndOpenings()
    {
        using var physics = new PhysicsWorld(Vector3.Zero);

        var openProbe = SpatialAudioOcclusion.SampleInteriorConfinement(physics, new Vector3(0f, 1.5f, 0f));
        Assert.False(openProbe.IsCovered);
        Assert.Equal(0, openProbe.WallHitCount);
        Assert.Equal(1f, openProbe.OpenRatio01, 3);
        Assert.Equal(0f, openProbe.Confinement01, 3);

        // Sealed small room (4x4x3 m) centered at (20, 1.5, 0)
        physics.AddStaticBox(new Vector3(4.2f, 0.2f, 4.2f), new Vector3(20f, 3.0f, 0f));
        physics.AddStaticBox(new Vector3(0.2f, 3.2f, 4.2f), new Vector3(18f, 1.5f, 0f));
        physics.AddStaticBox(new Vector3(0.2f, 3.2f, 4.2f), new Vector3(22f, 1.5f, 0f));
        physics.AddStaticBox(new Vector3(4.2f, 3.2f, 0.2f), new Vector3(20f, 1.5f, -2f));
        physics.AddStaticBox(new Vector3(4.2f, 3.2f, 0.2f), new Vector3(20f, 1.5f, 2f));

        var smallRoom = SpatialAudioOcclusion.SampleInteriorConfinement(physics, new Vector3(20f, 1.5f, 0f));
        Assert.True(smallRoom.IsCovered);
        Assert.Equal(8, smallRoom.WallHitCount);
        Assert.False(smallRoom.IsLargeConcreteHall);
        Assert.Equal(0f, smallRoom.OpenRatio01, 3);
        Assert.True(smallRoom.Confinement01 >= 0.85f);
        Assert.True(smallRoom.ReflectionPressureGain > 1.35f);

        // Room with an open +X doorway centered at (40, 1.5, 0)
        physics.AddStaticBox(new Vector3(4.2f, 0.2f, 4.2f), new Vector3(40f, 3.0f, 0f));
        physics.AddStaticBox(new Vector3(0.2f, 3.2f, 4.2f), new Vector3(38f, 1.5f, 0f));
        physics.AddStaticBox(new Vector3(4.2f, 3.2f, 0.2f), new Vector3(40f, 1.5f, -2f));
        physics.AddStaticBox(new Vector3(4.2f, 3.2f, 0.2f), new Vector3(40f, 1.5f, 2f));

        var roomWithOpening = SpatialAudioOcclusion.SampleInteriorConfinement(physics, new Vector3(40f, 1.5f, 0f));
        Assert.True(roomWithOpening.IsCovered);
        Assert.True(roomWithOpening.OpenRatio01 > 0f);
        Assert.True(roomWithOpening.OpeningLeakFactor01 > smallRoom.OpeningLeakFactor01);

        // Large high-ceiling hall (16x16x7 m) centered at (80, 1.5, 0)
        physics.AddStaticBox(new Vector3(16.4f, 0.3f, 16.4f), new Vector3(80f, 7.0f, 0f));
        physics.AddStaticBox(new Vector3(0.3f, 7.2f, 16.4f), new Vector3(72f, 3.5f, 0f));
        physics.AddStaticBox(new Vector3(0.3f, 7.2f, 16.4f), new Vector3(88f, 3.5f, 0f));
        physics.AddStaticBox(new Vector3(16.4f, 7.2f, 0.3f), new Vector3(80f, 3.5f, -8f));
        physics.AddStaticBox(new Vector3(16.4f, 7.2f, 0.3f), new Vector3(80f, 3.5f, 8f));

        var hall = SpatialAudioOcclusion.SampleInteriorConfinement(physics, new Vector3(80f, 1.5f, 0f));
        Assert.True(hall.IsCovered);
        Assert.True(hall.CeilingDistanceMeters >= 4.2f);
        Assert.True(hall.IsLargeConcreteHall);
    }

    [Fact]
    public void EvaluateWithOpeningsReducesOcclusionWhenDoorwayIsAdjacentToWall()
    {
        using var physics = new PhysicsWorld(Vector3.Zero);
        // Sealed wall at X = 5 spanning Z = [-4, +4]
        physics.AddStaticBox(new Vector3(0.2f, 3f, 8f), new Vector3(5f, 1.5f, 0f));

        var listener = new Vector3(0f, 1.5f, 0f);
        var source = new Vector3(10f, 1.5f, 0f);
        var sealedOcclusion = SpatialAudioOcclusion.EvaluateWithOpenings(physics, listener, source, 0.75f, 0.35f, 0.72f);
        Assert.Equal(0.72f, sealedOcclusion, 3);

        // Wall at X = 25 with an adjacent doorway at Z = [0.6, 2.2]
        physics.AddStaticBox(new Vector3(0.2f, 3f, 4.6f), new Vector3(25f, 1.5f, -1.7f));
        physics.AddStaticBox(new Vector3(0.2f, 3f, 2.0f), new Vector3(25f, 1.5f, 3.2f));

        var doorwayListener = new Vector3(20f, 1.5f, 0f);
        var doorwaySource = new Vector3(30f, 1.5f, 0f);
        var doorwayOcclusion = SpatialAudioOcclusion.EvaluateWithOpenings(physics, doorwayListener, doorwaySource, 0.75f, 0.35f, 0.72f);
        Assert.True(doorwayOcclusion > 0f && doorwayOcclusion < sealedOcclusion * 0.6f,
            $"Expected doorway leak occlusion below sealed wall, got doorway={doorwayOcclusion}, sealed={sealedOcclusion}.");
    }
}
