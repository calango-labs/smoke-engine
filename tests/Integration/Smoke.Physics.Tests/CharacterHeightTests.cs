using System.Numerics;
using Xunit;

namespace Smoke.Physics.Tests;

public sealed class CharacterHeightTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExpansionIsAtomicAndKeepsFeet(bool contacts)
    {
        using var world = new PhysicsWorld(new(0, -10, 0), workerThreadCount: 1);
        world.AddStaticBox(new(20, 1, 20), new(0, -.5f, 0));
        world.AddStaticBox(new(2, .2f, 2), new(0, 1.4f, 0));
        var settings = new CharacterControllerSettings { EnableCharacterContacts = contacts };
        using var body = new CharacterController(world, settings, new(3, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => body.TrySetHeight(2 * settings.Radius));
        Assert.True(body.TrySetHeight(1.1f));
        body.Teleport(Vector3.Zero);
        var before = body.Step(default, 1f / 60);
        Assert.False(body.TrySetHeight(settings.Height));
        Assert.Equal(before, body.State);
        Assert.Equal(1.1f, body.Height);
        body.Teleport(new(3, 0, 0));
        Assert.False(HitsHead());
        Assert.True(body.TrySetHeight(settings.Height));
        Assert.Equal(new Vector3(3, 0, 0), body.State.Position);
        Assert.Equal(contacts, HitsHead());
        body.SetContactProxyEnabled(false);
        Assert.True(body.TrySetHeight(1.1f));
        Assert.True(body.TrySetHeight(settings.Height));
        Assert.False(HitsHead());

        bool HitsHead() => world.Raycast(new(1, 1.5f, 0), Vector3.UnitX, 4, CollisionLayer.Character, out _);
    }

    [Fact]
    public void CanStandBesideATouchingWallAndInsideATrigger()
    {
        using var world = new PhysicsWorld(Vector3.Zero, workerThreadCount: 1);
        var settings = new CharacterControllerSettings();
        world.AddStaticBox(new(1, 3, 3), new(settings.Radius + .5f, 1, 0));
        world.AddStaticBoxTrigger(new(1, .2f, 1), new(0, 1.5f, 0));
        using var body = new CharacterController(world, settings, default);
        Assert.True(body.TrySetHeight(1.1f));
        Assert.True(body.TrySetHeight(settings.Height));
    }

    [Fact]
    public void RaisedHeadDetectsThinOverhangBetweenEndpoints()
    {
        using var world = new PhysicsWorld(Vector3.Zero, workerThreadCount: 1);
        using var body = new CharacterController(world, new(), default);
        world.AddStaticBox(new(2, .02f, 2), new(0, 2, 0));
        Assert.False(body.TrySetHeight(3));
        Assert.Equal(body.Settings.Height, body.Height);
    }

    [Fact]
    public void MovingSupportDoesNotTransportIdleFeet()
    {
        using var world = new PhysicsWorld(new(0, -10, 0), workerThreadCount: 1);
        var platform = world.AddDynamicBox(new(3, 1, 3), new(0, -.5f, 0), 100);
        using var body = new CharacterController(world, new(), default);
        Assert.True(body.Step(default, 1f / 60).IsGrounded);
        world.SetBodyPose(platform, new(.5f, -.5f, 0), Quaternion.Identity);
        var state = body.Step(default, 1f / 60);
        Assert.True(state.IsGrounded);
        Assert.Equal(0, state.Position.X);
        world.SetBodyPose(platform, new(4, -.5f, 0), Quaternion.Identity);
        Assert.False(body.Step(default, 1f / 60).IsGrounded);
    }
}
