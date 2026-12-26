using Smoke.Core;
using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.Physics.Tests;

internal static class PhysicsCases
{
    public static void ValidateSweptContinuousCollision()
    {
        using var world = new PhysicsWorld(Vector3.Zero);
        world.AddStaticBox(new Vector3(0.05f, 3f, 3f), Vector3.Zero);
        var box = world.AddDynamicBox(new Vector3(0.30f), new Vector3(-1.5f, 0f, 0f), 1f,
            continuousCollision: true);
        world.SetLinearVelocity(box, new Vector3(140f, 0f, 0f));
        for (var i = 0; i < 6; i++)
            world.Step(1f / 60f);

        var state = world.GetBodyState(box);
        Require(state.Position.X < -0.12f && state.LinearVelocity.X < 1f,
            $"the swept box must stop before the far side of the thin wall, position={state.Position}, velocity={state.LinearVelocity}");
    }

    public static void ValidateDeformableContactAndRemoval()
    {
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f));
        var rest = new[]
        {
            new Vector3(-0.24f, 1.8f, 0f), new Vector3(0f, 1.8f, 0f), new Vector3(0.24f, 1.8f, 0f),
            new Vector3(-0.24f, 1.56f, 0f), new Vector3(0f, 1.56f, 0f), new Vector3(0.24f, 1.56f, 0f),
            new Vector3(-0.24f, 1.32f, 0f), new Vector3(0f, 1.32f, 0f), new Vector3(0.24f, 1.32f, 0f),
        };
        using (var cloth = new DeformableGrid(world, rest, 3, 0.12f))
        {
            var sphere = world.AddDynamicSphere(0.16f, new Vector3(0f, 1.36f, -0.50f), 0.45f);
            world.SetLinearVelocity(sphere, new Vector3(0f, 0f, 4f));
            for (var i = 0; i < 10; i++)
                world.Step(1f / 60f);

            Span<Vector3> positions = stackalloc Vector3[9];
            cloth.CopyPositions(positions);
            Require(Vector3.Distance(positions[1], rest[1]) < 0.025f && positions[7].Z > 0.075f,
                $"the free edge must deflect while the top stays anchored, top={positions[1]}, free={positions[7]}");
            world.RemoveBody(sphere);
        }

        Span<PhysicsBodyId> bodies = stackalloc PhysicsBodyId[9];
        Require(world.OverlapSphere(new Vector3(0f, 1.5f, 0f), 1f, CollisionLayer.Deformable, bodies) == 0,
            "unloading the sheet must remove all collision proxies");

        world.AddStaticBox(new Vector3(10f, 1f, 12f), new Vector3(0f, -0.5f, 0f));
        const int canvasColumns = 8;
        Span<Vector3> canvasRest = stackalloc Vector3[canvasColumns * 6];
        for (var i = 0; i < canvasRest.Length; i++)
            canvasRest[i] = new Vector3(1.54f * ((i % canvasColumns) / 7f - 0.5f), 1.76f - 0.22f * (i / canvasColumns), 0f);
        using (var cloth = new DeformableGrid(world, canvasRest, canvasColumns, 0.16f))
        using (var character = new CharacterController(world, new CharacterControllerSettings { Radius = 0.35f, EnableCharacterContacts = true },
            new Vector3(0f, 0f, -0.8f)))
        {
            Span<Vector3> positions = stackalloc Vector3[canvasRest.Length];
            foreach (var speed in new[] { 2f, -6f, 6f })
            {
                var direction = MathF.Sign(speed);
                character.Teleport(new Vector3(0f, 0f, -0.8f * direction));
                var peakDeflection = 0f;
                var maximumHemAngle = 0f;
                var steps = (int)MathF.Ceiling(1.8f * 60f / MathF.Abs(speed));
                for (var i = 0; i < steps + 60; i++)
                {
                    if (i < steps)
                        character.Step(new CharacterInput(new Vector2(0f, speed)), 1f / 60f);
                    world.Step(1f / 60f);
                    cloth.CopyPositions(positions);
                    peakDeflection = MathF.Max(peakDeflection, positions[^5].Z * direction);
                    for (var column = 0; column < canvasColumns; column++)
                    {
                        var hem = positions[canvasRest.Length - canvasColumns + column] - positions[column];
                        maximumHemAngle = MathF.Max(maximumHemAngle, MathF.Abs(MathF.Atan2(hem.Z, -hem.Y)));
                    }
                }

                Require(character.State.Position.Z * direction > 0.8f && peakDeflection > 0.30f,
                    $"the character must cross and deflect the canvas at {speed} m/s, feet={character.State.Position}, deflection={peakDeflection}");
                Require(maximumHemAngle < 2.4f && MathF.Abs(positions[^5].Z) < 0.08f,
                    $"the hem must fold without looping and settle after contact at {speed} m/s, maxAngle={maximumHemAngle * 180f / MathF.PI}, hem={positions[^5]}");
            }
        }

        Vector3[] ropeRest = [new(-0.5f, 2f, 0f), new(0f, 1.85f, 0f), new(0.5f, 2f, 0f)];
        using var rope = new DeformableGrid(world, ropeRest, 3, 0.10f);
        for (var i = 0; i < 90; i++)
            world.Step(1f / 60f);
        Span<Vector3> ropePositions = stackalloc Vector3[3];
        rope.CopyPositions(ropePositions);
        Require(Vector3.Distance(ropePositions[0], ropeRest[0]) < 0.02f &&
            Vector3.Distance(ropePositions[2], ropeRest[2]) < 0.02f &&
            ropePositions[1].Y is > 1.80f and < 1.90f,
            $"the rope must stay pinned at both ends and sag in the middle, center={ropePositions[1]}");

        Vector3[] lowRopeRest = [new(-0.77f, 0.64f, 0f), new(0f, 0.45f, 0f), new(0.77f, 0.64f, 0f)];
        using var lowRope = new DeformableGrid(world, lowRopeRest, 3, 0.10f);
        using var runner = new CharacterController(world,
            new CharacterControllerSettings { EnableCharacterContacts = true, PushForce = 80f }, new Vector3(0f, 0f, -1f));
        for (var i = 0; i < 45; i++)
        {
            runner.Step(new CharacterInput(new Vector2(0f, 6f)), 1f / 60f);
            world.Step(1f / 60f);
        }

        Require(runner.State.Position.Z < 0f, $"the runner must stay on the near side of the anchored rope, feet={runner.State.Position}");

        Span<Vector3> hangingRest = stackalloc Vector3[8];
        for (var i = 0; i < hangingRest.Length; i++)
            hangingRest[i] = new Vector3(1.5f, 2.38f - 1.80f * i / (hangingRest.Length - 1), 0f);
        using var hanging = new DeformableGrid(world, hangingRest, hangingRest.Length, 0.13f, pinRopeEnd: false);
        runner.Teleport(new Vector3(1.5f, 0f, -1f));
        Span<Vector3> hangingPositions = stackalloc Vector3[hangingRest.Length];
        var swing = 0f;
        for (var i = 0; i < 35; i++)
        {
            runner.Step(new CharacterInput(new Vector2(0f, 6f)), 1f / 60f);
            world.Step(1f / 60f);
            hanging.CopyPositions(hangingPositions);
            swing = MathF.Max(swing, hangingPositions[^1].Z);
        }

        Require(runner.State.Position.Z > 1f && swing > 0.45f &&
            Vector3.Distance(hangingPositions[0], hangingRest[0]) < 0.025f,
            $"the runner must sweep the free end while its anchor stays fixed, feet={runner.State.Position}, swing={swing}, anchor={hangingPositions[0]}");
    }

    public static void ValidateBounds()
    {
        var box = new BoundingBox3(Vector3.Zero, Vector3.One);
        var face = new BoundingBox3(Vector3.UnitX, Vector3.One);
        Require(box.Contains(Vector3.Zero) && box.Contains(Vector3.One) && !box.Contains(new Vector3(1, 1, 2)),
            "closed bounds contain their corners and exclude points outside");
        Require(box.Intersects(face) && face.Intersects(box) && !box.Intersects(box.Translate(2 * Vector3.UnitX)),
            "closed intersection includes a shared face and excludes a gap");
        BoundingBox3 origin = default;
        Require(origin.Contains(Vector3.Zero) && !origin.Contains(Vector3.UnitX) && origin.Intersects(box),
            "default bounds represent a point at the origin");
    }

    public static void ValidateBoxSweeps()
    {
        var box = new BoundingBox3(Vector3.Zero, Vector3.One);
        var face = new BoundingBox3(Vector3.UnitX, Vector3.One);
        BoundingBox3 origin = default;
        var wall = new BoundingBox3(new Vector3(3, -2, -2), new Vector3(4, 4, 3));
        var requestedMove = 10 * Vector3.UnitX;
        var impact = RequireHit(box, requestedMove, wall, 0.2f, -Vector3.UnitX,
            "a fast move stops at the near face of a wall instead of tunneling");
        var stopped = box.Translate(impact.Fraction * requestedMove);
        Require(stopped.Min == 2 * Vector3.UnitX && stopped.Max == new Vector3(3, 1, 1),
            "applying the impact fraction places the box at the wall");
        RequireMiss(stopped, 2 * Vector3.UnitY, wall, "a box at the wall can move along it");
        RequireMiss(stopped, -Vector3.UnitX, wall, "a box at the wall can move away from it");
        RequireMiss(stopped, Vector3.Zero, wall, "a box stationary at the wall has no impact");
        RequireHit(stopped, Vector3.UnitX, wall, 0, -Vector3.UnitX, "moving inward from face contact hits immediately");
        RequireHit(box, 2 * Vector3.UnitX, wall, 1, -Vector3.UnitX, "exact endpoint contact reports an impact");
        RequireMiss(box, 1.5f * Vector3.UnitX, wall, "a short move ends before reaching the wall");
        RequireHit(box.Translate(7 * Vector3.UnitX), -6 * Vector3.UnitX, wall, 0.5f, Vector3.UnitX,
            "approaching from the opposite side flips the normal");
        RequireHit(box.Translate(2.5f * Vector3.UnitX), -Vector3.UnitX, wall, 0, Vector3.Zero,
            "starting inside the wall reports an initial overlap even when moving away", startsOverlapping: true);
        RequireHit(box, Vector3.Zero, box, 0, Vector3.Zero,
            "two stationary boxes with shared volume report an initial overlap", startsOverlapping: true);

        RequireMiss(box, new Vector3(2, 2, 0), box.Translate(2 * Vector3.UnitX),
            "instantaneous edge contact during a diagonal sweep allows grazing");
        RequireMiss(box, new Vector3(1, -1, 0), box.Translate(new Vector3(1, 1, 0)),
            "entering one axis and separating on another at start does not hit");
        RequireHit(box, new Vector3(2, 2, 2), box.Translate(new Vector3(2, 2, 2)), 0.5f, -Vector3.UnitX,
            "simultaneous entry across all axes gives priority to X");
        RequireHit(box, new Vector3(0, 2, 2), box.Translate(new Vector3(0, 2, 2)), 0.5f, -Vector3.UnitY,
            "simultaneous entry across Y and Z gives priority to Y");
        RequireHit(box, 2 * Vector3.UnitZ, box.Translate(2 * Vector3.UnitZ), 0.5f, -Vector3.UnitZ,
            "a depth-only impact returns a Z normal");

        var max = float.MaxValue;
        var largeMover = new BoundingBox3(new Vector3(max / 4, 0, 0), new Vector3(max / 2, 1, 1));
        var largeObstacle = new BoundingBox3(new Vector3(max * 0.75f, 0, 0), new Vector3(max, 1, 1));
        RequireHit(largeMover, max * Vector3.UnitX, largeObstacle, 0.25f, -Vector3.UnitX,
            "finite large coordinates can hit before a requested endpoint beyond the float range");
        var farLeft = new BoundingBox3(new Vector3(-max, 0, 0), new Vector3(-max / 2, 1, 1));
        var farRight = new BoundingBox3(Vector3.Zero, new Vector3(max, 1, 1));
        RequireHit(farLeft, max * Vector3.UnitX, farRight, 0.5f, -Vector3.UnitX,
            "the exit face difference can exceed the float range while the entry remains valid");
        var tiny = float.Epsilon;
        var tinyMover = new BoundingBox3(Vector3.Zero, new Vector3(tiny, 1, 1));
        var tinyObstacle = new BoundingBox3(new Vector3(2 * tiny, 0, 0), new Vector3(3 * tiny, 1, 1));
        RequireHit(tinyMover, 2 * tiny * Vector3.UnitX, tinyObstacle, 0.5f, -Vector3.UnitX,
            "finite subnormal displacements contribute to the sweep");

        RequireArgumentException(() => new BoundingBox3(Vector3.One, Vector3.Zero), "inverted bounds are rejected");
        RequireArgumentException(() => new BoundingBox3(new Vector3(float.NaN, 0, 0), Vector3.One), "NaN bounds are rejected");
        RequireArgumentException(() => new BoundingBox3(Vector3.Zero, new Vector3(1, float.PositiveInfinity, 1)),
            "infinite bounds are rejected");
        RequireArgumentException(() => largeMover.Translate(max * Vector3.UnitX), "translation that overflows is rejected");
        RequireArgumentException(() => BoxSweep.TryHit(face, Vector3.UnitX, wall, out _), "the moving box must have volume");
        RequireArgumentException(() => BoxSweep.TryHit(box, Vector3.UnitX, origin, out _), "the obstacle must have volume");
        RequireArgumentException(() => BoxSweep.TryHit(box, new Vector3(float.NaN, 0, 0), wall, out _),
            "NaN displacement is rejected");
        RequireArgumentException(() => BoxSweep.TryHit(box, new Vector3(0, 0, float.NegativeInfinity), wall, out _),
            "infinite displacement is rejected");
    }

    public static void ValidatePhysicsSimulation()
    {
        using var world = new PhysicsWorld(new Vector3(0, -9.81f, 0));
        world.AddStaticBox(new Vector3(20, 1, 20), new Vector3(0, -0.5f, 0));
        var body = world.AddDynamicBox(Vector3.One, new Vector3(0, 3, 0), 1);
        var initial = world.GetBodyState(body);
        Require(initial.Position == new Vector3(0, 3, 0) && initial.Orientation == Quaternion.Identity &&
                initial.LinearVelocity == Vector3.Zero && initial.AngularVelocity == Vector3.Zero,
            "a new dynamic body exposes its initial pose and velocities");

        var scene = new Scene();
        var root = scene.AddEntity("Body", new Transform3(initial.Position, initial.Orientation, Vector3.One).ToMatrix());
        var marker = scene.AddEntity("Marker", Matrix4x4.CreateTranslation(0, 1, 0), root);
        Span<Matrix4x4> transforms = stackalloc Matrix4x4[scene.Count];

        const float deltaSeconds = 1f / 60;
        for (var frame = 0; frame < 15; frame++)
            world.Step(deltaSeconds);
        var airborne = world.GetBodyState(body);
        Require(airborne.Position.Y is > 2 and < 3 && airborne.LinearVelocity.Y < -1,
            $"gravity moves the airborne body downward (got {airborne})");
        scene.SetLocalTransform(root, new Transform3(airborne.Position, airborne.Orientation, Vector3.One).ToMatrix());
        scene.CopyWorldTransforms(transforms);
        Require(Vector3.Distance(transforms[marker].Translation, airborne.Position + Vector3.UnitY) < 0.001f,
            "a child marker follows the airborne body pose through the scene");

        for (var frame = 0; frame < 165; frame++)
            world.Step(deltaSeconds);
        var resting = world.GetBodyState(body);
        Require(MathF.Abs(resting.Position.Y - 0.5f) < 0.05f && resting.LinearVelocity.Length() < 0.1f &&
                resting.AngularVelocity.Length() < 0.1f && MathF.Abs(resting.Orientation.Length() - 1) < 0.001f,
            $"the dynamic body settles on the platform with a valid pose (got {resting})");
        scene.SetLocalTransform(root, new Transform3(resting.Position, resting.Orientation, Vector3.One).ToMatrix());
        scene.CopyWorldTransforms(transforms);
        Require(Vector3.Distance(transforms[root].Translation, resting.Position) < 0.001f &&
                MathF.Abs(transforms[marker].Translation.Y - 1.5f) < 0.05f,
            "the settled body pose reaches the root and its child");
    }

    public static void ValidateSceneTransformOrder()
    {
        var scene = new Scene();
        var parentTransform = new Transform3(new Vector3(10, 20, 30),
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2), new Vector3(2, 3, 4));
        var parent = scene.AddEntity("Parent", parentTransform.ToMatrix());
        var child = scene.AddEntity("Child", Matrix4x4.CreateTranslation(1, 1, 0), parent);
        Span<Matrix4x4> transforms = stackalloc Matrix4x4[scene.Count];
        scene.CopyWorldTransforms(transforms);

        Require(Vector3.Distance(transforms[child].Translation, new Vector3(7, 22, 30)) < 0.001f,
            "local position composes with parent scale, rotation, and translation in row-vector order");
    }

    public static void ValidatePhysicsBodyLifetime()
    {
        using var world = new PhysicsWorld(Vector3.Zero);
        using var otherWorld = new PhysicsWorld(Vector3.Zero);
        var original = world.AddDynamicBox(Vector3.One, Vector3.Zero, 1);
        var remaining = world.AddDynamicBox(Vector3.One, 4 * Vector3.UnitX, 1);
        var foreign = otherWorld.AddDynamicBox(Vector3.One, Vector3.UnitY, 1);
        RequireArgumentException(() => world.GetBodyState(default), "the default ID does not identify a body");
        RequireArgumentException(() => world.GetBodyState(foreign), "a foreign ID cannot read a body in another world");
        RequireArgumentException(() => world.RemoveBody(foreign), "a foreign ID cannot remove a body in another world");
        Require(otherWorld.GetBodyState(foreign).Position == Vector3.UnitY && world.GetBodyState(original).Position == Vector3.Zero,
            "rejecting a foreign ID leaves both worlds intact");

        world.RemoveBody(original);
        var replacement = world.AddDynamicBox(Vector3.One, 7 * Vector3.UnitX, 1);
        Require(replacement != original, "a new body receives a distinct ID after removal");
        RequireArgumentException(() => world.GetBodyState(original), "a removed ID cannot read a replacement body");
        RequireArgumentException(() => world.RemoveBody(original), "a removed ID cannot remove a replacement body");
        Require(world.GetBodyState(remaining).Position == 4 * Vector3.UnitX &&
                world.GetBodyState(replacement).Position == 7 * Vector3.UnitX,
            "removing another body preserves the remaining and replacement states");

        world.Dispose();
        RequireThrows<ObjectDisposedException>(() => world.Step(1f / 60), "a disposed world cannot step");
        RequireThrows<ObjectDisposedException>(() => world.GetBodyState(remaining), "a disposed world cannot read bodies");
    }

    public static void ValidatePhysicsRaycasts()
    {
        using var world = new PhysicsWorld(Vector3.Zero);
        world.AddStaticBox(new Vector3(20, 1, 20), new Vector3(0, -0.5f, 0));
        var body = world.AddDynamicBox(Vector3.One, 2 * Vector3.UnitY, 1);
        var rayOrigin = 5 * Vector3.UnitY;
        var rayDirection = -3 * Vector3.UnitY;

        Require(world.Raycast(rayOrigin, rayDirection, 6, out var dynamicHit) && dynamicHit.Body == body &&
                MathF.Abs(dynamicHit.Distance - 2.5f) < 0.001f &&
                Vector3.Distance(dynamicHit.Position, 2.5f * Vector3.UnitY) < 0.001f &&
                Vector3.Dot(dynamicHit.Normal, Vector3.UnitY) > 0.999f,
            $"the closest hit is the dynamic box, with distance in world units (got {dynamicHit})");
        Require(!world.Raycast(rayOrigin, rayDirection, 2, out _), "the ray misses when the nearest body is outside its range");
        Require(!world.Raycast(rayOrigin, Vector3.UnitY, 6, out _), "casting away from the scene misses");

        Require(world.Raycast(-4 * Vector3.UnitY, Vector3.UnitY, 8, out var platformHit) && platformHit.Body is null &&
                MathF.Abs(platformHit.Distance - 3) < 0.001f &&
                Vector3.Distance(platformHit.Position, -Vector3.UnitY) < 0.001f &&
                Vector3.Dot(platformHit.Normal, -Vector3.UnitY) > 0.999f,
            $"the nearer platform takes precedence over the dynamic box behind it (got {platformHit})");

        world.RemoveBody(body);
        Require(world.Raycast(rayOrigin, rayDirection, 6, out var staticHit) && staticHit.Body is null &&
                MathF.Abs(staticHit.Distance - 5) < 0.001f && staticHit.Position.Length() < 0.001f &&
                Vector3.Dot(staticHit.Normal, Vector3.UnitY) > 0.999f,
            $"the removed body is absent and the platform is hit as a static collider (got {staticHit})");
    }

    public static void ValidatePhysicsArguments()
    {
        var invalidVector = new Vector3(float.NaN, 0, 0);
        RequireArgumentException(() => new PhysicsWorld(invalidVector), "gravity must be finite");
        using var world = new PhysicsWorld(Vector3.Zero);
        RequireArgumentException(() => world.AddDynamicBox(Vector3.Zero, Vector3.Zero, 1), "a dynamic box needs positive dimensions");
        RequireArgumentException(() => world.AddDynamicBox(Vector3.One, Vector3.Zero, 0), "a dynamic box needs positive mass");
        RequireArgumentException(() => world.AddDynamicBox(Vector3.One, Vector3.Zero, float.PositiveInfinity), "dynamic mass must be finite");
        RequireArgumentException(() => world.AddStaticBox(Vector3.One, invalidVector), "box positions must be finite");
        RequireArgumentException(() => world.AddStaticBox(new Vector3(1, -1, 1), Vector3.Zero), "a static box needs positive dimensions");
        RequireArgumentException(() => world.Step(0), "a time step must be positive");
        RequireArgumentException(() => world.Step(float.NaN), "a time step must be finite");
        RequireArgumentException(() => world.Raycast(invalidVector, Vector3.UnitY, 1, out _), "a ray origin must be finite");
        RequireArgumentException(() => world.Raycast(Vector3.Zero, Vector3.Zero, 1, out _), "a ray direction must be nonzero");
        RequireArgumentException(() => world.Raycast(Vector3.Zero, invalidVector, 1, out _), "a ray direction must be finite");
        RequireArgumentException(() => world.Raycast(Vector3.Zero, Vector3.UnitY, -1, out _), "ray distance cannot be negative");
        RequireArgumentException(() => world.Raycast(Vector3.Zero, Vector3.UnitY, float.PositiveInfinity, out _), "ray distance must be finite");
        RequireArgumentException(() => world.RegisterSharedBoxShape(Vector3.Zero), "shared box dimensions must be positive");
        RequireArgumentException(() => world.RegisterSharedCapsuleShape(0f, 1f), "shared capsule radius must be positive");
        RequireArgumentException(() => new PhysicsWorld(Vector3.Zero, velocityIterationCount: 0), "velocity iterations must be positive");
        RequireArgumentException(() => new PhysicsWorld(Vector3.Zero, substepCount: 0), "substep count must be positive");
        RequireArgumentException(() => new PhysicsWorld(Vector3.Zero, workerThreadCount: 0), "worker thread count must be positive");
    }

    public static void ValidateSubsteppingAndThreadDispatcher()
    {
        using var world = new PhysicsWorld(new Vector3(0, -9.81f, 0));
        Require(world.SubstepCount == 2 && world.VelocityIterationCount == 2,
            $"Default PhysicsWorld solver uses SubstepCount=2 and VelocityIterationCount=2 (got {world.SubstepCount}/{world.VelocityIterationCount})");
        Require(world.WorkerThreadCount == Math.Max(1, Environment.ProcessorCount - 2),
            $"Calibrated ThreadDispatcher reserves 2 cores (expected {Math.Max(1, Environment.ProcessorCount - 2)}, got {world.WorkerThreadCount})");
        Require(world.Deterministic, "Multithreaded simulation preserves deterministic mode by default");

        using var custom = new PhysicsWorld(new Vector3(0, -9.81f, 0), velocityIterationCount: 4, substepCount: 3, workerThreadCount: 1);
        Require(custom.VelocityIterationCount == 4 && custom.SubstepCount == 3 && custom.WorkerThreadCount == 1,
            "Explicit solver and worker overrides are honored");
    }

    public static void ValidateSharedShapesAndRemoval()
    {
        using var world = new PhysicsWorld(Vector3.Zero);
        var sharedWallShape = world.RegisterSharedBoxShape(new Vector3(2f, 3f, 2f));
        var sharedPillarShape = world.RegisterSharedCapsuleShape(0.5f, 2.0f);
        Require(sharedWallShape.IsValid && sharedPillarShape.IsValid && world.SharedShapeCount == 2,
            "Registered shared box and capsule shapes report valid handles");

        var wallA = world.AddStaticShape(sharedWallShape, new Vector3(0f, 1.5f, -5f));
        var wallB = world.AddStaticShape(sharedWallShape, new Vector3(6f, 1.5f, -5f), Quaternion.Identity);
        var pillar = world.AddStaticShape(sharedPillarShape, new Vector3(-6f, 1.5f, -5f));

        Require(world.Raycast(new Vector3(0f, 1.5f, 0f), -Vector3.UnitZ, 10f, out _), "Raycast hits first shared-box instance");
        Require(world.Raycast(new Vector3(6f, 1.5f, 0f), -Vector3.UnitZ, 10f, out _), "Raycast hits second shared-box instance");
        Require(world.Raycast(new Vector3(-6f, 1.5f, 0f), -Vector3.UnitZ, 10f, out _), "Raycast hits shared-capsule pillar");

        RequireThrows<InvalidOperationException>(() => world.ReleaseSharedShape(sharedWallShape),
            "Shared shape cannot be released while static colliders still reference it");

        world.RemoveStatic(wallA);
        Require(!world.Raycast(new Vector3(0f, 1.5f, 0f), -Vector3.UnitZ, 10f, out _), "Removed first static instance clears its space");
        Require(world.Raycast(new Vector3(6f, 1.5f, 0f), -Vector3.UnitZ, 10f, out _),
            "Removing one shared-shape static instance preserves sibling static colliders");

        world.RemoveStatic(wallB);
        world.RemoveStatic(pillar);
        world.ReleaseSharedShape(sharedWallShape);
        world.ReleaseSharedShape(sharedPillarShape);
        Require(world.SharedShapeCount == 0, "Shared shapes release cleanly once all static references are removed");
        RequireArgumentException(() => world.ReleaseSharedShape(sharedWallShape), "Double release of shared shape throws");
    }

    public static void ValidateVolumetricTriggersWithoutPhysicalResponse()
    {
        using var world = new PhysicsWorld(new Vector3(0, -9.81f, 0));
        world.AddStaticBox(new Vector3(60f, 1f, 60f), new Vector3(0f, -0.5f, 0f));

        var firstTrigger = world.AddStaticBoxTrigger(
            new Vector3(4f, 4f, 4f),
            new Vector3(0f, 2f, 0f),
            TriggerZoneKind.Zone1,
            userTag: 101);

        var secondZoneShape = world.RegisterSharedBoxShape(new Vector3(3f, 3f, 3f));
        var secondZoneTrigger = world.AddStaticShapeTrigger(
            secondZoneShape,
            new Vector3(12f, 1.5f, 0f),
            TriggerZoneKind.Zone2,
            userTag: 202);

        // Default raycast ignores volumetric triggers, while Trigger-masked raycast finds them.
        Require(!world.Raycast(new Vector3(0f, 2f, 10f), -Vector3.UnitZ, 20f, out _),
            "Default raycasts pass through volumetric triggers");
        Require(world.Raycast(new Vector3(0f, 2f, 10f), -Vector3.UnitZ, 20f, CollisionLayer.Trigger, out _),
            "Trigger-masked raycasts detect volumetric triggers");

        // Dynamic box falls straight through the first trigger without being slowed or deflected.
        var fallingBox = world.AddDynamicBox(new Vector3(0.5f, 0.5f, 0.5f), new Vector3(0f, 5f, 0f), mass: 2f);
        var events = new TriggerOverlapEvent[16];
        var sawBodyInTrigger = false;
        const float dt = 1f / 60f;
        for (var i = 0; i < 90; i++)
        {
            world.Step(dt);
            var count = world.FillTriggerEvents(events);
            for (var e = 0; e < count; e++)
            {
                if (events[e].TriggerStaticId == firstTrigger && events[e].Body == fallingBox &&
                    events[e].ZoneKind == TriggerZoneKind.Zone1 && events[e].UserTag == 101)
                {
                    sawBodyInTrigger = true;
                }
            }
        }
        var boxRest = world.GetBodyState(fallingBox);
        Require(sawBodyInTrigger, "Falling dynamic body registers TriggerOverlapEvent while passing through volumetric trigger");
        Require(MathF.Abs(boxRest.Position.Y - 0.25f) < 0.05f && MathF.Abs(boxRest.Position.X) < 0.01f,
            $"Volumetric trigger applies zero physical push or resistance to dynamic bodies (rest={boxRest})");

        // CharacterController walks straight through the trigger boundary and remains inside without obstruction.
        var charSettings = new CharacterControllerSettings
        {
            Radius = 0.35f,
            Height = 1.80f,
            EnableCharacterContacts = true
        };
        using var character = new CharacterController(world, charSettings, new Vector3(12f, 0f, -5f));
        var sawCharInSecondZoneZone = false;
        for (var i = 0; i < 120; i++)
        {
            var velocity = new Vector2(0f, 5f);
            character.Step(new CharacterInput(velocity), dt);
            world.Step(dt);
            var count = world.FillTriggerEvents(events);
            for (var e = 0; e < count; e++)
            {
                if (events[e].TriggerStaticId == secondZoneTrigger && events[e].IsCharacter &&
                    events[e].Character == character && events[e].ZoneKind == TriggerZoneKind.Zone2 && events[e].UserTag == 202)
                {
                    sawCharInSecondZoneZone = true;
                }
            }
        }
        Require(sawCharInSecondZoneZone, "Opted-in CharacterController detects volumetric trigger overlap without blocking sweeps");
        Require(character.State.Position.Z > 4.5f,
            $"CharacterController walks unimpeded across the entire trigger zone (Z={character.State.Position.Z:F2})");

        // Stationary character parked inside trigger continues firing overlap events and hot loop allocates 0 bytes.
        character.Teleport(new Vector3(12f, 0f, 0f));
        for (var warmup = 0; warmup < 8; warmup++)
        {
            character.Step(default, dt);
            world.Step(dt);
            _ = world.FillTriggerEvents(events);
        }

        var stationaryHitCount = 0;
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var step = 0; step < 200; step++)
        {
            character.Step(default, dt);
            world.Step(dt);
            var count = world.FillTriggerEvents(events);
            for (var e = 0; e < count; e++)
            {
                if (events[e].TriggerStaticId == secondZoneTrigger && events[e].Character == character)
                    stationaryHitCount++;
            }
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        Require(stationaryHitCount == 200,
            $"Stationary character inside trigger must report overlap every step (got {stationaryHitCount}/200)");
        Require(allocated == 0,
            $"PhysicsWorld.Step + ThreadDispatcher + FillTriggerEvents must allocate 0 bytes on hot thread (allocated {allocated} bytes)");
    }

    public static void ValidateSettlingPopulationAllocations()
    {
        const float dt = 1f / 60f;
        using var world = new PhysicsWorld(new Vector3(0, -9.81f, 0), workerThreadCount: 1);
        world.AddStaticBox(new Vector3(60f, 1f, 60f), new Vector3(0f, -0.5f, 0f));
        var bodies = new PhysicsBodyId[48];
        static Vector3 Start(int i) => new(2 * (i % 8), 1 + i * 0.5f, 2 * (i / 8));
        for (var i = 0; i < bodies.Length; ++i)
            bodies[i] = world.AddDynamicBox(Vector3.One, Start(i), 1f);

        // Exercise both landing and sleeping before replaying the same staggered population.
        for (var step = 0; step < 360; ++step)
            world.Step(dt);
        for (var i = 0; i < bodies.Length; ++i)
            world.SetBodyPose(bodies[i], Start(i), Quaternion.Identity, resetVelocity: true);
        for (var step = 0; step < 60; ++step)
            world.Step(dt);
        Require(world.IsBodyAwake(bodies[^1]) && world.GetBodyState(bodies[^1]).Position.Y > 1f,
            "The measured interval must include airborne bodies");
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var step = 0; step < 300; ++step)
            world.Step(dt);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Require(allocated == 0, $"Staggered landings and sleeping islands allocated {allocated} bytes");
        foreach (var body in bodies)
            Require(Math.Abs(world.GetBodyState(body).Position.Y - 0.5f) < 0.05f, "Every box must settle on the floor");
    }

    public static void ValidateSleepingBodiesKeepTriggerOverlaps()
    {
        const float dt = 1f / 60f;
        var events = new TriggerOverlapEvent[16];
        using var world = new PhysicsWorld(new Vector3(0, -9.81f, 0));
        world.AddStaticBox(new Vector3(60f, 1f, 60f), new Vector3(0f, -0.5f, 0f));
        var trigger = world.AddStaticBoxTrigger(new Vector3(4f, 4f, 4f), new Vector3(0f, 2f, 0f),
            TriggerZoneKind.Zone1, userTag: 7);

        // A body that settles and falls asleep inside a trigger keeps reporting its overlap on every step.
        var resting = world.AddDynamicBox(new Vector3(0.5f, 0.5f, 0.5f), new Vector3(0f, 1f, 0f), mass: 2f);
        var reported = 0;
        for (var step = 0; step < 400; step++)
        {
            world.Step(dt);
            if (step >= 200)
                reported += CountBodyEvents(world, events, trigger, resting);
        }
        Require(reported == 200, $"A resting body that fell asleep inside a trigger reports overlap every step (got {reported}/200)");

        // The same holds across a long sleep and with no per-step allocation.
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        reported = 0;
        for (var step = 0; step < 300; step++)
        {
            world.Step(dt);
            reported += CountBodyEvents(world, events, trigger, resting);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        Require(reported == 300, $"A sleeping body keeps reporting overlap (got {reported}/300)");
        Require(allocated == 0, $"Carrying sleeping trigger overlaps must allocate 0 bytes (allocated {allocated} bytes)");

        // A trigger placed over an already sleeping body reports it.
        var lateTrigger = world.AddStaticBoxTrigger(new Vector3(4f, 4f, 4f), new Vector3(0f, 2f, 0f),
            TriggerZoneKind.Zone3, userTag: 8);
        reported = 0;
        for (var step = 0; step < 300; step++)
        {
            world.Step(dt);
            reported += CountBodyEvents(world, events, lateTrigger, resting);
        }
        Require(reported == 300, $"A trigger added over a sleeping body reports it every step (got {reported}/300)");

        // Removing the trigger or the body ends the overlap even though the body is asleep.
        world.RemoveStatic(lateTrigger);
        for (var step = 0; step < 3; step++)
        {
            world.Step(dt);
            Require(CountBodyEvents(world, events, lateTrigger, resting) == 0, "A removed trigger reports no overlap");
        }

        world.RemoveBody(resting);
        for (var step = 0; step < 3; step++)
        {
            world.Step(dt);
            Require(world.FillTriggerEvents(events) == 0, "A removed sleeping body reports no overlap");
        }

        // A sleeping body knocked out of the trigger stops reporting once it leaves.
        var leaving = world.AddDynamicBox(new Vector3(0.5f, 0.5f, 0.5f), new Vector3(0f, 1f, 0f), mass: 2f);
        for (var step = 0; step < 400; step++)
            world.Step(dt);
        world.ApplyLinearImpulse(leaving, new Vector3(40f, 0f, 0f));
        for (var step = 0; step < 240; step++)
            world.Step(dt);
        Require(world.GetBodyState(leaving).Position.X > 3f, "The impulse carries the body out of the trigger");
        for (var step = 0; step < 60; step++)
        {
            world.Step(dt);
            Require(CountBodyEvents(world, events, trigger, leaving) == 0, "A body that left the trigger stops reporting overlap");
        }
    }

    private static int CountBodyEvents(PhysicsWorld world, TriggerOverlapEvent[] events, PhysicsStaticId trigger, PhysicsBodyId body)
    {
        var matches = 0;
        var count = world.FillTriggerEvents(events);
        for (var i = 0; i < count; i++)
        {
            if (events[i].TriggerStaticId == trigger && events[i].Body == body)
                matches++;
        }

        return matches;
    }

    private static BoxSweepHit RequireHit(BoundingBox3 moving, Vector3 displacement, BoundingBox3 obstacle,
        float fraction, Vector3 normal, string scenario, bool startsOverlapping = false)
    {
        Require(BoxSweep.TryHit(moving, displacement, obstacle, out var hit), $"{scenario} (expected an impact)");
        Require(hit.Fraction is >= 0 and <= 1 && MathF.Abs(hit.Fraction - fraction) <= 1e-6f &&
                hit.Normal == normal && hit.StartsOverlapping == startsOverlapping,
            $"{scenario} (expected fraction {fraction}, normal {normal}, initial overlap {startsOverlapping}; got {hit})");
        return hit;
    }

    private static void RequireMiss(BoundingBox3 moving, Vector3 displacement, BoundingBox3 obstacle, string scenario) =>
        Require(!BoxSweep.TryHit(moving, displacement, obstacle, out var hit), $"{scenario} (unexpected impact {hit})");

    private static void RequireArgumentException(Action action, string scenario) => RequireThrows<ArgumentException>(action, scenario);

    private static void RequireThrows<TException>(Action action, string scenario) where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }

        throw new InvalidOperationException($"{scenario} (expected {typeof(TException).Name})");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
