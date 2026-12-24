using System.Numerics;
using Smoke.Physics;

using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
world.Step(1f / 60f);
Console.WriteLine($"physics-empty-ok workers={world.WorkerThreadCount}");
