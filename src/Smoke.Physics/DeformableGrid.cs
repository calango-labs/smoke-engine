using System.Numerics;

namespace Smoke.Physics;

/// <summary>A deformable sheet or rope built from distance constraints and spherical contact proxies.</summary>
public sealed class DeformableGrid : IDisposable
{
    private const float PinFrequency = 30f;
    private const float SheetReturnFrequency = 2.25f;
    private readonly PhysicsWorld _world;
    private readonly PhysicsBodyId[] _particles;
    private readonly List<PhysicsConstraintId> _constraints;
    private bool _disposed;

    /// <param name="world">Owning physics world.</param>
    /// <param name="positions">Rest positions in row-major order, starting at the pinned edge.</param>
    /// <param name="columns">Number of particles per row. A single row models a rope.</param>
    /// <param name="particleRadius">Radius of each collision proxy.</param>
    /// <param name="pinRopeEnd">Whether a rope's last particle is also pinned. A free end yields to characters.</param>
    public DeformableGrid(PhysicsWorld world, ReadOnlySpan<Vector3> positions, int columns, float particleRadius, bool pinRopeEnd = true)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentOutOfRangeException.ThrowIfLessThan(columns, 2);
        if (positions.Length < columns || positions.Length % columns != 0)
            throw new ArgumentException("Positions must fill one or more rows.", nameof(positions));

        _world = world;
        _particles = new PhysicsBodyId[positions.Length];
        _constraints = new List<PhysicsConstraintId>(positions.Length * 7);
        var isRope = positions.Length == columns;
        var blocksCharacter = isRope && pinRopeEnd;
        var filter = new CollisionFilter(blocksCharacter ? CollisionLayer.DeformableRope : CollisionLayer.Deformable,
            CollisionLayer.WorldStatic | CollisionLayer.WorldDynamic | CollisionLayer.Character);
        try
        {
            for (var i = 0; i < positions.Length; i++)
            {
                var column = i % columns;
                var row = i / columns;
                var pinned = isRope ? i == 0 || (pinRopeEnd && i == columns - 1) : row == 0;
                _particles[i] = world.AddDynamicSphere(particleRadius, positions[i], 0.08f, filter);
                if (pinned || !isRope)
                {
                    // Soft rest-pose attachments dissipate the energy of a bulk swing around the pinned edge.
                    // Distance links alone only damp motion that stretches or bends the grid.
                    var frequency = pinned ? PinFrequency : SheetReturnFrequency;
                    _constraints.Add(world.AnchorDeformableParticle(_particles[i], positions[i], frequency));
                }

                if (column > 0)
                    Connect(i, i - 1, 22f, positions);
                if (row > 0)
                {
                    Connect(i, i - columns, 22f, positions);
                    if (column > 0)
                        Connect(i, i - columns - 1, 15f, positions);
                    if (column + 1 < columns)
                        Connect(i, i - columns + 1, 15f, positions);
                }

                if (!isRope && column > 1)
                    Connect(i, i - 2, 4f, positions);
                if (row > 1)
                    Connect(i, i - 2 * columns, 4f, positions);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void CopyPositions(Span<Vector3> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (destination.Length < _particles.Length)
            throw new ArgumentException("Destination must hold every particle.", nameof(destination));
        for (var i = 0; i < _particles.Length; i++)
            destination[i] = _world.GetBodyState(_particles[i]).Position;
    }

    private void Connect(int a, int b, float frequency, ReadOnlySpan<Vector3> positions) =>
        _constraints.Add(_world.ConnectDeformableParticles(_particles[a], _particles[b],
            Vector3.Distance(positions[a], positions[b]), frequency));

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        foreach (var constraint in _constraints)
            _world.RemoveConstraint(constraint);
        foreach (var particle in _particles)
        {
            if (particle != default)
                _world.RemoveBody(particle);
        }
    }
}
