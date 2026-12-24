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

/// <summary>
/// How the driver leaves a vehicle. A driver does not teleport out of a moving vehicle: an exit request while the
/// vehicle moves brakes it to a stop first, and the driver then steps down through a door whose side is clear,
/// facing out of the door before turning toward the front of the vehicle. Geometry is in the chassis frame: centre
/// at the origin, nose toward -Z, driver on -X.
/// </summary>
public static class VehicleExit
{
    /// <summary>The driver only gets out below this speed; an earlier request brakes the vehicle until it is reached.</summary>
    public const float MaxExitSpeedMetersPerSecond = 1f;

    /// <summary>Door sides tried in order.</summary>
    public static ReadOnlySpan<VehicleExitSide> SidePreference => [VehicleExitSide.Driver, VehicleExitSide.Passenger, VehicleExitSide.Rear];

    // The driver sits a little ahead of the centre; feet start on the cab floor, just inside the door line.
    private const float SeatZ = -0.20f;
    private const float FloorY = -0.25f;
    private const float SillOutsideMeters = 0.30f;
    private const float StandOutsideMeters = 0.85f;
    private const float RearLaneX = -0.43f;

    /// <summary>Door sill the driver steps down from, in the chassis frame.</summary>
    public static Vector3 SillLocal(Vector3 chassisSize, VehicleExitSide side) => side switch
    {
        VehicleExitSide.Passenger => new Vector3(chassisSize.X * 0.5f + SillOutsideMeters, FloorY, SeatZ),
        VehicleExitSide.Rear => new Vector3(RearLaneX, FloorY, chassisSize.Z * 0.5f + SillOutsideMeters),
        _ => new Vector3(-(chassisSize.X * 0.5f + SillOutsideMeters), FloorY, SeatZ)
    };

    /// <summary>Where the driver stands once clear of the door, in the chassis frame (height is replaced by the ground).</summary>
    public static Vector3 StandLocal(Vector3 chassisSize, VehicleExitSide side) => side switch
    {
        VehicleExitSide.Passenger => new Vector3(chassisSize.X * 0.5f + StandOutsideMeters, FloorY, SeatZ),
        VehicleExitSide.Rear => new Vector3(RearLaneX, FloorY, chassisSize.Z * 0.5f + StandOutsideMeters),
        _ => new Vector3(-(chassisSize.X * 0.5f + StandOutsideMeters), FloorY, SeatZ)
    };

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
