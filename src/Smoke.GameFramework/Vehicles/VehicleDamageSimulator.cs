using Smoke.Physics;
using System.Numerics;

namespace Smoke.Vehicles;

public readonly record struct VehicleImpactOutcome(
    VehicleImpactZone Zone, float OccupantTrauma01, float CharacterDamage01, Vector3 CharacterImpulse,
    float NoiseRadius, float ChassisReactionImpulse, ushort NewlyDetachedParts);

/// <summary>Fixed-step mechanical damage and wear, using chassis-local contacts and normalized component health.</summary>
public static class VehicleDamageSimulator
{
    public static VehicleImpactZone ResolveZone(Vector3 point, Vector3 outwardNormal, Vector3 halfSize)
    {
        var normal = Vector3.Abs(outwardNormal);
        var face = point / halfSize;
        var weights = normal * 2f + Vector3.Abs(face);
        if (weights.Z >= weights.X && weights.Z >= weights.Y)
            return FaceSign(outwardNormal.Z, face.Z) < 0f ? VehicleImpactZone.Front : VehicleImpactZone.Rear;
        if (weights.X >= weights.Y)
            return FaceSign(outwardNormal.X, face.X) < 0f ? VehicleImpactZone.LeftSide : VehicleImpactZone.RightSide;
        return FaceSign(outwardNormal.Y, face.Y) < 0f ? VehicleImpactZone.Underbody : VehicleImpactZone.Roof;
    }

    private static float FaceSign(float normal, float point) => MathF.Abs(normal) >= 0.35f ? normal : point;

    public static VehicleImpactZone PartZone(VehiclePart part) => part switch
    {
        VehiclePart.RearBumper => VehicleImpactZone.Rear,
        VehiclePart.LeftDoor or VehiclePart.LeftMirror => VehicleImpactZone.LeftSide,
        VehiclePart.RightDoor or VehiclePart.RightMirror => VehicleImpactZone.RightSide,
        _ => VehicleImpactZone.Front
    };

    private static Vector3 PartPosition(VehiclePart part) => part switch
    {
        VehiclePart.FrontBumper => new(0f, -0.65f, -1f),
        VehiclePart.RearBumper => new(0f, -0.65f, 1f),
        VehiclePart.Hood => new(0f, 0.65f, -0.72f),
        VehiclePart.LeftDoor => new(-1f, 0f, -0.15f),
        VehiclePart.RightDoor => new(1f, 0f, -0.15f),
        VehiclePart.LeftMirror => new(-1f, 0.75f, -0.42f),
        VehiclePart.RightMirror => new(1f, 0.75f, -0.42f),
        VehiclePart.LeftHeadlight => new(-0.75f, 0f, -1f),
        VehiclePart.RightHeadlight => new(0.75f, 0f, -1f),
        VehiclePart.Windshield => new(0f, 0.9f, -0.42f),
        _ => new(0f, 0.1f, -1f)
    };

    public static VehicleImpactOutcome Impact(ref VehicleDamageState state, in VehicleContact contact,
        VehicleController chassis, ushort installedParts = ushort.MaxValue)
    {
        var halfSize = chassis.Settings.ChassisSize * 0.5f;
        var zone = ResolveZone(contact.LocalPoint, contact.LocalOutwardNormal, halfSize);
        var speed = contact.ClosingSpeed;
        var isCharacter = contact.Resistance == VehicleContactResistance.Character;
        var isLight = contact.Resistance == VehicleContactResistance.PassThroughLight;
        var normalizedImpulse = contact.EstimatedImpulse / chassis.Settings.ChassisMassKg;
        var specificEnergy = 0.5f * normalizedImpulse * speed;
        var scale = contact.Resistance == VehicleContactResistance.DestructibleMedium ? 0.55f : 1f;
        var severity = isLight ? Math.Clamp(speed * 0.0005f, 0f, 0.008f)
            : isCharacter ? Math.Clamp(specificEnergy / 220f, 0f, 0.10f)
            : Math.Clamp((specificEnergy - 10f) / 165f * scale, 0f, 1.8f);

        ref var surface = ref state.Zones[(int)zone];
        if (isLight)
        {
            surface.MudDust01 = Unit(surface.MudDust01 + severity * 4f);
            return new(zone, 0f, 0f, default, 0f, chassis.Settings.ChassisMassKg * severity * 5f, 0);
        }

        var crushed = zone == VehicleImpactZone.Underbody || contact.LocalPoint.Y < -halfSize.Y * 0.65f;
        var characterDamage = isCharacter ? Unit((speed - 3f) / (crushed ? 7f : 12f)) : 0f;
        var characterImpulse = isCharacter ? contact.WorldOutwardNormal * contact.EstimatedImpulse : Vector3.Zero;
        if (isCharacter)
        {
            surface.BloodDebris01 = Unit(surface.BloodDebris01 + characterDamage * 0.24f);
            if (zone == VehicleImpactZone.Front)
                state.WindshieldBloodDebris01 = Unit(state.WindshieldBloodDebris01 + characterDamage * 0.09f);
            if (zone == VehicleImpactZone.Front || crushed)
            {
                ref var stainedWheel = ref state.Subsystems.Wheels[ClosestWheel(chassis, contact.LocalPoint)];
                stainedWheel.BloodDebris01 = Unit(stainedWheel.BloodDebris01 + characterDamage * 0.20f);
            }
            if (crushed)
                state.Zones[(int)VehicleImpactZone.Underbody].BloodDebris01 =
                    Unit(state.Zones[(int)VehicleImpactZone.Underbody].BloodDebris01 + characterDamage * 0.14f);
        }

        if (severity > 0f)
        {
            surface.Damage01 = Unit(surface.Damage01 + severity);
            surface.DentPoint = contact.LocalPoint;
            surface.DentInward = -contact.LocalOutwardNormal;
            state.Structure01 = Unit(state.Structure01 - severity * 0.09f);
            VehicleDeformationLattice.ApplyImpact(
                ref state.Lattice, contact.LocalPoint, -contact.LocalOutwardNormal, halfSize, severity);
        }

        ref var systems = ref state.Subsystems;
        systems.Engine01 = state.Structure01;
        if (zone == VehicleImpactZone.Front)
        {
            systems.Radiator01 = Unit(systems.Radiator01 - severity * 0.35f);
            systems.Battery01 = Unit(systems.Battery01 - severity * 0.07f);
        }
        if (zone is VehicleImpactZone.Underbody or VehicleImpactZone.LeftSide or VehicleImpactZone.RightSide or VehicleImpactZone.Rear)
        {
            systems.Transmission01 = Unit(systems.Transmission01 - severity * 0.09f);
            systems.FuelTank01 = Unit(systems.FuelTank01 - severity * (zone == VehicleImpactZone.Underbody ? 0.34f : 0.26f));
            var wheel = ClosestWheel(chassis, contact.LocalPoint);
            ref var damagedWheel = ref systems.Wheels[wheel];
            damagedWheel.Suspension01 = Unit(damagedWheel.Suspension01 - severity * 0.22f);
            damagedWheel.Tire01 = Unit(damagedWheel.Tire01 - severity * 0.16f);
            damagedWheel.Pressure01 = Unit(damagedWheel.Pressure01 - severity * 0.22f);
            var pullSign = chassis.LocalWheelOffset(wheel).X < 0f ? 1f : -1f;
            damagedWheel.ToeRadians = Math.Clamp(damagedWheel.ToeRadians + pullSign * severity * 0.04f, -0.16f, 0.16f);
        }

        ushort detached = 0;
        if (severity > 0f)
        {
            var normalizedPoint = contact.LocalPoint / halfSize;
            for (var index = 0; index < 11; index++)
            {
                ref var part = ref state.Parts[index];
                var kind = (VehiclePart)index;
                var frontRoofContact = zone == VehicleImpactZone.Roof && normalizedPoint.Z < 0f &&
                    kind is VehiclePart.Hood or VehiclePart.Windshield;
                if ((installedParts & (1 << index)) == 0 ||
                    (part.Zone != zone && !frontRoofContact) || part.Integrity01 <= 0f)
                    continue;
                var location = installedParts == 1 << (int)VehiclePart.LeftHeadlight
                    ? new Vector3(0f, .75f, -.66f) : PartPosition(kind);
                var proximity = Unit(1f - Vector3.Distance(normalizedPoint, location) / 1.7f);
                if (zone == VehicleImpactZone.Front && !isCharacter && kind is VehiclePart.Windshield or VehiclePart.Hood)
                {
                    // A hard front collision distorts the cowl and panel mounts beyond the contact point.
                    var cowlShock = Unit((severity - .4f) / 1.4f) * (1f - .35f * Unit(MathF.Abs(normalizedPoint.X)));
                    proximity = MathF.Max(proximity, cowlShock * (kind == VehiclePart.Windshield ? .48f : .44f));
                }
                if (installedParts == 1 << (int)VehiclePart.LeftHeadlight && zone == VehicleImpactZone.Front)
                    proximity = MathF.Max(proximity, Unit(severity - .25f) * .58f);
                var damageRate = kind is VehiclePart.Hood or VehiclePart.Grille or VehiclePart.FrontBumper or VehiclePart.RearBumper
                    ? 0.85f : 1.65f;
                part.Integrity01 = Unit(part.Integrity01 - severity * proximity * damageRate);
                if (part.Integrity01 <= 0f)
                    detached |= (ushort)(1 << index);
            }
        }

        RefreshOperation(ref state);
        var trauma = zone is VehicleImpactZone.Front or VehicleImpactZone.LeftSide or VehicleImpactZone.RightSide
            ? Unit((normalizedImpulse - 12f) / 16f) : 0f;
        return new(zone, trauma, characterDamage, characterImpulse,
            isCharacter ? Math.Clamp(4f + speed * 3.8f, 0f, 95f) : severity > 0.02f ? 12f + 45f * severity : 0f,
            isCharacter ? contact.EstimatedImpulse : 0f, detached);
    }

    private static int ClosestWheel(VehicleController chassis, Vector3 point)
    {
        var nearest = 0;
        var distance = float.PositiveInfinity;
        for (var wheel = 0; wheel < chassis.ActiveWheelCount; wheel++)
        {
            var candidate = Vector3.DistanceSquared(point, chassis.LocalWheelOffset(wheel));
            if (candidate < distance)
            {
                distance = candidate;
                nearest = wheel;
            }
        }
        return nearest;
    }

    public static void Step(ref VehicleDamageState state, float dt, bool running, float load01, float distance,
        VehicleWearSurface surface, bool lights, float ambientC = 24f)
    {
        var wear = surface switch
        {
            VehicleWearSurface.Dirt => 1.5f,
            VehicleWearSurface.Mud => 1.75f,
            VehicleWearSurface.Sand => 1.35f,
            VehicleWearSurface.Rocky => 3f,
            _ => 1f
        };
        ref var systems = ref state.Subsystems;
        var abrasion = distance * wear * (1f + load01 * 0.3f);
        var wheelCount = ResolveActiveWheelCount(in state);
        for (var wheel = 0; wheel < wheelCount; wheel++)
        {
            ref var condition = ref systems.Wheels[wheel];
            condition.Tire01 = Unit(condition.Tire01 - abrasion * 0.00008f);
            condition.Suspension01 = Unit(condition.Suspension01 - abrasion * 0.000035f);
            if (condition.TireStatus != VehicleTireStatus.Inflated || condition.Tire01 <= 0.1f)
                condition.Pressure01 = Unit(condition.Pressure01 - dt * 0.025f);
        }
        for (var zone = 0; zone < 6; zone++)
        {
            var exposure = zone == (int)VehicleImpactZone.Underbody ? 2f : zone == (int)VehicleImpactZone.Roof ? 0.3f : 1f;
            ref var finish = ref state.Zones[zone];
            finish.MudDust01 = Unit(finish.MudDust01 + abrasion * exposure * 0.0003f);
        }

        systems.FuelLiters = MathF.Max(0f, systems.FuelLiters - systems.FuelLeakLitersPerSecond * dt);
        systems.Coolant01 = Unit(systems.Coolant01 - systems.CoolantLeakPerSecond * dt);
        systems.BatteryCharge01 = Unit(systems.BatteryCharge01 + dt * (running ? 0.012f : lights ? -0.0045f : 0f));
        var targetC = running ? 86f + load01 * 18f + (1f - systems.CoolingEfficiency) * 52f : ambientC;
        systems.EngineTemperatureC = float.Lerp(systems.EngineTemperatureC, targetC, Unit(dt * (running ? 0.22f : 0.08f)));
        systems.Engine01 = state.Structure01;
        RefreshOperation(ref state);
    }

    public static void RefreshOperation(ref VehicleDamageState state)
    {
        ref var systems = ref state.Subsystems;
        systems.Engine01 = state.Structure01;
        if (state.Operation == VehicleOperationalState.InoperableWreck || state.Structure01 <= 0f)
            state.Operation = VehicleOperationalState.InoperableWreck;
        else
        {
            var wheelDamage = false;
            var wheelCount = ResolveActiveWheelCount(in state);
            for (var i = 0; i < wheelCount; i++)
                wheelDamage |= systems.Wheels[i].TireStatus != VehicleTireStatus.Inflated || systems.Wheels[i].Suspension01 < 0.65f;
            state.Operation = state.Structure01 < 0.72f || systems.Engine01 < 0.45f ||
                systems.Transmission01 < 0.6f || systems.EngineTemperatureC > 108f ||
                systems.IsLeavingFlammableTrail || wheelDamage ? VehicleOperationalState.Impaired : VehicleOperationalState.Operational;
        }
    }

    private static int ResolveActiveWheelCount(in VehicleDamageState state) =>
        state.ActiveWheelCount > 0 ? Math.Min(state.ActiveWheelCount, VehicleController.WheelCount) : VehicleController.WheelCount;

    public static VehicleWheelCondition WheelCondition(in VehicleWheelDamage wheel) => new(
        float.Lerp(0.55f, 1f, wheel.Pressure01) * float.Lerp(0.75f, 1f, wheel.Tire01),
        float.Lerp(0.65f, 1f, wheel.Suspension01), float.Lerp(0.70f, 1f, wheel.Suspension01),
        wheel.ToeRadians, (1f - wheel.Pressure01) * 0.06f, float.Lerp(0.82f, 1f, Math.Clamp(wheel.Pressure01 / 0.25f, 0f, 1f)));

    public static float SpeedLimitScale(in VehicleDamageState state)
    {
        if (state.Operation == VehicleOperationalState.InoperableWreck || state.Subsystems.FuelLiters <= 0.001f)
            return 0f;
        if (state.Structure01 <= 0.08f)
            return float.Lerp(0.20f, 0.30f, Math.Clamp(state.Structure01 / 0.08f, 0f, 1f));
        if (state.Structure01 < 0.25f)
            return float.Lerp(0.82f, 1f, Math.Clamp((state.Structure01 - 0.08f) / 0.17f, 0f, 1f));
        return 1f;
    }

    public static float DrivePower(in VehicleDamageState state, uint tick)
    {
        if (state.Operation == VehicleOperationalState.InoperableWreck || state.Subsystems.FuelLiters <= 0.001f)
            return 0f;
        var structureFactor = state.Structure01 <= 0.08f
            ? float.Lerp(0.24f, 0.38f, Math.Clamp(state.Structure01 / 0.08f, 0f, 1f))
            : state.Structure01 < 0.25f
                ? float.Lerp(0.85f, 1f, Math.Clamp((state.Structure01 - 0.08f) / 0.17f, 0f, 1f))
                : 1f;
        var phase = unchecked((tick / 5u + 1u) * 0x9E3779B9u);
        var sample = (phase >> 8) * (1f / 16777216f);
        var interrupted = sample < state.Subsystems.MisfireProbability + state.Subsystems.GearLossProbability;
        return state.Subsystems.MaxPower01 * structureFactor * (interrupted ? 0.82f : 1f);
    }

    private static float Unit(float value) => Math.Clamp(value, 0f, 1f);
}
