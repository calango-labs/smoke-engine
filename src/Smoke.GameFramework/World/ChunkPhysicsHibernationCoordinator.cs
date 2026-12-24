using Smoke.Physics;
using System.Numerics;

namespace Smoke.World;

/// <summary>
/// Unified dynamic-body hibernation tracker that freezes any registered body (vehicles, heavy cargo,
/// props) into kinematic stasis when its world chunk loses physics residency, preventing void falls.
/// </summary>
public sealed class ChunkPhysicsHibernationCoordinator(int initialCapacity = 32)
{
    private readonly List<(PhysicsBodyId Body, bool Frozen)> _tracked = new(initialCapacity);

    public int TrackedCount => _tracked.Count;

    public void Register(PhysicsBodyId body)
    {
        if (!body.IsValid)
            throw new ArgumentException("BodyId must be valid.", nameof(body));
        for (var i = 0; i < _tracked.Count; i++)
        {
            if (_tracked[i].Body == body)
                return;
        }
        _tracked.Add((body, false));
    }

    public bool Unregister(PhysicsBodyId body)
    {
        for (var i = 0; i < _tracked.Count; i++)
        {
            if (_tracked[i].Body == body)
            {
                _tracked.RemoveAt(i);
                return true;
            }
        }
        return false;
    }

    public void Update<TContext>(PhysicsWorld world, TContext context, Func<TContext, Vector3, bool> isPositionActive)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(isPositionActive);

        for (var i = 0; i < _tracked.Count; i++)
        {
            var (body, wasFrozen) = _tracked[i];
            var pose = world.GetBodyState(body);
            var shouldFreeze = !isPositionActive(context, pose.Position);
            if (shouldFreeze != wasFrozen)
            {
                world.SetDynamicBodyFrozen(body, shouldFreeze);
                _tracked[i] = (body, shouldFreeze);
            }
        }
    }

    public bool IsFrozen(PhysicsBodyId body)
    {
        for (var i = 0; i < _tracked.Count; i++)
        {
            if (_tracked[i].Body == body)
                return _tracked[i].Frozen;
        }
        return false;
    }

    public void Clear() => _tracked.Clear();
}
