using System.Numerics;

namespace Smoke.Physics;

public readonly record struct PhysicsBodyState(
    Vector3 Position, Quaternion Orientation, Vector3 LinearVelocity, Vector3 AngularVelocity);
