using BepuPhysics;
using BepuPhysics.Collidables;
using BepuPhysics.CollisionDetection;
using BepuPhysics.Trees;
using BepuUtilities;
using BepuUtilities.Memory;
using Smoke.Core;
using Smoke.Extensions;
using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Smoke.Physics;

/// <summary>Specification for batch-adding a stationary box collider to <see cref="PhysicsWorld"/>.</summary>
public readonly record struct StaticBoxSpec(
    Vector3 Size,
    Vector3 Position,
    Quaternion Orientation,
    CollisionFilter? Filter = null);

/// <summary>Owns a Bepu simulation and its memory. Access it from one thread and advance it with fixed time steps.</summary>
public sealed unsafe partial class PhysicsWorld : IPhysicsReadView, IFilteredRaycastSource, ISphereSweepSource, IDisposable
{
    /// <summary>The default number of solver velocity iterations per substep.</summary>
    public const int DefaultVelocityIterationCount = 2;
    /// <summary>The default number of solver substeps per step.</summary>
    public const int DefaultSubstepCount = 2;
    private const int MaxTriggerEventsPerStep = 256;

    private static long s_bodyGeneration;
    private static long s_staticGeneration;
    private static long s_shapeGeneration;

    // Each retired articulated rig returns multiple constraint, body and contact buffers in one tick.
    private readonly BufferPool _pool = new(expectedPooledResourceCount: 256);
    private readonly PhysicsJobThreadDispatcher _threadDispatcher;
    private readonly Simulation _simulation;
    private readonly Dictionary<BodyHandle, PhysicsBodyId> _bodyIds = new();
    private Dictionary<BodyHandle, BodyInertia>? _frozenDynamicInertias;
    private readonly Dictionary<StaticHandle, StaticRecord> _statics = new();
    private Dictionary<uint, SharedShapeRecord>? _sharedShapes;
    private CollisionFilter[] _bodyFilters = new CollisionFilter[32];
    private bool[] _hasBodyFilter = new bool[32];
    private CollisionFilter[] _staticFilters = new CollisionFilter[64];
    private bool[] _hasStaticFilter = new bool[64];
    private int _vehicleBodyCount;
    private int _triggerColliderCount;
    private int _taggedStaticCount;
    private readonly List<PhysicsBodyId> _overlapScratch = [];
    private TriggerOverlapEvent[] _triggerEvents = [];
    private int _triggerEventCount;
    private PreviousBodyOverlap[] _previousBodyOverlaps = [];
    private int _previousBodyOverlapCount;
    private readonly Action<int> _parallelRaycastWorker;
    private RawRayHit[] _rayBatchScratch = [];
    private RayInput* _parallelRaysPtr;
    private RawRayHit* _parallelHitsPtr;
    private int _parallelRayCount;
    private const int RayBlockSize = 256;
    private int _nextRayBlock;
    private bool _disposed;

    /// <summary>The default worker count for this machine: two fewer than its logical processors, and at least one.</summary>
    public static int RecommendedWorkerThreadCount => JobCoordinator.RecommendedWorkerCount;

    /// <summary>Creates an empty world. Dispose it to release its memory.</summary>
    /// <param name="gravity">Acceleration in meters per second squared, usually negative on Y.</param>
    /// <param name="velocityIterationCount">Solver velocity iterations per substep. Higher values cost more and stiffen contacts.</param>
    /// <param name="substepCount">Solver substeps per step. Higher values cost more and stabilize stacks and constraints.</param>
    /// <param name="workerThreadCount">Simulation threads, including the caller. Uses <see cref="RecommendedWorkerThreadCount"/> when omitted.</param>
    /// <param name="deterministic">Whether the solver uses its deterministic mode, at some cost.</param>
    /// <param name="jobCoordinator">A shared thread pool. It overrides <paramref name="workerThreadCount"/> and stays owned by the caller.</param>
    public PhysicsWorld(
        Vector3 gravity,
        int velocityIterationCount = DefaultVelocityIterationCount,
        int substepCount = DefaultSubstepCount,
        int? workerThreadCount = null,
        bool deterministic = true,
        JobCoordinator? jobCoordinator = null)
    {
        ValidateFinite(gravity, nameof(gravity));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(velocityIterationCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(substepCount);
        var resolvedWorkers = jobCoordinator?.WorkerCount ?? workerThreadCount ?? RecommendedWorkerThreadCount;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(resolvedWorkers);

        Gravity = gravity;
        VelocityIterationCount = velocityIterationCount;
        SubstepCount = substepCount;
        JobCoordinator = jobCoordinator ?? new JobCoordinator(resolvedWorkers);
        _parallelRaycastWorker = ExecuteParallelRaycastWorker;

        try
        {
            _threadDispatcher = new PhysicsJobThreadDispatcher(JobCoordinator, ownsCoordinator: jobCoordinator is null);
            _simulation = Simulation.Create(
                _pool,
                new ContactCallbacks(this),
                new GravityCallbacks(gravity),
                new SolveDescription(velocityIterationCount, substepCount));
            _simulation.Deterministic = deterministic;

            // BufferPool's expected resource count reserves slot IDs, not the block pointer arrays.
            // Reserve the observed high water marks for 8 KiB and 32 KiB buffers used by
            // contact type batches and sleeping islands, before the first simulation tick.
            _pool.EnsureCapacityForPower(1024 * 1024, 13);
            _pool.EnsureCapacityForPower(512 * 1024, 15);
        }
        catch
        {
            _simulation?.Dispose();
            _threadDispatcher?.Dispose();
            _pool.Clear();
            throw;
        }
    }

    /// <summary>The constant acceleration applied to dynamic bodies and character controllers.</summary>
    public Vector3 Gravity { get; }

    /// <summary>The number of solver velocity iterations per substep.</summary>
    public int VelocityIterationCount { get; }
    /// <summary>The number of solver substeps per step.</summary>
    public int SubstepCount { get; }
    /// <summary>The number of simulation threads, including the caller.</summary>
    public int WorkerThreadCount => _threadDispatcher.ThreadCount;
    /// <summary>The thread pool that runs simulation work.</summary>
    public JobCoordinator JobCoordinator { get; }
    /// <summary>Whether the solver uses its deterministic mode.</summary>
    public bool Deterministic => _simulation.Deterministic;
    /// <summary>The number of registered shared shapes that have not been released.</summary>
    public int SharedShapeCount => _sharedShapes?.Count ?? 0;

    /// <summary>Registers a reusable box shape in the BepuPhysics narrow-phase shape cache.</summary>
    public PhysicsShapeId RegisterSharedBoxShape(Vector3 size)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var box = CreateBox(size, Vector3.Zero);
        var typedIndex = _simulation.Shapes.Add(box);
        return RegisterSharedShape(typedIndex);
    }

    /// <summary>Registers a reusable upright capsule shape in the BepuPhysics narrow-phase shape cache.</summary>
    public PhysicsShapeId RegisterSharedCapsuleShape(float radius, float cylinderLength)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(radius);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(cylinderLength);

        var typedIndex = _simulation.Shapes.Add(new Capsule(radius, cylinderLength));
        return RegisterSharedShape(typedIndex);
    }

    /// <summary>Releases a previously registered shared shape after all referencing static colliders are removed.</summary>
    public void ReleaseSharedShape(PhysicsShapeId shapeId)
    {
        var record = RequireSharedShape(shapeId);
        if (record.ReferenceCount > 0)
            throw new InvalidOperationException($"Shared shape is still referenced by {record.ReferenceCount} static collider(s).");

        _sharedShapes?.Remove(shapeId.TypedIndex.Packed);
        _simulation.Shapes.RemoveAndDispose(shapeId.TypedIndex, _pool);
    }

    /// <summary>Adds a stationary box given its full dimensions and world-space center.</summary>
    public PhysicsStaticId AddStaticBox(Vector3 size, Vector3 position) =>
        AddStaticBox(size, position, Quaternion.Identity, null);

    /// <summary>Adds an oriented box given its full dimensions, world-space center and orientation.</summary>
    /// <remarks>A rotated box can represent a ramp: its rotated top face is the walking surface.</remarks>
    public PhysicsStaticId AddStaticBox(Vector3 size, Vector3 position, Quaternion orientation, CollisionFilter? filter = null) =>
        AddStaticBoxCore(size, position, orientation, filter ?? CollisionFilter.DefaultStatic, TriggerZoneKind.Generic, 0);

    /// <summary>
    /// Batch-adds stationary box colliders, pre-reserving internal capacity once to avoid incremental reallocations
    /// during chunk streaming.
    /// </summary>
    public void AddStaticBoxes(ReadOnlySpan<StaticBoxSpec> specs, Span<PhysicsStaticId> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (destination.Length < specs.Length)
            throw new ArgumentException("Destination span must be at least as long as specs.", nameof(destination));
        if (specs.IsEmpty)
            return;

        _statics.EnsureCapacity(_statics.Count + specs.Length);
        EnsureStaticFilterCapacity(_statics.Count + specs.Length);

        for (var i = 0; i < specs.Length; i++)
        {
            ref readonly var spec = ref specs[i];
            destination[i] = AddStaticBoxCore(
                spec.Size,
                spec.Position,
                spec.Orientation,
                spec.Filter ?? CollisionFilter.DefaultStatic,
                TriggerZoneKind.Generic,
                0);
        }
    }

    /// <summary>Removes a batch of previously added static colliders and releases owned (non-shared) shape buffers.</summary>
    public void RemoveStatics(ReadOnlySpan<PhysicsStaticId> staticIds)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        for (var i = 0; i < staticIds.Length; i++)
            RemoveStatic(staticIds[i]);
    }

    /// <summary>Adds a non-blocking volumetric box trigger registered with <see cref="CollisionLayer.Trigger"/>.</summary>
    public PhysicsStaticId AddStaticBoxTrigger(
        Vector3 size,
        Vector3 position,
        TriggerZoneKind zoneKind = TriggerZoneKind.Generic,
        uint userTag = 0) =>
        AddStaticBoxCore(size, position, Quaternion.Identity, CollisionFilter.DefaultTrigger, zoneKind, userTag);

    /// <summary>Adds an oriented non-blocking volumetric box trigger registered with <see cref="CollisionLayer.Trigger"/>.</summary>
    public PhysicsStaticId AddStaticBoxTrigger(
        Vector3 size,
        Vector3 position,
        Quaternion orientation,
        TriggerZoneKind zoneKind = TriggerZoneKind.Generic,
        uint userTag = 0) =>
        AddStaticBoxCore(size, position, orientation, CollisionFilter.DefaultTrigger, zoneKind, userTag);

    /// <summary>Adds a stationary collider reusing a registered <see cref="PhysicsShapeId"/>.</summary>
    public PhysicsStaticId AddStaticShape(PhysicsShapeId shapeId, Vector3 position) =>
        AddStaticShape(shapeId, position, Quaternion.Identity, null);

    /// <summary>Adds an oriented stationary collider reusing a registered <see cref="PhysicsShapeId"/>.</summary>
    public PhysicsStaticId AddStaticShape(PhysicsShapeId shapeId, Vector3 position, Quaternion orientation, CollisionFilter? filter = null) =>
        AddStaticShapeCore(shapeId, position, orientation, filter ?? CollisionFilter.DefaultStatic, TriggerZoneKind.Generic, 0);

    /// <summary>Adds a non-blocking volumetric trigger reusing a registered <see cref="PhysicsShapeId"/>.</summary>
    public PhysicsStaticId AddStaticShapeTrigger(
        PhysicsShapeId shapeId,
        Vector3 position,
        TriggerZoneKind zoneKind = TriggerZoneKind.Generic,
        uint userTag = 0) =>
        AddStaticShapeCore(shapeId, position, Quaternion.Identity, CollisionFilter.DefaultTrigger, zoneKind, userTag);

    /// <summary>Adds an oriented non-blocking volumetric trigger reusing a registered <see cref="PhysicsShapeId"/>.</summary>
    public PhysicsStaticId AddStaticShapeTrigger(
        PhysicsShapeId shapeId,
        Vector3 position,
        Quaternion orientation,
        TriggerZoneKind zoneKind = TriggerZoneKind.Generic,
        uint userTag = 0) =>
        AddStaticShapeCore(shapeId, position, orientation, CollisionFilter.DefaultTrigger, zoneKind, userTag);

    /// <summary>Adds a stationary sphere collider.</summary>
    public PhysicsStaticId AddStaticSphere(float radius, Vector3 position, CollisionFilter? filter = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateFinite(position, nameof(position));
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(radius);
        var shape = _simulation.Shapes.Add(new Sphere(radius));
        var handle = _simulation.Statics.Add(new StaticDescription(new RigidPose(position, Quaternion.Identity), shape));
        return RegisterStatic(handle, filter ?? CollisionFilter.DefaultStatic, usesSharedShape: false, TriggerZoneKind.Generic, 0);
    }

    /// <summary>Adds a static terrain chunk mesh built directly from a 16-bit heightmap slice.</summary>
    public PhysicsStaticId AddStaticHeightmapChunk(
        in WorldHeightmapDescriptor descriptor,
        int chunkX,
        int chunkZ,
        ReadOnlySpan<ushort> heightSamples,
        int sampleStep = 1,
        CollisionFilter? filter = null,
        Vector3 origin = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleStep);
        if (heightSamples.Length < descriptor.TotalSampleCount)
            throw new ArgumentException($"Expected at least {descriptor.TotalSampleCount} height samples.", nameof(heightSamples));

        var slice = descriptor.GetChunkSampleSlice(chunkX, chunkZ);
        var maxSampleX = slice.StartX + slice.SampleCountX - 1;
        var maxSampleZ = slice.StartZ + slice.SampleCountZ - 1;
        var cellsX = (slice.SampleCountX - 1 + sampleStep - 1) / sampleStep;
        var cellsZ = (slice.SampleCountZ - 1 + sampleStep - 1) / sampleStep;
        var triangleCount = cellsX * cellsZ * 2;

        _pool.Take<Triangle>(triangleCount, out var triangles);
        var triIndex = 0;

        for (var cellZ = 0; cellZ < cellsZ; cellZ++)
        {
            var z0 = slice.StartZ + cellZ * sampleStep;
            var z1 = Math.Min(z0 + sampleStep, maxSampleZ);

            for (var cellX = 0; cellX < cellsX; cellX++)
            {
                var x0 = slice.StartX + cellX * sampleStep;
                var x1 = Math.Min(x0 + sampleStep, maxSampleX);

                var p00 = descriptor.GetSampleWorldPosition(x0, z0, heightSamples[descriptor.GetSampleIndex(x0, z0)]);
                var p10 = descriptor.GetSampleWorldPosition(x1, z0, heightSamples[descriptor.GetSampleIndex(x1, z0)]);
                var p01 = descriptor.GetSampleWorldPosition(x0, z1, heightSamples[descriptor.GetSampleIndex(x0, z1)]);
                var p11 = descriptor.GetSampleWorldPosition(x1, z1, heightSamples[descriptor.GetSampleIndex(x1, z1)]);

                // Clockwise winding viewed from +Y produces upward BepuPhysics Triangle normals (ac x ab).
                triangles[triIndex++] = new Triangle(p00, p11, p01);
                triangles[triIndex++] = new Triangle(p00, p10, p11);
            }
        }

        var terrainMesh = new Mesh(triangles, Vector3.One, _pool);
        var shape = _simulation.Shapes.Add(terrainMesh);
        var handle = _simulation.Statics.Add(new StaticDescription(new RigidPose(origin, Quaternion.Identity), shape));
        return RegisterStatic(handle, filter ?? CollisionFilter.DefaultStatic, usesSharedShape: false, TriggerZoneKind.Generic, 0);
    }

    /// <summary>Removes a previously added static collider and releases owned (non-shared) shape buffers.</summary>
    public void RemoveStatic(PhysicsStaticId staticId)
    {
        var handle = RequireStatic(staticId, out var record);
        var reference = _simulation.Statics.GetStaticReference(handle);
        var shape = reference.Shape;
        RemoveStaticFilter(handle);
        _simulation.Statics.Remove(handle);
        _statics.Remove(handle);
        if (record.UserTag != 0)
            _taggedStaticCount--;

        if (record.UsesSharedShape)
        {
            if (_sharedShapes is not null && _sharedShapes.TryGetValue(shape.Packed, out var shared))
                shared.ReferenceCount = Math.Max(0, shared.ReferenceCount - 1);
        }
        else
        {
            _simulation.Shapes.RemoveAndDispose(shape, _pool);
        }
    }

    /// <summary>Adds a box at rest given its full dimensions, world-space center and mass.</summary>
    /// <remarks><c>continuousCollision</c> is described in <see cref="AddDynamicSphere"/>.</remarks>
    public PhysicsBodyId AddDynamicBox(Vector3 size, Vector3 position, float mass, CollisionFilter? filter = null,
        bool continuousCollision = false) =>
        AddDynamicBox(size, position, Quaternion.Identity, mass, filter, continuousCollision);

    /// <summary>Adds an oriented box at rest given its full dimensions, world-space center, orientation and mass.</summary>
    /// <remarks><c>continuousCollision</c> is described in <see cref="AddDynamicSphere"/>.</remarks>
    public PhysicsBodyId AddDynamicBox(
        Vector3 size,
        Vector3 position,
        Quaternion orientation,
        float mass,
        CollisionFilter? filter = null,
        bool continuousCollision = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var box = CreateBox(size, position);
        var unitOrientation = ValidateUnitQuaternion(orientation, nameof(orientation));
        ValidateMass(mass);
        var inertia = box.ComputeInertia(mass);
        ValidateInertia(inertia, nameof(size));

        var shape = _simulation.Shapes.Add(box);
        var description = BodyDescription.CreateDynamic(new RigidPose(position, unitOrientation), inertia,
            CreateDynamicCollidable(shape, continuousCollision), new BodyActivityDescription(0.01f));
        return RegisterDynamicBody(_simulation.Bodies.Add(description), filter ?? CollisionFilter.DefaultDynamic);
    }

    /// <summary>Adds an oriented kinematic box at rest given its full dimensions, world-space center and orientation.</summary>
    /// <remarks>
    /// Contacts and gravity never move the body. Move it with <see cref="DriveKinematicBody"/>, for example as a
    /// platform, lift or door. <paramref name="filter"/> defaults to <see cref="CollisionFilter.DefaultDynamic"/>,
    /// because queries limited to <see cref="CollisionLayer.WorldStatic"/> expect geometry that stays in place.
    /// </remarks>
    public PhysicsBodyId AddKinematicBox(
        Vector3 size,
        Vector3 position,
        Quaternion orientation,
        CollisionFilter? filter = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var box = CreateBox(size, position);
        var unitOrientation = ValidateUnitQuaternion(orientation, nameof(orientation));

        // Bepu may put a body below its sleep threshold to sleep before integrating a newly driven velocity, which
        // would stall slow platforms. This threshold lets only a body that is effectively at rest sleep.
        var shape = _simulation.Shapes.Add(box);
        var description = BodyDescription.CreateKinematic(new RigidPose(position, unitOrientation),
            new CollidableDescription(shape), new BodyActivityDescription(1e-10f));
        return RegisterDynamicBody(_simulation.Bodies.Add(description), filter ?? CollisionFilter.DefaultDynamic);
    }

    /// <summary>Adds a dynamic multi-box compound body (e.g. tiered vehicle chassis + cab) with shifted inertia.</summary>
    /// <remarks><c>continuousCollision</c> is described in <see cref="AddDynamicSphere"/>.</remarks>
    public PhysicsBodyId AddDynamicCompoundBox(
        ReadOnlySpan<(Vector3 Size, Vector3 LocalOffset, float Mass)> parts,
        Vector3 position,
        Quaternion orientation,
        CollisionFilter? filter = null,
        bool continuousCollision = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (parts.IsEmpty)
            throw new ArgumentException("Compound body requires at least one box part.", nameof(parts));
        ValidateFinite(position, nameof(position));
        var unitOrientation = ValidateUnitQuaternion(orientation, nameof(orientation));

        using var builder = new CompoundBuilder(_pool, _simulation.Shapes, parts.Length);
        for (var i = 0; i < parts.Length; i++)
        {
            var (size, localOffset, mass) = parts[i];
            var box = CreateBox(size, position);
            ValidateFinite(localOffset, nameof(parts));
            ValidateMass(mass);
            builder.Add(box, new RigidPose(localOffset), mass);
        }

        builder.BuildDynamicCompound(out var children, out var inertia, out _);
        ValidateInertia(inertia, nameof(parts));
        var shape = _simulation.Shapes.Add(new Compound(children));
        var description = BodyDescription.CreateDynamic(new RigidPose(position, unitOrientation), inertia,
            CreateDynamicCollidable(shape, continuousCollision), new BodyActivityDescription(0.01f));
        return RegisterDynamicBody(_simulation.Bodies.Add(description), filter ?? CollisionFilter.DefaultDynamic);
    }

    /// <summary>Adds a dynamic sphere at rest.</summary>
    /// <remarks>
    /// Set <c>continuousCollision</c> for small or fast bodies that must not cross thin geometry within one step. It
    /// costs extra only near other colliders and during fast impacts. It does not cover a body moved by
    /// <see cref="SetBodyPose"/>, a second surface hit within the same step, or the swing of a long or compound body
    /// that hits at an angle. Against a static mesh, keep the displacement per step below about 7 meters.
    /// </remarks>
    public PhysicsBodyId AddDynamicSphere(float radius, Vector3 position, float mass, CollisionFilter? filter = null,
        bool continuousCollision = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateFinite(position, nameof(position));
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(radius);
        ValidateMass(mass);
        var sphere = new Sphere(radius);
        var inertia = sphere.ComputeInertia(mass);
        ValidateInertia(inertia, nameof(radius));

        var shape = _simulation.Shapes.Add(sphere);
        var description = BodyDescription.CreateDynamic(new RigidPose(position, Quaternion.Identity), inertia,
            CreateDynamicCollidable(shape, continuousCollision), new BodyActivityDescription(0.01f));
        return RegisterDynamicBody(_simulation.Bodies.Add(description), filter ?? CollisionFilter.DefaultDynamic);
    }

    /// <summary>Adds a dynamic upright capsule at rest.</summary>
    /// <remarks><c>continuousCollision</c> is described in <see cref="AddDynamicSphere"/>.</remarks>
    public PhysicsBodyId AddDynamicCapsule(float radius, float cylinderLength, Vector3 position, float mass,
        CollisionFilter? filter = null, bool continuousCollision = false) =>
        AddDynamicCapsule(radius, cylinderLength, position, Quaternion.Identity, mass, filter, continuousCollision);

    /// <summary>Adds an oriented dynamic capsule at rest.</summary>
    /// <remarks><c>continuousCollision</c> is described in <see cref="AddDynamicSphere"/>.</remarks>
    public PhysicsBodyId AddDynamicCapsule(
        float radius,
        float cylinderLength,
        Vector3 position,
        Quaternion orientation,
        float mass,
        CollisionFilter? filter = null,
        bool continuousCollision = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateFinite(position, nameof(position));
        var unitOrientation = ValidateUnitQuaternion(orientation, nameof(orientation));
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(radius);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(cylinderLength);
        ValidateMass(mass);
        var capsule = new Capsule(radius, cylinderLength);
        var inertia = capsule.ComputeInertia(mass);
        ValidateInertia(inertia, nameof(radius));

        var shape = _simulation.Shapes.Add(capsule);
        var description = BodyDescription.CreateDynamic(new RigidPose(position, unitOrientation), inertia,
            CreateDynamicCollidable(shape, continuousCollision), new BodyActivityDescription(0.01f));
        return RegisterDynamicBody(_simulation.Bodies.Add(description), filter ?? CollisionFilter.DefaultDynamic);
    }

    /// <summary>Adds a capsule with a box that moves along. The body keeps the center and inertia of the capsule.</summary>
    internal PhysicsBodyId AddDynamicCapsuleWithBox(float radius, float cylinderLength, Vector3 boxSize, Vector3 boxOffset,
        Vector3 position, Quaternion orientation, float mass, CollisionFilter filter)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateFinite(position, nameof(position));
        var unitOrientation = ValidateUnitQuaternion(orientation, nameof(orientation));
        var capsule = new Capsule(radius, cylinderLength);
        _pool.Take<CompoundChild>(2, out var children);
        children[0] = new CompoundChild(RigidPose.Identity, _simulation.Shapes.Add(capsule));
        children[1] = new CompoundChild(new RigidPose(boxOffset), _simulation.Shapes.Add(new Box(boxSize.X, boxSize.Y, boxSize.Z)));
        var shape = _simulation.Shapes.Add(new Compound(children));
        var description = BodyDescription.CreateDynamic(new RigidPose(position, unitOrientation), capsule.ComputeInertia(mass),
            CreateDynamicCollidable(shape, false), new BodyActivityDescription(0.01f));
        return RegisterDynamicBody(_simulation.Bodies.Add(description), filter);
    }

    /// <summary>Returns the current pose and velocity of a body. Throws if the body was removed.</summary>
    public PhysicsBodyState GetBodyState(PhysicsBodyId body)
    {
        var reference = _simulation.Bodies.GetBodyReference(RequireBody(body));
        return new PhysicsBodyState(reference.Pose.Position, reference.Pose.Orientation,
            reference.Velocity.Linear, reference.Velocity.Angular);
    }

    internal void ReserveArticulatedBodies(int bodies, int constraints)
    {
        _bodyIds.EnsureCapacity(_bodyIds.Count + bodies);
        EnsureBodyFilterCapacity(_bodyIds.Count + bodies);
        if (constraints > 0)
            (_constraints ??= new Dictionary<ConstraintHandle, PhysicsConstraintId>()).EnsureCapacity((_constraints?.Count ?? 0) + constraints);
    }

    /// <summary>Returns whether the specified body handle is currently live in this world.</summary>
    public bool IsBodyValid(PhysicsBodyId body) =>
        !_disposed && body.IsValid && _bodyIds.TryGetValue(new BodyHandle(body.Handle), out var current) && current == body;

    /// <summary>Returns whether the specified body is currently kinematic.</summary>
    public bool IsBodyKinematic(PhysicsBodyId body) =>
        _simulation.Bodies.GetBodyReference(RequireBody(body)).Kinematic;

    /// <summary>Returns whether the specified body is currently awake in the simulation.</summary>
    public bool IsBodyAwake(PhysicsBodyId body) =>
        _simulation.Bodies.GetBodyReference(RequireBody(body)).Awake;

    /// <summary>Returns the mass in kilograms of a dynamic body, or <see cref="float.PositiveInfinity"/> if kinematic.</summary>
    public float GetBodyMass(PhysicsBodyId body)
    {
        var invMass = _simulation.Bodies.GetBodyReference(RequireBody(body)).LocalInertia.InverseMass;
        return invMass > 0f ? 1f / invMass : float.PositiveInfinity;
    }

    /// <summary>Wakes a dynamic body if it is sleeping.</summary>
    public void WakeBody(PhysicsBodyId body)
    {
        var reference = _simulation.Bodies.GetBodyReference(RequireBody(body));
        reference.Awake = true;
    }

    /// <summary>Zeroes velocity and puts a dynamic body to sleep without changing its pose or inertia.</summary>
    public void PutBodyToSleep(PhysicsBodyId body)
    {
        var reference = _simulation.Bodies.GetBodyReference(RequireBody(body));
        if (reference.Kinematic)
            return;
        reference.Velocity.Linear = Vector3.Zero;
        reference.Velocity.Angular = Vector3.Zero;
        reference.Awake = false;
    }

    /// <summary>
    /// Freezes a dynamic body into a kinematic body with zero velocity (e.g. when its terrain chunk unloads)
    /// or restores its dynamic inertia when physics residency returns.
    /// </summary>
    public void SetDynamicBodyFrozen(PhysicsBodyId body, bool frozen)
    {
        var handle = RequireBody(body);
        var reference = _simulation.Bodies.GetBodyReference(handle);
        if (frozen)
        {
            if ((_frozenDynamicInertias is null || !_frozenDynamicInertias.ContainsKey(handle)) && !reference.Kinematic)
            {
                (_frozenDynamicInertias ??= new Dictionary<BodyHandle, BodyInertia>())[handle] = reference.LocalInertia;
                reference.Velocity.Linear = Vector3.Zero;
                reference.Velocity.Angular = Vector3.Zero;
                reference.BecomeKinematic();
            }
            return;
        }

        if (_frozenDynamicInertias is not null && _frozenDynamicInertias.Remove(handle, out var inertia))
        {
            reference.SetLocalInertia(inertia);
            reference.Awake = true;
        }
    }

    /// <summary>
    /// Switches a body between dynamic and kinematic mode without removing it from the simulation.
    /// Restores the body's saved dynamic inertia when returning to dynamic mode.
    /// </summary>
    internal void SetBodyKinematic(PhysicsBodyId body, bool kinematic, bool preserveVelocity = true)
    {
        var handle = RequireBody(body);
        var reference = _simulation.Bodies.GetBodyReference(handle);
        if (kinematic)
        {
            if (!reference.Kinematic)
            {
                (_frozenDynamicInertias ??= new Dictionary<BodyHandle, BodyInertia>())[handle] = reference.LocalInertia;
                if (!preserveVelocity)
                {
                    reference.Velocity.Linear = Vector3.Zero;
                    reference.Velocity.Angular = Vector3.Zero;
                }
                reference.BecomeKinematic();
            }
            else if (!preserveVelocity)
            {
                reference.Velocity.Linear = Vector3.Zero;
                reference.Velocity.Angular = Vector3.Zero;
            }
            return;
        }

        if (reference.Kinematic && _frozenDynamicInertias is not null && _frozenDynamicInertias.Remove(handle, out var inertia))
        {
            reference.SetLocalInertia(inertia);
            if (!preserveVelocity)
            {
                reference.Velocity.Linear = Vector3.Zero;
                reference.Velocity.Angular = Vector3.Zero;
            }
            reference.Awake = true;
        }
    }

    /// <summary>
    /// Sets a kinematic body's linear and angular velocities so the next fixed step of <paramref name="deltaSeconds"/>
    /// integrates it cleanly onto <paramref name="targetPosition"/> and <paramref name="targetOrientation"/> while
    /// preserving solver velocity coupling with connected dynamic bodies.
    /// </summary>
    public void DriveKinematicBody(PhysicsBodyId body, Vector3 targetPosition, Quaternion targetOrientation, float deltaSeconds)
    {
        ValidateFinite(targetPosition, nameof(targetPosition));
        var unitTarget = ValidateUnitQuaternion(targetOrientation, nameof(targetOrientation));
        if (!float.IsFinite(deltaSeconds) || deltaSeconds <= 0f || !float.IsFinite(1f / deltaSeconds))
            throw new ArgumentOutOfRangeException(nameof(deltaSeconds), "Delta time must be finite and positive.");

        var reference = _simulation.Bodies.GetBodyReference(RequireBody(body));
        if (!reference.Kinematic)
            throw new InvalidOperationException("DriveKinematicBody requires a kinematic body.");

        var invDt = 1f / deltaSeconds;
        var linearVelocity = (targetPosition - reference.Pose.Position) * invDt;
        var currentOrientation = Quaternion.Normalize(reference.Pose.Orientation);
        var deltaRotation = unitTarget * Quaternion.Conjugate(currentOrientation);
        var angularVelocity = QuaternionToRotationVector(deltaRotation) * invDt;

        reference.Awake = true;
        reference.Velocity.Linear = linearVelocity;
        reference.Velocity.Angular = angularVelocity;
    }

    private static Vector3 QuaternionToRotationVector(Quaternion q)
    {
        q = Quaternion.Normalize(q);
        if (q.W < 0f)
            q = new Quaternion(-q.X, -q.Y, -q.Z, -q.W);
        var imaginary = new Vector3(q.X, q.Y, q.Z);
        var sinHalf = imaginary.Length();
        if (sinHalf <= 1e-6f)
            return imaginary * 2f;
        var angle = 2f * MathF.Atan2(sinHalf, Math.Clamp(q.W, -1f, 1f));
        return imaginary * (angle / sinHalf);
    }

    /// <summary>Repositions a dynamic body and optionally clears its linear and angular velocities.</summary>
    public void SetBodyPose(PhysicsBodyId body, Vector3 position, Quaternion orientation, bool resetVelocity = false)
    {
        ValidateFinite(position, nameof(position));
        var unitOrientation = ValidateUnitQuaternion(orientation, nameof(orientation));
        var reference = _simulation.Bodies.GetBodyReference(RequireBody(body));
        reference.Awake = true;
        reference.Pose.Position = position;
        reference.Pose.Orientation = unitOrientation;
        if (resetVelocity)
        {
            reference.Velocity.Linear = Vector3.Zero;
            reference.Velocity.Angular = Vector3.Zero;
        }
        reference.UpdateBounds();
    }

    /// <summary>Wakes a dynamic body and applies a linear impulse through its center of mass.</summary>
    public void ApplyLinearImpulse(PhysicsBodyId body, Vector3 impulse)
    {
        ValidateFinite(impulse, nameof(impulse));
        var reference = _simulation.Bodies.GetBodyReference(RequireBody(body));
        reference.Awake = true;
        reference.ApplyLinearImpulse(impulse);
    }

    /// <summary>Wakes a dynamic body and applies a world-space impulse at <paramref name="worldPoint"/>.</summary>
    public void ApplyImpulseAtPoint(PhysicsBodyId body, Vector3 impulse, Vector3 worldPoint)
    {
        ValidateFinite(impulse, nameof(impulse));
        ValidateFinite(worldPoint, nameof(worldPoint));
        var reference = _simulation.Bodies.GetBodyReference(RequireBody(body));
        reference.Awake = true;
        reference.ApplyImpulse(impulse, worldPoint - reference.Pose.Position);
    }

    /// <summary>Wakes a dynamic body and applies an angular impulse.</summary>
    public void ApplyAngularImpulse(PhysicsBodyId body, Vector3 angularImpulse)
    {
        ValidateFinite(angularImpulse, nameof(angularImpulse));
        var reference = _simulation.Bodies.GetBodyReference(RequireBody(body));
        reference.Awake = true;
        reference.ApplyAngularImpulse(angularImpulse);
    }

    /// <summary>
    /// Attempts to apply a linear impulse through the body's center of mass. Returns <c>false</c> without mutating
    /// physics state when the world is disposed, the handle is invalid/stale, the body is kinematic, or the impulse is zero or non-finite.
    /// </summary>
    public bool TryApplyLinearImpulse(PhysicsBodyId body, Vector3 impulse)
    {
        if (!IsFiniteVector(impulse) || impulse.LengthSquared() <= 0f || !IsBodyValid(body))
            return false;
        var reference = _simulation.Bodies.GetBodyReference(new BodyHandle(body.Handle));
        if (reference.Kinematic)
            return false;
        reference.Awake = true;
        reference.ApplyLinearImpulse(impulse);
        return true;
    }

    /// <summary>
    /// Attempts to apply a world-space impulse at <paramref name="worldPoint"/>, producing the corresponding linear and
    /// angular velocity change via the native solver. Returns <c>false</c> without mutating physics state on invalid inputs,
    /// zero impulse, kinematic bodies, or stale handles.
    /// </summary>
    public bool TryApplyImpulseAtPoint(PhysicsBodyId body, Vector3 impulse, Vector3 worldPoint)
    {
        if (!IsFiniteVector(impulse) || !IsFiniteVector(worldPoint) || impulse.LengthSquared() <= 0f || !IsBodyValid(body))
            return false;
        var reference = _simulation.Bodies.GetBodyReference(new BodyHandle(body.Handle));
        if (reference.Kinematic)
            return false;
        reference.Awake = true;
        reference.ApplyImpulse(impulse, worldPoint - reference.Pose.Position);
        return true;
    }

    /// <summary>
    /// Attempts to apply an angular impulse to a dynamic body. Returns <c>false</c> without mutating physics state on
    /// invalid inputs, zero impulse, kinematic bodies, or stale handles.
    /// </summary>
    public bool TryApplyAngularImpulse(PhysicsBodyId body, Vector3 angularImpulse)
    {
        if (!IsFiniteVector(angularImpulse) || angularImpulse.LengthSquared() <= 0f || !IsBodyValid(body))
            return false;
        var reference = _simulation.Bodies.GetBodyReference(new BodyHandle(body.Handle));
        if (reference.Kinematic)
            return false;
        reference.Awake = true;
        reference.ApplyAngularImpulse(angularImpulse);
        return true;
    }

    private static bool IsFiniteVector(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    /// <summary>Wakes a dynamic body and sets its linear velocity.</summary>
    public void SetLinearVelocity(PhysicsBodyId body, Vector3 velocity)
    {
        ValidateFinite(velocity, nameof(velocity));
        var reference = _simulation.Bodies.GetBodyReference(RequireBody(body));
        reference.Awake = true;
        reference.Velocity.Linear = velocity;
    }

    /// <summary>Replaces the velocity of a body and wakes it.</summary>
    /// <param name="body">A live body in this world.</param>
    /// <param name="linear">Linear velocity in meters per second.</param>
    /// <param name="angular">Angular velocity in radians per second around each world axis.</param>
    public void SetBodyVelocity(PhysicsBodyId body, Vector3 linear, Vector3 angular)
    {
        ValidateFinite(linear, nameof(linear));
        ValidateFinite(angular, nameof(angular));
        var reference = _simulation.Bodies.GetBodyReference(RequireBody(body));
        reference.Awake = true;
        reference.Velocity.Linear = linear;
        reference.Velocity.Angular = angular;
    }

    /// <summary>Removes a body and invalidates its identifier.</summary>
    public void RemoveBody(PhysicsBodyId body)
    {
        var handle = RequireBody(body);
        RemoveBodyCore(handle);
    }

    internal bool TryRemoveBody(PhysicsBodyId body)
    {
        if (_disposed)
            return false;
        var handle = new BodyHandle(body.Handle);
        if (!_bodyIds.TryGetValue(handle, out var current) || current != body)
            return false;
        RemoveBodyCore(handle);
        return true;
    }

    private void RemoveBodyCore(BodyHandle handle)
    {
        if (_vehicleContactTracker is { } tracker && tracker.Untrack(handle))
            _vehicleContactTracker = null;
        _frozenDynamicInertias?.Remove(handle);
        var shape = _simulation.Bodies.GetBodyReference(handle).Collidable.Shape;
        RemoveBodyFilter(handle);
        _simulation.Bodies.Remove(handle);
        // The children of a compound belong to its body.
        if (shape.Type == Compound.Id || shape.Type == BigCompound.Id)
            _simulation.Shapes.RecursivelyRemoveAndDispose(shape, _pool);
        else
            _simulation.Shapes.Remove(shape);
        _bodyIds.Remove(handle);
    }

    private PhysicsStepController? _stepController;

    /// <summary>Reserves integration for a single driver until it releases control. Use on the world's simulation thread.</summary>
    public PhysicsStepController AcquireStepController()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_stepController is not null)
            throw new InvalidOperationException("This physics world already has a step controller.");
        return _stepController = new PhysicsStepController(this);
    }

    /// <summary>Owns the right to integrate a borrowed world, without owning the world itself.</summary>
    public sealed class PhysicsStepController : IDisposable
    {
        private readonly PhysicsWorld _world;

        internal PhysicsStepController(PhysicsWorld world) => _world = world;

        /// <summary>Advances the borrowed world by one step. Throws after this controller releases control.</summary>
        public void Step(float deltaSeconds)
        {
            ObjectDisposedException.ThrowIf(!ReferenceEquals(_world._stepController, this), this);
            _world.StepCore(deltaSeconds);
        }

        public void Dispose()
        {
            if (ReferenceEquals(_world._stepController, this))
                _world._stepController = null;
        }
    }

    /// <summary>Advances the simulation by one step. Call it once per fixed update, after stepping character controllers.</summary>
    /// <param name="deltaSeconds">The step in seconds. Must be finite and positive. Keep it constant for stable results.</param>
    /// <exception cref="InvalidOperationException">A step controller from <see cref="AcquireStepController"/> is active.</exception>
    public void Step(float deltaSeconds)
    {
        if (_stepController is not null)
            throw new InvalidOperationException("Only the active step controller may advance this physics world.");
        StepCore(deltaSeconds);
    }

    private void StepCore(float deltaSeconds)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!float.IsFinite(deltaSeconds) || deltaSeconds <= 0 || !float.IsFinite(1 / deltaSeconds))
            throw new ArgumentOutOfRangeException(nameof(deltaSeconds), "The step must be finite and positive with a finite reciprocal.");
        if (_triggerColliderCount > 0 || _previousBodyOverlapCount > 0 || _triggerEventCount > 0)
            CapturePreviousBodyOverlaps();
        if (_triggerEventCount != 0)
            Volatile.Write(ref _triggerEventCount, 0);
        if (_characterContacts is { Count: > 0 })
            BeginCharacterContacts(deltaSeconds);
        if (_vehicleContactTracker is { } vehicleTracker)
            vehicleTracker.BeginStep(deltaSeconds);
        if (_usesContinuousCollision)
        {
            _stepSeconds = deltaSeconds;
            _fastImpactInStep = false;
        }
        // Below ~64 active bodies, waking a full ThreadDispatcher across Bepu's internal barriers costs more than the
        // step itself and introduces 10–20 ms OS-scheduler preemption stalls on the main thread.
        const int MultithreadedActiveBodyThreshold = 64;
        var dispatcher = _threadDispatcher.ThreadCount > 1 && _simulation.Bodies.ActiveSet.Count >= MultithreadedActiveBodyThreshold
            ? _threadDispatcher
            : null;
        _simulation.Timestep(deltaSeconds, dispatcher);
        if (_characterContacts is { Count: > 0 })
            CompleteCharacterSteps();
        if (_vehicleContactTracker is { } postVehicleTracker)
            postVehicleTracker.FlushPostStep();
        if (_previousBodyOverlapCount > 0)
            CarrySleepingBodyOverlaps();
    }

    /// <summary>
    /// Copies volumetric trigger overlaps recorded during the most recent <see cref="Step"/> into
    /// <paramref name="destination"/> without allocating heap memory. Sleeping bodies skip the narrow phase,
    /// so a body that was overlapping a trigger and is asleep keeps its overlap until it wakes, leaves or is removed.
    /// </summary>
    public int FillTriggerEvents(Span<TriggerOverlapEvent> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var recorded = Math.Min(Volatile.Read(ref _triggerEventCount), _triggerEvents.Length);
        var count = Math.Min(recorded, destination.Length);
        if (count > 0)
            _triggerEvents.AsSpan(0, count).CopyTo(destination);
        return count;
    }

    // Bepu skips narrow phase for sleeping bodies, so remember last step's body overlaps and re-report the sleeping ones.
    private void CapturePreviousBodyOverlaps()
    {
        _previousBodyOverlapCount = 0;
        var recorded = Math.Min(Volatile.Read(ref _triggerEventCount), _triggerEvents.Length);
        if (recorded == 0)
            return;
        if (_previousBodyOverlaps.Length == 0)
            _previousBodyOverlaps = new PreviousBodyOverlap[MaxTriggerEventsPerStep];
        for (var i = 0; i < recorded; i++)
        {
            ref readonly var overlap = ref _triggerEvents[i];
            if (overlap.Body is not { } body ||
                !_bodyIds.TryGetValue(new BodyHandle(body.Handle), out var current) || current != body ||
                !_statics.TryGetValue(new StaticHandle(overlap.TriggerStaticId.Handle), out var trigger) ||
                trigger.Id != overlap.TriggerStaticId)
            {
                continue;
            }

            var asleep = !_simulation.Bodies.GetBodyReference(new BodyHandle(body.Handle)).Awake;
            _previousBodyOverlaps[_previousBodyOverlapCount++] = new PreviousBodyOverlap(overlap, asleep);
        }
    }

    private void CarrySleepingBodyOverlaps()
    {
        if (_previousBodyOverlapCount == 0)
            return;
        var recorded = Math.Min(Volatile.Read(ref _triggerEventCount), _triggerEvents.Length);
        var carried = recorded;
        for (var i = 0; i < _previousBodyOverlapCount && carried < _triggerEvents.Length; i++)
        {
            ref readonly var previous = ref _previousBodyOverlaps[i];
            var overlap = previous.Overlap;
            // A body that slept at the start of the step may have been woken mid-step, before its pair was processed.
            if (!previous.AsleepAtStart && _simulation.Bodies.GetBodyReference(new BodyHandle(overlap.Body!.Value.Handle)).Awake)
                continue;

            var reported = false;
            if (recorded > 0)
            {
                for (var j = 0; j < recorded && !reported; j++)
                    reported = _triggerEvents[j].TriggerStaticId == overlap.TriggerStaticId && _triggerEvents[j].Body == overlap.Body;
            }
            if (!reported)
                _triggerEvents[carried++] = overlap;
        }

        if (carried != recorded)
            Volatile.Write(ref _triggerEventCount, carried);
    }

    /// <summary>Input specification for one ray inside <see cref="RaycastBatch"/>.</summary>
    public readonly record struct RayInput(Vector3 Origin, Vector3 Direction, float MaxDistance, CollisionLayer LayerMask);

    /// <summary>
    /// Casts a batch of rays against the world BVH with zero managed allocations, writing each hit and validity flag
    /// into caller-supplied spans and returning the number of rays that hit. Uses persistent <see cref="JobCoordinator"/>
    /// workers for large batches while preserving deterministic closest-hit results.
    /// </summary>
    public int RaycastBatch(ReadOnlySpan<RayInput> rays, Span<PhysicsRayHit> hits, Span<bool> hitMask)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (hits.Length < rays.Length || hitMask.Length < rays.Length)
            throw new ArgumentException("Output spans must be at least as large as rays.");

        var count = rays.Length;
        if (count == 0)
            return 0;

        var workerCount = _threadDispatcher.ThreadCount;
        if (count > RayBlockSize && workerCount > 1)
            return RaycastBatchParallel(rays, hits, hitMask, workerCount);

        var totalHits = 0;
        for (var i = 0; i < count; i++)
        {
            ref readonly var ray = ref rays[i];
            var origin = ray.Origin;
            var direction = ray.Direction;
            var maxDistance = ray.MaxDistance;
            ValidateFinite(origin, nameof(origin));
            ValidateFinite(direction, nameof(direction));
            if (direction == Vector3.Zero)
                throw new ArgumentException("Ray direction must be nonzero.", nameof(direction));
            ArgumentOutOfRangeException.ThrowIfNotFinitePositive(maxDistance);

            var unitDirection = NormalizeRayDirection(direction);
            var closest = new BatchClosestRayHit
            {
                World = this,
                Mask = ray.LayerMask
            };
            _simulation.RayCast(origin, unitDirection, maxDistance, _pool, ref closest);
            if (closest.Found)
            {
                var collidable = closest.Collidable;
                var character = GetCharacterProxy(collidable);
                var body = GetBodyId(collidable);
                hits[i] = new PhysicsRayHit(closest.Distance, origin + unitDirection * closest.Distance, closest.Normal, body)
                {
                    Layer = GetFilter(collidable).Layer,
                    SurfaceTag = GetSurfaceTag(collidable),
                    IsCharacter = character is not null,
                    Character = character
                };
                hitMask[i] = true;
                totalHits++;
            }
            else
            {
                hits[i] = default;
                hitMask[i] = false;
            }
        }
        return totalHits;
    }

    private int RaycastBatchParallel(ReadOnlySpan<RayInput> rays, Span<PhysicsRayHit> hits, Span<bool> hitMask, int workerCount)
    {
        var count = rays.Length;
        for (var i = 0; i < count; i++)
        {
            ref readonly var ray = ref rays[i];
            ValidateFinite(ray.Origin, nameof(ray.Origin));
            ValidateFinite(ray.Direction, nameof(ray.Direction));
            if (ray.Direction == Vector3.Zero)
                throw new ArgumentException("Ray direction must be nonzero.", nameof(ray.Direction));
            ArgumentOutOfRangeException.ThrowIfNotFinitePositive(ray.MaxDistance);
        }

        if (_rayBatchScratch.Length < count)
            _rayBatchScratch = new RawRayHit[count];

        var activeWorkers = Math.Min(workerCount, 1 + (count - 1) / RayBlockSize);
        fixed (RayInput* raysPtr = rays)
        fixed (RawRayHit* rawPtr = _rayBatchScratch)
        {
            _parallelRaysPtr = raysPtr;
            _parallelHitsPtr = rawPtr;
            _parallelRayCount = count;
            _nextRayBlock = 0;
            try
            {
                _threadDispatcher.DispatchWorkers(_parallelRaycastWorker, activeWorkers);
            }
            finally
            {
                _parallelRaysPtr = null;
                _parallelHitsPtr = null;
                _parallelRayCount = 0;
            }
        }

        var totalHits = 0;
        var scratch = _rayBatchScratch.AsSpan(0, count);
        for (var i = 0; i < count; i++)
        {
            ref readonly var raw = ref scratch[i];
            if (raw.Found)
            {
                var collidable = raw.Collidable;
                var character = GetCharacterProxy(collidable);
                var body = GetBodyId(collidable);
                hits[i] = new PhysicsRayHit(raw.Distance, raw.HitPosition, raw.Normal, body)
                {
                    Layer = GetFilter(collidable).Layer,
                    SurfaceTag = GetSurfaceTag(collidable),
                    IsCharacter = character is not null,
                    Character = character
                };
                hitMask[i] = true;
                totalHits++;
            }
            else
            {
                hits[i] = default;
                hitMask[i] = false;
            }
        }
        return totalHits;
    }

    private void ExecuteParallelRaycastWorker(int workerIndex)
    {
        var count = _parallelRayCount;
        // A busy coordinator runs only worker zero, so each worker must be able to drain the batch.
        int block;
        while ((block = Interlocked.Increment(ref _nextRayBlock) - 1) <= (count - 1) / RayBlockSize)
        {
            int start = block * RayBlockSize;
            RaycastBlock(workerIndex, start, start + Math.Min(RayBlockSize, count - start));
        }
    }

    private void RaycastBlock(int workerIndex, int start, int end)
    {
        var rays = _parallelRaysPtr;
        var results = _parallelHitsPtr;
        var pool = _threadDispatcher.WorkerPools[workerIndex];

        for (var i = start; i < end; i++)
        {
            ref readonly var ray = ref rays[i];
            var unitDirection = NormalizeRayDirection(ray.Direction);
            var closest = new BatchClosestRayHit
            {
                World = this,
                Mask = ray.LayerMask
            };
            _simulation.RayCast(ray.Origin, unitDirection, ray.MaxDistance, pool, ref closest);
            if (closest.Found)
            {
                results[i] = new RawRayHit
                {
                    Distance = closest.Distance,
                    HitPosition = ray.Origin + unitDirection * closest.Distance,
                    Normal = closest.Normal,
                    Collidable = closest.Collidable,
                    Found = true
                };
            }
            else
            {
                results[i] = default;
            }
        }
    }

    /// <summary>Finds the closest static or dynamic collider within the given world-space distance (excludes character proxies and triggers).</summary>
    public bool Raycast(Vector3 origin, Vector3 direction, float maxDistance, out PhysicsRayHit hit) =>
        Raycast(origin, direction, maxDistance, CollisionLayer.All & ~CollisionLayer.Character & ~CollisionLayer.Trigger, out hit);

    /// <summary>
    /// Finds the closest collider matching <paramref name="layerMask"/> within <paramref name="maxDistance"/>.
    /// Include <see cref="CollisionLayer.Character"/> to hit kinematic character proxies (e.g., combat/targeting rays).
    /// </summary>
    public bool Raycast(Vector3 origin, Vector3 direction, float maxDistance, CollisionLayer layerMask, out PhysicsRayHit hit) =>
        Raycast(origin, direction, maxDistance, layerMask, ignoredCharacter: null, out hit);

    /// <summary>Finds the closest matching collider, omitting the specified character's proxy.</summary>
    public bool Raycast(Vector3 origin, Vector3 direction, float maxDistance, CollisionLayer layerMask,
        CharacterController? ignoredCharacter, out PhysicsRayHit hit) =>
        RaycastCore(origin, direction, maxDistance, layerMask, ignoredCharacter, hasIgnoredBody: false, ignoredBodyHandle: -1, out hit);

    /// <summary>Writes every collider on the ray, nearest first, for example to count the walls that muffle a sound. Does not allocate.</summary>
    /// <remarks>Each collider counts once, where the ray first meets it. Walls that share one mesh collider are one hit.</remarks>
    /// <param name="origin">Start of the ray.</param>
    /// <param name="direction">Direction of any length except zero.</param>
    /// <param name="maxDistance">Length of the ray in metres.</param>
    /// <param name="layerMask">Layers to include.</param>
    /// <param name="results">Receives the hits. When there are more, it keeps the nearest.</param>
    /// <returns>The number of hits written.</returns>
    public int RaycastAll(Vector3 origin, Vector3 direction, float maxDistance, CollisionLayer layerMask, Span<PhysicsRayHit> results)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateFinite(origin, nameof(origin));
        ValidateFinite(direction, nameof(direction));
        if (direction == Vector3.Zero)
            throw new ArgumentException("Ray direction must be nonzero.", nameof(direction));
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(maxDistance);
        if (results.IsEmpty)
            return 0;

        var unitDirection = NormalizeRayDirection(direction);
        const int StackHits = 64;
        var rented = results.Length > StackHits ? System.Buffers.ArrayPool<RawRayHit>.Shared.Rent(results.Length) : null;
        try
        {
            Span<RawRayHit> raw = rented ?? stackalloc RawRayHit[StackHits];
            raw = raw[..results.Length];
            int count;
            // The handler cannot hold a span, so it gets the address of this buffer, which outlives the cast.
            fixed (RawRayHit* hits = raw)
            {
                var all = new AllRayHits { World = this, Mask = layerMask, Hits = hits, Capacity = raw.Length };
                _simulation.RayCast(origin, unitDirection, maxDistance, _pool, ref all);
                count = all.Count;
            }
            for (var i = 0; i < count; i++)
            {
                ref readonly var hit = ref raw[i];
                var character = GetCharacterProxy(hit.Collidable);
                results[i] = new PhysicsRayHit(hit.Distance, origin + unitDirection * hit.Distance, hit.Normal, GetBodyId(hit.Collidable))
                {
                    Layer = GetFilter(hit.Collidable).Layer,
                    SurfaceTag = GetSurfaceTag(hit.Collidable),
                    IsCharacter = character is not null,
                    Character = character
                };
            }
            return count;
        }
        finally
        {
            if (rented is not null)
                System.Buffers.ArrayPool<RawRayHit>.Shared.Return(rented);
        }
    }

    /// <summary>Finds the closest matching collider, omitting the specified character proxies during candidate selection.</summary>
    public bool Raycast(Vector3 origin, Vector3 direction, float maxDistance, CollisionLayer layerMask,
        CharacterController? ignoredCharacter, ReadOnlySpan<CharacterController?> ignoredCharacters,
        out PhysicsRayHit hit)
    {
        if (ignoredCharacters.IsEmpty)
            return RaycastCore(origin, direction, maxDistance, layerMask, ignoredCharacter, hasIgnoredBody: false, ignoredBodyHandle: -1, out hit);

        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateFinite(origin, nameof(origin));
        ValidateFinite(direction, nameof(direction));
        if (direction == Vector3.Zero)
            throw new ArgumentException("Ray direction must be nonzero.", nameof(direction));
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(maxDistance);

        InlineInt16 inlineHandles = default;
        int[]? rentedHandles = null;
        var count = 0;

        try
        {
            for (var i = 0; i < ignoredCharacters.Length; i++)
            {
                var proxy = ignoredCharacters[i]?.GetActiveContactProxy(this);
                if (proxy is not { } handle)
                    continue;

                if (rentedHandles is null)
                {
                    if (count < InlineInt16.Length)
                    {
                        inlineHandles[count++] = handle.Value;
                        continue;
                    }

                    rentedHandles = ArrayPool<int>.Shared.Rent(Math.Max(32, ignoredCharacters.Length));
                    for (var j = 0; j < count; j++)
                        rentedHandles[j] = inlineHandles[j];
                }
                else if (count == rentedHandles.Length)
                {
                    var grown = ArrayPool<int>.Shared.Rent(rentedHandles.Length * 2);
                    Array.Copy(rentedHandles, grown, count);
                    ArrayPool<int>.Shared.Return(rentedHandles);
                    rentedHandles = grown;
                }

                rentedHandles[count++] = handle.Value;
            }

            if (count == 0)
                return RaycastCore(origin, direction, maxDistance, layerMask, ignoredCharacter, hasIgnoredBody: false, ignoredBodyHandle: -1, out hit);

            var unitDirection = NormalizeRayDirection(direction);
            var closest = new FilteredClosestRayHit
            {
                World = this,
                Mask = layerMask,
                IgnoredCharacter = ignoredCharacter,
                InlineHandles = inlineHandles,
                OverflowHandles = rentedHandles,
                IgnoredHandleCount = count
            };
            _simulation.RayCast(origin, unitDirection, maxDistance, _pool, ref closest);
            if (!closest.Found)
            {
                hit = default;
                return false;
            }

            var character = GetCharacterProxy(closest.Collidable);
            var body = GetBodyId(closest.Collidable);
            hit = new PhysicsRayHit(closest.Distance, origin + unitDirection * closest.Distance, closest.Normal, body)
            {
                Layer = GetFilter(closest.Collidable).Layer,
                SurfaceTag = GetSurfaceTag(closest.Collidable),
                IsCharacter = character is not null,
                Character = character
            };
            return true;
        }
        finally
        {
            if (rentedHandles is not null)
                ArrayPool<int>.Shared.Return(rentedHandles);
        }
    }

    /// <summary>Finds the closest matching collider, omitting the specified dynamic body (e.g. for vehicle suspension rays).</summary>
    public bool Raycast(Vector3 origin, Vector3 direction, float maxDistance, CollisionLayer layerMask,
        PhysicsBodyId ignoredBody, out PhysicsRayHit hit)
    {
        var handle = RequireBody(ignoredBody);
        return RaycastCore(origin, direction, maxDistance, layerMask, ignoredCharacter: null, hasIgnoredBody: true, ignoredBodyHandle: handle.Value, out hit);
    }

    private bool RaycastCore(Vector3 origin, Vector3 direction, float maxDistance, CollisionLayer layerMask,
        CharacterController? ignoredCharacter, bool hasIgnoredBody, int ignoredBodyHandle, out PhysicsRayHit hit)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateFinite(origin, nameof(origin));
        ValidateFinite(direction, nameof(direction));
        if (direction == Vector3.Zero)
            throw new ArgumentException("Ray direction must be nonzero.", nameof(direction));
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(maxDistance);

        var unitDirection = NormalizeRayDirection(direction);
        var closest = new ClosestRayHit
        {
            World = this,
            Mask = layerMask,
            IgnoredCharacter = ignoredCharacter,
            HasIgnoredBody = hasIgnoredBody,
            IgnoredBodyHandle = ignoredBodyHandle
        };
        _simulation.RayCast(origin, unitDirection, maxDistance, _pool, ref closest);
        if (!closest.Found)
        {
            hit = default;
            return false;
        }

        var character = GetCharacterProxy(closest.Collidable);
        var body = GetBodyId(closest.Collidable);
        hit = new PhysicsRayHit(closest.Distance, origin + unitDirection * closest.Distance, closest.Normal, body)
        {
            Layer = GetFilter(closest.Collidable).Layer,
            SurfaceTag = GetSurfaceTag(closest.Collidable),
            IsCharacter = character is not null,
            Character = character
        };
        return true;
    }

    /// <summary>
    /// Queries the broad phase for dynamic bodies whose bounds intersect a sphere centered at <paramref name="center"/>.
    /// Returns the number of body IDs written to <paramref name="results"/>.
    /// </summary>
    public int OverlapSphere(Vector3 center, float radius, CollisionLayer layerMask, Span<PhysicsBodyId> results)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateFinite(center, nameof(center));
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(radius);
        if (results.IsEmpty)
            return 0;

        var extent = new Vector3(radius);
        var box = new BoundingBox(center - extent, center + extent);
        _overlapScratch.Clear();
        var collector = new BroadPhaseOverlapCollector(this, center, radius * radius, layerMask, _overlapScratch, results.Length);
        _simulation.BroadPhase.GetOverlaps(box, _pool, ref collector);
        var count = Math.Min(_overlapScratch.Count, results.Length);
        for (var i = 0; i < count; i++)
            results[i] = _overlapScratch[i];
        return count;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _simulation.Dispose();
        _threadDispatcher.Dispose();
        _pool.Clear();
        _bodyIds.Clear();
        _frozenDynamicInertias?.Clear();
        _vehicleContactTracker?.Clear();
        _vehicleContactTracker = null;
        _statics.Clear();
        _sharedShapes?.Clear();
        Array.Clear(_hasBodyFilter);
        Array.Clear(_hasStaticFilter);
        _vehicleBodyCount = 0;
        _triggerColliderCount = 0;
        _taggedStaticCount = 0;
        _triggerEventCount = 0;
        _previousBodyOverlapCount = 0;
        _characterContacts?.Clear();
        _constraints?.Clear();
        _breakableConstraintCount = 0;
        Array.Clear(_breakableConstraints);
        GC.SuppressFinalize(this);
    }

    ~PhysicsWorld()
    {
        if (!_disposed)
        {
            System.Diagnostics.Debug.Fail("PhysicsWorld was not disposed before finalization.");
            System.Diagnostics.Trace.WriteLine("PhysicsWorld was not disposed before finalization.");
            _threadDispatcher?.Dispose();
            _pool.Clear();
        }
    }

    internal bool ShouldCollide(CollidableReference a, CollidableReference b)
    {
        var filterA = GetFilter(a);
        var filterB = GetFilter(b);
        return filterA.CollidesWith(in filterB);
    }

    internal bool IsTriggerPair(CollidableReference a, CollidableReference b) =>
        (GetFilter(a).Layer & CollisionLayer.Trigger) != 0 ||
        (GetFilter(b).Layer & CollisionLayer.Trigger) != 0;

    internal void TryRecordTriggerOverlap<TManifold>(CollidablePair pair, ref TManifold manifold)
        where TManifold : unmanaged, IContactManifold<TManifold>
    {
        if (manifold.Count == 0)
            return;

        var overlapping = false;
        for (var i = 0; i < manifold.Count; i++)
        {
            manifold.GetContact(i, out _, out _, out var depth, out _);
            if (depth >= -1e-4f)
            {
                overlapping = true;
                break;
            }
        }
        if (!overlapping)
            return;

        var aIsTrigger = (GetFilter(pair.A).Layer & CollisionLayer.Trigger) != 0;
        var bIsTrigger = (GetFilter(pair.B).Layer & CollisionLayer.Trigger) != 0;
        if (aIsTrigger == bIsTrigger)
            return;

        var triggerRef = aIsTrigger ? pair.A : pair.B;
        var otherRef = aIsTrigger ? pair.B : pair.A;
        if (triggerRef.Mobility != CollidableMobility.Static ||
            !_statics.TryGetValue(triggerRef.StaticHandle, out var staticRecord))
        {
            return;
        }

        PhysicsBodyId? bodyId = null;
        CharacterController? character = null;
        if (otherRef.Mobility == CollidableMobility.Dynamic && _bodyIds.TryGetValue(otherRef.BodyHandle, out var resolvedBody))
            bodyId = resolvedBody;
        else if (otherRef.Mobility == CollidableMobility.Kinematic && _characterContacts is not null && _characterContacts.TryGetValue(otherRef.BodyHandle, out var contact))
            character = contact.Controller;
        else
            return;

        var slot = Interlocked.Increment(ref _triggerEventCount) - 1;
        if ((uint)slot < (uint)_triggerEvents.Length)
            _triggerEvents[slot] = new TriggerOverlapEvent(staticRecord.Id, staticRecord.ZoneKind, staticRecord.UserTag, bodyId, character);
    }

    private void EnsureBodyFilterCapacity(int minCapacity)
    {
        if (_bodyFilters.Length >= minCapacity)
            return;
        var next = Math.Max(_bodyFilters.Length * 2, minCapacity);
        Array.Resize(ref _bodyFilters, next);
        Array.Resize(ref _hasBodyFilter, next);
    }

    private void EnsureStaticFilterCapacity(int minCapacity)
    {
        if (_staticFilters.Length >= minCapacity)
            return;
        var next = Math.Max(_staticFilters.Length * 2, minCapacity);
        Array.Resize(ref _staticFilters, next);
        Array.Resize(ref _hasStaticFilter, next);
    }

    internal void SetBodyFilter(BodyHandle handle, CollisionFilter filter)
    {
        var idx = handle.Value;
        EnsureBodyFilterCapacity(idx + 1);
        if (_hasBodyFilter[idx])
            TrackFilterCounts(_bodyFilters[idx], delta: -1);
        _bodyFilters[idx] = filter;
        _hasBodyFilter[idx] = true;
        TrackFilterCounts(filter, delta: 1);
    }

    internal void RemoveBodyFilter(BodyHandle handle)
    {
        var idx = handle.Value;
        if ((uint)idx < (uint)_hasBodyFilter.Length && _hasBodyFilter[idx])
        {
            TrackFilterCounts(_bodyFilters[idx], delta: -1);
            _hasBodyFilter[idx] = false;
        }
    }

    internal void SetStaticFilter(StaticHandle handle, CollisionFilter filter)
    {
        var idx = handle.Value;
        EnsureStaticFilterCapacity(idx + 1);
        if (_hasStaticFilter[idx])
            TrackFilterCounts(_staticFilters[idx], delta: -1);
        _staticFilters[idx] = filter;
        _hasStaticFilter[idx] = true;
        TrackFilterCounts(filter, delta: 1);
    }

    internal void RemoveStaticFilter(StaticHandle handle)
    {
        var idx = handle.Value;
        if ((uint)idx < (uint)_hasStaticFilter.Length && _hasStaticFilter[idx])
        {
            TrackFilterCounts(_staticFilters[idx], delta: -1);
            _hasStaticFilter[idx] = false;
        }
    }

    private void TrackFilterCounts(in CollisionFilter filter, int delta)
    {
        if (filter.VehicleResistance == VehicleContactResistance.Vehicle)
            _vehicleBodyCount += delta;
        if ((filter.Layer & CollisionLayer.Trigger) != 0)
        {
            _triggerColliderCount += delta;
            if (delta > 0 && _triggerEvents.Length == 0)
                _triggerEvents = new TriggerOverlapEvent[MaxTriggerEventsPerStep];
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal CollisionFilter GetFilter(CollidableReference collidable)
    {
        if (collidable.Mobility == CollidableMobility.Static)
        {
            var idx = collidable.StaticHandle.Value;
            if ((uint)idx < (uint)_hasStaticFilter.Length && _hasStaticFilter[idx])
                return _staticFilters[idx];
            return CollisionFilter.DefaultStatic;
        }

        var bodyIdx = collidable.BodyHandle.Value;
        if ((uint)bodyIdx < (uint)_hasBodyFilter.Length && _hasBodyFilter[bodyIdx])
            return _bodyFilters[bodyIdx];
        return collidable.Mobility == CollidableMobility.Kinematic
            ? CollisionFilter.DefaultCharacter
            : CollisionFilter.DefaultDynamic;
    }

    private PhysicsStaticId AddStaticBoxCore(
        Vector3 size,
        Vector3 position,
        Quaternion orientation,
        CollisionFilter filter,
        TriggerZoneKind zoneKind,
        uint userTag)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var box = CreateBox(size, position);
        var unitOrientation = ValidateUnitQuaternion(orientation, nameof(orientation));
        var shape = _simulation.Shapes.Add(box);
        var handle = _simulation.Statics.Add(new StaticDescription(new RigidPose(position, unitOrientation), shape));
        return RegisterStatic(handle, filter, usesSharedShape: false, zoneKind, userTag);
    }

    private PhysicsStaticId AddStaticShapeCore(
        PhysicsShapeId shapeId,
        Vector3 position,
        Quaternion orientation,
        CollisionFilter filter,
        TriggerZoneKind zoneKind,
        uint userTag)
    {
        var record = RequireSharedShape(shapeId);
        ValidateFinite(position, nameof(position));
        var unitOrientation = ValidateUnitQuaternion(orientation, nameof(orientation));
        var handle = _simulation.Statics.Add(new StaticDescription(new RigidPose(position, unitOrientation), shapeId.TypedIndex));
        record.ReferenceCount++;
        return RegisterStatic(handle, filter, usesSharedShape: true, zoneKind, userTag);
    }

    private PhysicsShapeId RegisterSharedShape(TypedIndex typedIndex)
    {
        var id = new PhysicsShapeId(typedIndex, Interlocked.Increment(ref s_shapeGeneration));
        (_sharedShapes ??= new Dictionary<uint, SharedShapeRecord>()).Add(typedIndex.Packed, new SharedShapeRecord(id));
        return id;
    }

    private SharedShapeRecord RequireSharedShape(PhysicsShapeId shapeId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!shapeId.IsValid ||
            _sharedShapes is null ||
            !_sharedShapes.TryGetValue(shapeId.TypedIndex.Packed, out var record) ||
            record.Id != shapeId)
        {
            throw new ArgumentException("The shape does not belong to this world or has already been released.", nameof(shapeId));
        }

        return record;
    }

    private PhysicsStaticId RegisterStatic(
        StaticHandle handle,
        CollisionFilter filter,
        bool usesSharedShape,
        TriggerZoneKind zoneKind,
        uint userTag)
    {
        var id = new PhysicsStaticId(handle.Value, Interlocked.Increment(ref s_staticGeneration));
        _statics.Add(handle, new StaticRecord(id, usesSharedShape, zoneKind, userTag));
        if (userTag != 0)
            _taggedStaticCount++;
        SetStaticFilter(handle, filter);
        return id;
    }

    private PhysicsBodyId RegisterDynamicBody(BodyHandle handle, CollisionFilter filter)
    {
        var id = new PhysicsBodyId(handle.Value, Interlocked.Increment(ref s_bodyGeneration));
        _bodyIds.Add(handle, id);
        SetBodyFilter(handle, filter);
        return id;
    }

    private BodyHandle RequireBody(PhysicsBodyId body)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var handle = new BodyHandle(body.Handle);
        if (!_bodyIds.TryGetValue(handle, out var current) || current != body)
            throw new ArgumentException("The body does not belong to this world or has already been removed.", nameof(body));
        return handle;
    }

    private StaticHandle RequireStatic(PhysicsStaticId staticId, out StaticRecord record)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var handle = new StaticHandle(staticId.Handle);
        if (!_statics.TryGetValue(handle, out record) || record.Id != staticId)
            throw new ArgumentException("The static collider does not belong to this world or has already been removed.", nameof(staticId));
        return handle;
    }

    private static Quaternion ValidateUnitQuaternion(Quaternion orientation, string paramName)
    {
        if (!float.IsFinite(orientation.X) || !float.IsFinite(orientation.Y) || !float.IsFinite(orientation.Z) ||
            !float.IsFinite(orientation.W) || MathF.Abs(orientation.Length() - 1) > 1e-3f)
        {
            throw new ArgumentException("The orientation must be a finite unit quaternion.", paramName);
        }

        return Quaternion.Normalize(orientation);
    }

    private static Box CreateBox(Vector3 size, Vector3 position)
    {
        ValidateFinite(size, nameof(size));
        ValidateFinite(position, nameof(position));
        var halfSize = size * 0.5f;
        if (halfSize.X <= 0 || halfSize.Y <= 0 || halfSize.Z <= 0)
            throw new ArgumentOutOfRangeException(nameof(size), "Box dimensions must be positive.");
        ValidateFinite(position - halfSize, nameof(position));
        ValidateFinite(position + halfSize, nameof(position));
        return new Box(size.X, size.Y, size.Z);
    }

    private static void ValidateMass(float mass)
    {
        if (!float.IsFinite(mass) || mass <= 0 || !float.IsFinite(1 / mass))
            throw new ArgumentOutOfRangeException(nameof(mass), "Mass and inverse mass must be finite and positive.");
    }

    private static void ValidateInertia(in BodyInertia inertia, string paramName)
    {
        var inverseTensor = inertia.InverseInertiaTensor;
        if (!float.IsFinite(inverseTensor.XX) || inverseTensor.XX <= 0 ||
            !float.IsFinite(inverseTensor.YY) || inverseTensor.YY <= 0 ||
            !float.IsFinite(inverseTensor.ZZ) || inverseTensor.ZZ <= 0)
            throw new ArgumentException("Size and mass must produce finite, positive inertia.", paramName);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static Vector3 NormalizeRayDirection(Vector3 direction)
    {
        var lenSq = direction.LengthSquared();
        if (lenSq >= 1e-20f && lenSq <= 1e20f)
            return direction * (1f / MathF.Sqrt(lenSq));
        var length = Math.Sqrt((double)direction.X * direction.X + (double)direction.Y * direction.Y +
                               (double)direction.Z * direction.Z);
        return new Vector3((float)(direction.X / length), (float)(direction.Y / length), (float)(direction.Z / length));
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static void ValidateFinite(Vector3 value, string parameterName)
    {
        if (!value.IsAllFinite)
            throw new ArgumentException("Vector components must be finite.", parameterName);
    }

    private struct RawRayHit
    {
        public float Distance;
        public Vector3 HitPosition;
        public Vector3 Normal;
        public CollidableReference Collidable;
        public bool Found;
    }

    private struct BatchClosestRayHit : IRayHitHandler
    {
        public PhysicsWorld World;
        public CollisionLayer Mask;
        public bool Found;
        public float Distance;
        public Vector3 Normal;
        public CollidableReference Collidable;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public readonly bool AllowTest(CollidableReference collidable) =>
            (World.GetFilter(collidable).Layer & Mask) != 0;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public readonly bool AllowTest(CollidableReference collidable, int childIndex) => AllowTest(collidable);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public void OnRayHit(in RayData ray, ref float maximumT, float t, Vector3 normal,
            CollidableReference collidable, int childIndex)
        {
            if (Found && t >= Distance)
                return;

            Found = true;
            Distance = maximumT = t;
            Normal = normal;
            Collidable = collidable;
        }
    }

    /// <summary>Keeps the nearest hit of each collider, sorted by distance.</summary>
    private struct AllRayHits : IRayHitHandler
    {
        public PhysicsWorld World;
        public CollisionLayer Mask;
        public RawRayHit* Hits;
        public int Capacity;
        public int Count;

        public readonly bool AllowTest(CollidableReference collidable) => (World.GetFilter(collidable).Layer & Mask) != 0;

        public readonly bool AllowTest(CollidableReference collidable, int childIndex) => AllowTest(collidable);

        public void OnRayHit(in RayData ray, ref float maximumT, float t, Vector3 normal,
            CollidableReference collidable, int childIndex)
        {
            // The slot that this hit frees: its own, when the collider was already met, or the last one.
            var slot = 0;
            while (slot < Count && Hits[slot].Collidable.Packed != collidable.Packed)
                slot++;
            if (slot < Count)
            {
                if (t >= Hits[slot].Distance)
                    return;
            }
            else if (Count < Capacity)
                Count++;
            else if (t >= Hits[--slot].Distance)
                return;

            for (; slot > 0 && Hits[slot - 1].Distance > t; slot--)
                Hits[slot] = Hits[slot - 1];
            Hits[slot] = new RawRayHit { Distance = t, Normal = normal, Collidable = collidable, Found = true };
            if (Count == Capacity)
                maximumT = Hits[Count - 1].Distance;
        }
    }

    private readonly record struct PreviousBodyOverlap(TriggerOverlapEvent Overlap, bool AsleepAtStart);

    private readonly record struct StaticRecord(PhysicsStaticId Id, bool UsesSharedShape, TriggerZoneKind ZoneKind, uint UserTag);

    private sealed class SharedShapeRecord(PhysicsShapeId id)
    {
        public readonly PhysicsShapeId Id = id;
        public int ReferenceCount;
    }

    private struct ClosestRayHit : IRayHitHandler
    {
        public PhysicsWorld World;
        public CollisionLayer Mask;
        public CharacterController? IgnoredCharacter;
        public bool HasIgnoredBody;
        public int IgnoredBodyHandle;
        public bool Found;
        public float Distance;
        public Vector3 Normal;
        public CollidableReference Collidable;

        public readonly bool AllowTest(CollidableReference collidable) =>
            (World.GetFilter(collidable).Layer & Mask) != 0 &&
            (IgnoredCharacter is null || !ReferenceEquals(World.GetCharacterProxy(collidable), IgnoredCharacter)) &&
            (!HasIgnoredBody || collidable.Mobility == CollidableMobility.Static ||
                collidable.BodyHandle.Value != IgnoredBodyHandle);

        public readonly bool AllowTest(CollidableReference collidable, int childIndex) => AllowTest(collidable);

        public void OnRayHit(in RayData ray, ref float maximumT, float t, Vector3 normal,
            CollidableReference collidable, int childIndex)
        {
            if (Found && t >= Distance)
                return;

            Found = true;
            Distance = maximumT = t;
            Normal = normal;
            Collidable = collidable;
        }
    }

    [InlineArray(Length)]
    private struct InlineInt16
    {
        public const int Length = 16;
        private int _element0;
    }

    private struct FilteredClosestRayHit : IRayHitHandler
    {
        public PhysicsWorld World;
        public CollisionLayer Mask;
        public CharacterController? IgnoredCharacter;
        public InlineInt16 InlineHandles;
        public int[]? OverflowHandles;
        public int IgnoredHandleCount;
        public bool Found;
        public float Distance;
        public Vector3 Normal;
        public CollidableReference Collidable;

        public readonly bool AllowTest(CollidableReference collidable)
        {
            if ((World.GetFilter(collidable).Layer & Mask) == 0)
                return false;

            if (collidable.Mobility == CollidableMobility.Kinematic)
            {
                if (IgnoredCharacter is not null && ReferenceEquals(World.GetCharacterProxy(collidable), IgnoredCharacter))
                {
                    return false;
                }

                var handleValue = collidable.BodyHandle.Value;
                if (OverflowHandles is not null)
                {
                    for (var i = 0; i < IgnoredHandleCount; i++)
                    {
                        if (OverflowHandles[i] == handleValue)
                            return false;
                    }
                }
                else
                {
                    for (var i = 0; i < IgnoredHandleCount; i++)
                    {
                        if (InlineHandles[i] == handleValue)
                            return false;
                    }
                }
            }

            return true;
        }

        public readonly bool AllowTest(CollidableReference collidable, int childIndex) => AllowTest(collidable);

        public void OnRayHit(in RayData ray, ref float maximumT, float t, Vector3 normal,
            CollidableReference collidable, int childIndex)
        {
            if (Found && t >= Distance)
                return;

            Found = true;
            Distance = maximumT = t;
            Normal = normal;
            Collidable = collidable;
        }
    }

    private struct BroadPhaseOverlapCollector(PhysicsWorld world, Vector3 center, float radiusSquared,
        CollisionLayer mask, List<PhysicsBodyId> destination, int maxCount) : IBreakableForEach<CollidableReference>
    {
        public bool LoopBody(CollidableReference collidable)
        {
            if (destination.Count >= maxCount)
                return false;
            if (collidable.Mobility != CollidableMobility.Dynamic)
                return true;
            if ((world.GetFilter(collidable).Layer & mask) == 0)
                return true;
            if (!world._bodyIds.TryGetValue(collidable.BodyHandle, out var bodyId))
                return true;
            var reference = world._simulation.Bodies.GetBodyReference(collidable.BodyHandle);
            var bounds = reference.BoundingBox;
            var clamped = Vector3.Clamp(center, bounds.Min, bounds.Max);
            if (Vector3.DistanceSquared(center, clamped) > radiusSquared)
                return true;
            destination.Add(bodyId);
            return destination.Count < maxCount;
        }
    }
}
