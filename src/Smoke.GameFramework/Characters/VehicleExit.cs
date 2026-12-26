using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.Characters;

/// <summary>Where the driver climbs out.</summary>
public enum VehicleExitSide : byte
{
    /// <summary>The driver's door (left, -X).</summary>
    Driver,

    /// <summary>Across the bench to the passenger door (right, +X), when the driver's side is blocked.</summary>
    Passenger,

    /// <summary>Over the tailgate, when both doors are blocked.</summary>
    Rear
}

/// <summary>Exit geometry in chassis space with the nose toward -Z and driver on -X.</summary>
public static class VehicleExit
{
    public static Vector3 SillLocal(Vector3 chassisSize, VehicleExitSide side) =>
        VehicleExitGeometry.Default.SillLocal(chassisSize, side);

    public static Vector3 StandLocal(Vector3 chassisSize, VehicleExitSide side) =>
        VehicleExitGeometry.Default.StandLocal(chassisSize, side);

    /// <summary>Yaw facing out of the door (radians, 0 faces -Z, positive turns left about +Y).</summary>
    public static float OutwardYaw(float vehicleYaw, VehicleExitSide side) => AngleMath.WrapAngle(side switch
    {
        VehicleExitSide.Passenger => vehicleYaw - MathF.PI * 0.5f,
        VehicleExitSide.Rear => vehicleYaw + MathF.PI,
        _ => vehicleYaw + MathF.PI * 0.5f
    });

    /// <summary>Yaw once clear: toward the front of the vehicle beside a door, away from it behind the tailgate.</summary>
    public static float StandYaw(float vehicleYaw, VehicleExitSide side) =>
        side == VehicleExitSide.Rear ? AngleMath.WrapAngle(vehicleYaw + MathF.PI) : AngleMath.WrapAngle(vehicleYaw);
}

/// <summary>Distances and anchor offsets in metres relative to the chassis centre.</summary>
public readonly record struct VehicleExitGeometry(
    float SeatZ, float FloorY, float SillOutsideMeters, float StandOutsideMeters, float RearLaneX)
{
    public static VehicleExitGeometry Default => new(-0.20f, -0.25f, 0.30f, 0.85f, -0.43f);

    public Vector3 SillLocal(Vector3 chassisSize, VehicleExitSide side) =>
        Position(chassisSize, side, SillOutsideMeters);

    public Vector3 StandLocal(Vector3 chassisSize, VehicleExitSide side) =>
        Position(chassisSize, side, StandOutsideMeters);

    private Vector3 Position(Vector3 size, VehicleExitSide side, float offset) => side switch
    {
        VehicleExitSide.Passenger => new(size.X * 0.5f + offset, FloorY, SeatZ),
        VehicleExitSide.Rear => new(RearLaneX, FloorY, size.Z * 0.5f + offset),
        _ => new(-(size.X * 0.5f + offset), FloorY, SeatZ)
    };
}
