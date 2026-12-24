using Smoke.Graphics.Abstractions;
using Smoke.Physics;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Smoke.Vehicles;

public enum VehicleImpactZone : byte { Front, Rear, LeftSide, RightSide, Roof, Underbody }
public enum VehicleOperationalState : byte { Operational, Impaired, InoperableWreck }
public enum VehicleTireStatus : byte { Inflated, Punctured, Blown }
public enum VehiclePartStatus : byte { Intact, LooseBent, DetachedOrShattered }
public enum VehiclePart : byte
{
    FrontBumper, RearBumper, Hood, LeftDoor, RightDoor, Grille, LeftHeadlight, RightHeadlight,
    Windshield, LeftMirror, RightMirror
}

public enum VehicleWearSurface : byte { Asphalt, Dirt, Mud, Sand, Rocky }

public struct VehicleZoneDamage
{
    public float Damage01;
    public float MudDust01;
    public float BloodDebris01;
    public Vector3 DentPoint;
    public Vector3 DentInward;
}

[InlineArray(6)]
public struct VehicleZoneBuffer { private VehicleZoneDamage _first; }

public struct VehicleDetachablePartState
{
    public VehicleImpactZone Zone;
    public float Integrity01;
    public int VisualNode;
    public readonly VehiclePartStatus Status => Integrity01 <= 0f ? VehiclePartStatus.DetachedOrShattered
        : Integrity01 < 0.55f ? VehiclePartStatus.LooseBent : VehiclePartStatus.Intact;
}

[InlineArray(11)]
public struct VehiclePartBuffer { private VehicleDetachablePartState _first; }

public struct VehicleWheelDamage
{
    public float Tire01;
    public float Pressure01;
    public float Suspension01;
    public float ToeRadians;
    public float BloodDebris01;

    public readonly VehicleTireStatus TireStatus => Pressure01 <= 0.05f ? VehicleTireStatus.Blown
        : Pressure01 < 0.7f ? VehicleTireStatus.Punctured : VehicleTireStatus.Inflated;
}

[InlineArray(VehicleController.WheelCount)]
public struct VehicleWheelDamageBuffer { private VehicleWheelDamage _first; }

public struct VehicleSubsystemsState
{
    public float Engine01;
    public float Radiator01;
    public float Coolant01;
    public float EngineTemperatureC;
    public float Transmission01;
    public float FuelTank01;
    public float FuelLiters;
    public float FuelCapacityLiters;
    public float Battery01;
    public float BatteryCharge01;
    public VehicleWheelDamageBuffer Wheels;

    public readonly float FuelLeakLitersPerSecond => MathF.Max(0f, 0.55f - FuelTank01) * 0.65f;
    public readonly float CoolantLeakPerSecond => MathF.Max(0f, 0.7f - Radiator01) * 0.035f;
    public readonly float CoolingEfficiency => Radiator01 * Coolant01;
    public readonly bool CanStart => Battery01 * BatteryCharge01 >= 0.08f;
    public readonly bool IsLeavingFlammableTrail => FuelLiters > 0f && FuelLeakLitersPerSecond > 0f;
    public readonly float MisfireProbability => MathF.Max(0f, 0.20f - Engine01) * 0.45f;
    public readonly float GearLossProbability => MathF.Max(0f, 0.20f - Transmission01) * 0.45f;
    public readonly float MaxPower01 =>
        float.Lerp(0.82f, 1f, Math.Clamp(Engine01 / 0.25f, 0f, 1f)) *
        float.Lerp(0.88f, 1f, Math.Clamp(Transmission01 / 0.25f, 0f, 1f)) *
        (1f - Math.Clamp((EngineTemperatureC - 115f) / 50f, 0f, 0.12f));
}

public struct VehicleDamageState
{
    public float Structure01;
    public VehicleOperationalState Operation;
    public int ActiveWheelCount;
    public float WindshieldBloodDebris01;
    public VehicleZoneBuffer Zones;
    public VehicleSubsystemsState Subsystems;
    public VehiclePartBuffer Parts;
    public MeshDeformationLattice Lattice;

    public readonly bool HasHeavyEngineSmoke =>
        Operation == VehicleOperationalState.InoperableWreck || Structure01 <= 0.30f;

    public readonly bool HasRadiatorSteam =>
        !HasHeavyEngineSmoke && Structure01 <= 0.50f && Subsystems.Radiator01 < 0.35f && Subsystems.Coolant01 > 0.02f;

    public static VehicleDamageState Create(float capacity, float fuel, float engine = 1f,
        int activeWheelCount = VehicleController.WheelCount)
    {
        var wheelCount = Math.Clamp(activeWheelCount, 1, VehicleController.WheelCount);
        var health = Math.Clamp(engine, 0f, 1f);
        var state = new VehicleDamageState
        {
            Structure01 = health,
            ActiveWheelCount = wheelCount,
            Subsystems = new VehicleSubsystemsState
            {
                Engine01 = health,
                Radiator01 = 1f,
                Coolant01 = 1f,
                EngineTemperatureC = 24f,
                Transmission01 = 1f,
                FuelTank01 = 1f,
                FuelCapacityLiters = capacity,
                FuelLiters = fuel,
                Battery01 = 1f,
                BatteryCharge01 = 1f
            }
        };
        for (var wheel = 0; wheel < VehicleController.WheelCount; wheel++)
            state.Subsystems.Wheels[wheel] = new VehicleWheelDamage { Tire01 = 1f, Pressure01 = 1f, Suspension01 = 1f };
        for (var part = 0; part < 11; part++)
            state.Parts[part] = new VehicleDetachablePartState
            {
                Zone = VehicleDamageSimulator.PartZone((VehiclePart)part),
                Integrity01 = 1f,
                VisualNode = -1
            };
        VehicleDamageSimulator.RefreshOperation(ref state);
        return state;
    }
}
