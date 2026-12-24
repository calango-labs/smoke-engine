using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Physics;

public sealed partial class PhysicsWorld
{
    internal void SetDebrisActive(PhysicsBodyId id, bool active)
    {
        var handle = RequireBody(id);
        var body = _simulation.Bodies.GetBodyReference(handle);
        SetBodyFilter(handle, active
            ? new CollisionFilter(CollisionLayer.Debris, CollisionLayer.WorldStatic)
            : new CollisionFilter(CollisionLayer.None, CollisionLayer.None));
        body.Awake = active;
    }
}

/// <summary>Pre-creates rigid bodies and wakes them only while a visual fragment owns a slot.</summary>
public sealed class PooledDebrisController : IDisposable
{
    private readonly PhysicsWorld _world;
    private readonly PhysicsBodyId[] _bodies;
    private readonly float[] _remaining;
    private int _registered;

    public PooledDebrisController(PhysicsWorld world, ReadOnlySpan<Vector3> sizes, float mass)
    {
        _world = world;
        _bodies = new PhysicsBodyId[sizes.Length];
        _remaining = new float[sizes.Length];
        try
        {
            foreach (var size in sizes)
            {
                var id = world.AddDynamicBox(size, Vector3.Zero, mass);
                _bodies[_registered++] = id;
                world.SetDebrisActive(id, false);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public bool TryLaunch(int slot, Vector3 position, Quaternion orientation, Vector3 velocity,
        Vector3 angularVelocity, float lifetimeSeconds)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(lifetimeSeconds);
        if (_remaining[slot] > 0f)
            return false;
        var body = _bodies[slot];
        _world.SetDebrisActive(body, true);
        _world.SetBodyPose(body, position, orientation);
        _world.SetBodyVelocity(body, velocity, angularVelocity);
        _remaining[slot] = lifetimeSeconds;
        return true;
    }

    public PhysicsBodyState? GetPose(int slot) =>
        _remaining[slot] > 0f ? _world.GetBodyState(_bodies[slot]) : null;

    /// <summary>Returns a smooth scale factor ramping from 1 to 0 over the final <paramref name="fadeDurationSeconds"/>.</summary>
    public float GetFadeScale(int slot, float fadeDurationSeconds = 1.5f)
    {
        var remaining = _remaining[slot];
        if (remaining <= 0f)
            return 0f;
        return remaining < fadeDurationSeconds ? Math.Clamp(remaining / fadeDurationSeconds, 0f, 1f) : 1f;
    }

    public void Step(float dt)
    {
        for (var slot = 0; slot < _registered; slot++)
        {
            if (_remaining[slot] <= 0f)
                continue;
            _remaining[slot] -= dt;
            if (_remaining[slot] <= 0f)
                Park(slot);
        }
    }

    public void Reset()
    {
        for (var slot = 0; slot < _registered; slot++)
        {
            if (_remaining[slot] > 0f)
                Park(slot);
        }
    }

    public void Retire(int slot)
    {
        if (_remaining[slot] > 0f)
            Park(slot);
    }

    private void Park(int slot)
    {
        _remaining[slot] = 0f;
        _world.SetDebrisActive(_bodies[slot], false);
    }

    public void Dispose()
    {
        while (_registered > 0)
            _world.RemoveBody(_bodies[--_registered]);
    }
}
