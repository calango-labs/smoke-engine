using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.Combat;

/// <summary>
/// Second-order spring-damper driving procedural kickback and muzzle recovery without weapon-specific animations.
/// </summary>
public struct ProceduralRecoilSpring
{
    public float LinearStiffness;
    public float LinearDamping;
    public float AngularStiffness;
    public float AngularDamping;

    public Vector3 LinearOffset { get; private set; }
    public Vector3 LinearVelocity { get; private set; }
    public Vector3 AngularOffsetRadians { get; private set; }
    public Vector3 AngularVelocityRadians { get; private set; }

    public void ApplyImpulse(Vector3 linearKick, Vector3 angularKickRadians)
    {
        LinearVelocity += linearKick;
        AngularVelocityRadians += angularKickRadians;
    }

    public void Step(float simulationDeltaSeconds)
    {
        if (!float.IsFinite(simulationDeltaSeconds) || simulationDeltaSeconds <= 0f)
            return;

        // Exact analytical damped harmonic oscillator: unconditionally stable for any positive dt.
        var linearOffset = LinearOffset;
        var linearVelocity = LinearVelocity;
        SpringDamper.Step(ref linearOffset, ref linearVelocity, Vector3.Zero, LinearStiffness, LinearDamping, simulationDeltaSeconds);
        LinearOffset = linearOffset;
        LinearVelocity = linearVelocity;

        var angularOffset = AngularOffsetRadians;
        var angularVelocity = AngularVelocityRadians;
        SpringDamper.Step(ref angularOffset, ref angularVelocity, Vector3.Zero, AngularStiffness, AngularDamping, simulationDeltaSeconds);
        AngularOffsetRadians = angularOffset;
        AngularVelocityRadians = angularVelocity;
    }

    public void Reset()
    {
        LinearOffset = Vector3.Zero;
        LinearVelocity = Vector3.Zero;
        AngularOffsetRadians = Vector3.Zero;
        AngularVelocityRadians = Vector3.Zero;
    }

    public readonly Transform3 ToLocalTransform() => new(
        LinearOffset,
        Quaternion.CreateFromYawPitchRoll(AngularOffsetRadians.Y, AngularOffsetRadians.X, AngularOffsetRadians.Z),
        Vector3.One);
}
