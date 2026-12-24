using Smoke.Extensions;
using Smoke.Physics;
using System.Numerics;

namespace Smoke.World;

/// <summary>Material category of a modular destructible barrier.</summary>
public enum DestructibleBarrierKind : byte
{
    WoodPlanks = 0,
    GlassPane = 1,
    ScrapSheet = 2
}

/// <summary>
/// Fixed-capacity, zero-allocation coordinator for modular breakable barriers backed by static Bepu colliders
/// and pre-allocated dynamic debris fragments via <see cref="PooledDebrisController"/>.
/// </summary>
public sealed class DestructibleBarrierController : IDisposable
{
    private const int FragmentsPerBarrier = 4;

    private struct BarrierEntry
    {
        public PhysicsStaticId StaticId;
        public Vector3 Position;
        public Quaternion Orientation;
        public DestructibleBarrierKind Kind;
        public float Health;
        public float MaxHealth;
        public int FirstFragmentSlot;
        public bool Registered;
        public bool Shattered;
    }

    private readonly PhysicsWorld _physics;
    private readonly PooledDebrisController _debris;
    private readonly BarrierEntry[] _barriers;
    private int _registeredCount;
    private bool _disposed;

    public DestructibleBarrierController(PhysicsWorld physics, int maxBarriers, Vector3 fragmentSize, float fragmentMass = 4f)
    {
        ArgumentNullException.ThrowIfNull(physics);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBarriers);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(fragmentMass);

        _physics = physics;
        _barriers = new BarrierEntry[maxBarriers];

        var totalSlots = maxBarriers * FragmentsPerBarrier;
        var sizes = new Vector3[totalSlots];
        Array.Fill(sizes, fragmentSize);
        _debris = new PooledDebrisController(physics, sizes, fragmentMass);
    }

    public int Capacity => _barriers.Length;
    public int RegisteredCount => _registeredCount;

    /// <summary>Registers a static breakable barrier collider and returns its slot index.</summary>
    public int RegisterBarrier(
        Vector3 size,
        Vector3 position,
        Quaternion orientation,
        DestructibleBarrierKind kind,
        float maxHealth,
        CollisionFilter? filter = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(maxHealth);

        if (_registeredCount >= _barriers.Length)
            throw new InvalidOperationException($"DestructibleBarrierController capacity ({_barriers.Length}) exhausted.");

        var index = _registeredCount++;
        var staticId = _physics.AddStaticBox(size, position, orientation, filter ?? CollisionFilter.DefaultStatic);
        _barriers[index] = new BarrierEntry
        {
            StaticId = staticId,
            Position = position,
            Orientation = orientation,
            Kind = kind,
            Health = maxHealth,
            MaxHealth = maxHealth,
            FirstFragmentSlot = index * FragmentsPerBarrier,
            Registered = true,
            Shattered = false
        };
        return index;
    }

    public bool IsShattered(int barrierIndex) =>
        (uint)barrierIndex < (uint)_registeredCount && _barriers[barrierIndex].Shattered;

    /// <summary>
    /// Applies damage to <paramref name="barrierIndex"/>, shattering its static collider and launching pooled fragments
    /// when health reaches zero. Allocates zero heap memory.
    /// </summary>
    public bool ApplyDamage(int barrierIndex, float damage, Vector3 impactPoint, Vector3 impactImpulse, out bool shattered)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(damage);

        shattered = false;
        if ((uint)barrierIndex >= (uint)_registeredCount)
            return false;

        ref var entry = ref _barriers[barrierIndex];
        if (!entry.Registered || entry.Shattered)
            return false;

        entry.Health = MathF.Max(0f, entry.Health - damage);
        if (entry.Health > 0f)
            return true;

        entry.Shattered = true;
        shattered = true;
        _physics.RemoveStatic(entry.StaticId);
        entry.StaticId = default;

        var baseVelocity = impactImpulse * 0.25f;
        var lifetime = entry.Kind == DestructibleBarrierKind.GlassPane ? 2.5f : 4.0f;
        for (var i = 0; i < FragmentsPerBarrier; i++)
        {
            var angle = i * (MathF.Tau / FragmentsPerBarrier);
            var scatter = new Vector3(MathF.Cos(angle) * 1.4f, 0.9f + (i & 1) * 0.6f, MathF.Sin(angle) * 1.4f);
            var spawnPos = Vector3.Lerp(entry.Position, impactPoint, 0.35f) + scatter * 0.15f;
            var angVel = new Vector3((i - 1.5f) * 2.4f, 1.8f, (1.5f - i) * 2.1f);
            _debris.TryLaunch(entry.FirstFragmentSlot + i, spawnPos, entry.Orientation, baseVelocity + scatter, angVel, lifetime);
        }

        return true;
    }

    public PhysicsBodyState? GetFragmentPose(int fragmentSlot) => _debris.GetPose(fragmentSlot);

    public float GetFragmentFadeScale(int fragmentSlot, float fadeDurationSeconds = 1.5f) =>
        _debris.GetFadeScale(fragmentSlot, fadeDurationSeconds);

    public void Step(float deltaSeconds)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaSeconds);
        _debris.Step(deltaSeconds);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        for (var i = 0; i < _registeredCount; i++)
        {
            if (_barriers[i].Registered && !_barriers[i].Shattered && _barriers[i].StaticId != default)
            {
                _physics.RemoveStatic(_barriers[i].StaticId);
                _barriers[i].StaticId = default;
            }
        }
        _debris.Dispose();
    }
}
