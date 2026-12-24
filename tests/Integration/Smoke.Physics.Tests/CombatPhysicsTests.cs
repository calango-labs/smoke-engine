using System.Numerics;
using Xunit;

namespace Smoke.Physics.Tests;

public sealed class CombatPhysicsTests
{
    [Fact]
    public void StaticCollidersCanBeRemovedAndStaleIdsThrow()
    {
        using var world = new PhysicsWorld(new Vector3(0, -9.81f, 0));
        var wall = world.AddStaticBox(new Vector3(2, 2, 2), new Vector3(0, 1, -5));
        Assert.True(wall.IsValid);
        Assert.True(world.Raycast(new Vector3(0, 1, 0), -Vector3.UnitZ, 10f, out _));

        world.RemoveStatic(wall);
        Assert.False(world.Raycast(new Vector3(0, 1, 0), -Vector3.UnitZ, 10f, out _));
        Assert.Throws<ArgumentException>(() => world.RemoveStatic(wall));
    }

    [Fact]
    public void LayerMaskedRaycastCanHitCharacterProxyWhileDefaultRaycastExcludesIt()
    {
        using var world = new PhysicsWorld(new Vector3(0, -9.81f, 0));
        world.AddStaticBox(new Vector3(20, 1, 20), new Vector3(0, -0.5f, 0));
        var settings = new CharacterControllerSettings { EnableCharacterContacts = true };
        using var controller = new CharacterController(world, settings, new Vector3(0, 0, -4));

        Assert.False(world.Raycast(new Vector3(0, 1, 0), -Vector3.UnitZ, 10f, out _));
        Assert.True(world.Raycast(new Vector3(0, 1, 0), -Vector3.UnitZ, 10f, CollisionLayer.Character, out var hit));
        Assert.True(hit.IsCharacter);
        Assert.Same(controller, hit.Character);
        Assert.Null(hit.Body);
        Assert.InRange(hit.Distance, 3.0f, 4.0f);
    }

    [Fact]
    public void ShotRayCanIgnoreTheShooterWhileKeepingOtherCharactersAndCover()
    {
        using var world = new PhysicsWorld(Vector3.Zero);
        var settings = new CharacterControllerSettings { EnableCharacterContacts = true };
        using var shooter = new CharacterController(world, settings, new Vector3(0, 0, -1));
        using var target = new CharacterController(world, settings, new Vector3(0, 0, -4));
        var origin = new Vector3(0, 1, 0);

        Assert.True(world.Raycast(origin, -Vector3.UnitZ, 10f, CollisionLayer.All, out var hit));
        Assert.Same(shooter, hit.Character);
        Assert.True(world.Raycast(origin, -Vector3.UnitZ, 10f, CollisionLayer.All, shooter, out hit));
        Assert.Same(target, hit.Character);

        world.AddStaticBox(new Vector3(2, 2, 0.2f), new Vector3(0, 1, -3));
        Assert.True(world.Raycast(origin, -Vector3.UnitZ, 10f, CollisionLayer.All, shooter, out hit));
        Assert.False(hit.IsCharacter);
        Assert.Null(hit.Character);
        Assert.InRange(hit.Distance, 2.89f, 2.91f);
    }

    [Fact]
    public void OverlapSphereFindsDynamicShapesRespectingCollisionLayers()
    {
        using var world = new PhysicsWorld(Vector3.Zero);
        var crate = world.AddDynamicBox(Vector3.One, new Vector3(1, 0, 0), 5f);
        var ball = world.AddDynamicSphere(0.5f, new Vector3(-1, 0, 0), 2f,
            new CollisionFilter(CollisionLayer.Projectile, CollisionLayer.WorldStatic));
        var farCapsule = world.AddDynamicCapsule(0.4f, 1f, new Vector3(20, 0, 0), 3f);
        world.ApplyLinearImpulse(crate, new Vector3(0, 10, 0));
        world.Step(1f / 60f);

        Span<PhysicsBodyId> hits = stackalloc PhysicsBodyId[8];
        var dynamicCount = world.OverlapSphere(Vector3.Zero, 3f, CollisionLayer.WorldDynamic, hits);
        Assert.Equal(1, dynamicCount);
        Assert.Equal(crate, hits[0]);

        var allCount = world.OverlapSphere(Vector3.Zero, 3f, CollisionLayer.All, hits);
        Assert.Equal(2, allCount);
        Assert.Contains(crate, hits[..allCount].ToArray());
        Assert.Contains(ball, hits[..allCount].ToArray());
        Assert.DoesNotContain(farCapsule, hits[..allCount].ToArray());
    }
}
