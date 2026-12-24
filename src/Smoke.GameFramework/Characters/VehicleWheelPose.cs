namespace Smoke.Characters;

/// <summary>Interpolates presentation samples, taking the shortest path around the spin axis.</summary>
public readonly record struct VehicleWheelPose(float SuspensionLength, float SteerAngleRadians, float SpinAngleRadians)
{
    public static VehicleWheelPose Interpolate(in VehicleWheelPose previous, in VehicleWheelPose current, float alpha) =>
        new(previous.SuspensionLength + (current.SuspensionLength - previous.SuspensionLength) * alpha,
            previous.SteerAngleRadians + (current.SteerAngleRadians - previous.SteerAngleRadians) * alpha,
            previous.SpinAngleRadians + WrapAngleDelta(current.SpinAngleRadians - previous.SpinAngleRadians) * alpha);

    private static float WrapAngleDelta(float deltaRadians)
    {
        const float TwoPi = MathF.PI * 2f;
        deltaRadians %= TwoPi;
        if (deltaRadians > MathF.PI)
            deltaRadians -= TwoPi;
        else if (deltaRadians < -MathF.PI)
            deltaRadians += TwoPi;
        return deltaRadians;
    }
}
