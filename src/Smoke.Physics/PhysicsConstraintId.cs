namespace Smoke.Physics;

/// <summary>Generational handle identifying a solver constraint added to a <see cref="PhysicsWorld"/>.</summary>
public readonly record struct PhysicsConstraintId
{
    internal PhysicsConstraintId(int handle, long generation)
    {
        Handle = handle;
        Generation = generation;
    }

    internal int Handle { get; }
    private long Generation { get; }
    public bool IsValid => Generation != 0;
}

/// <summary>Spring frequency (Hz) and damping ratio controlling joint compliance.</summary>
public readonly record struct JointSpringSettings(float Frequency, float DampingRatio)
{
    /// <summary>Stiff spring suited for anatomical socket and angle-limit constraints.</summary>
    public static JointSpringSettings RigidJoint { get; } = new(30f, 1f);

    /// <summary>Compliant spring suited for muscle-driven angular servos.</summary>
    public static JointSpringSettings MuscleDefault { get; } = new(14f, 0.9f);
}

/// <summary>Speed and torque ceiling parameters for an angular servo motor.</summary>
public readonly record struct JointServoSettings(float MaximumSpeed, float BaseSpeed, float MaximumForce)
{
    /// <summary>Unbounded speed and force servo configuration.</summary>
    public static JointServoSettings Unlimited { get; } = new(float.MaxValue, 0f, float.MaxValue);
}
