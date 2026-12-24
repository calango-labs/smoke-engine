using Smoke.Extensions;

namespace Smoke.Vehicles;

/// <summary>Diagnosable mechanical subsystems of a ground vehicle.</summary>
public enum VehicleComponentKind : byte
{
    Radiator = 0,
    Battery = 1,
    Tires = 2
}

/// <summary>Immutable field inspection snapshot of a vehicle's mechanical health.</summary>
public readonly record struct VehicleDiagnosticReport(
    float RadiatorCondition01,
    float BatteryCondition01,
    float TireCondition01,
    float EngineTemperatureC,
    float FuelPercent01,
    bool IsOverheating,
    bool CanStartEngine,
    VehicleComponentKind LowestComponent);

/// <summary>
/// Allocation-free mechanical health tracker for radiator thermal load, battery charge/drain,
/// and tire abrasion.
/// </summary>
public struct VehicleMechanicalHealth
{
    public const float OverheatThresholdC = 108f;
    public const float MinBatteryToStart01 = 0.08f;

    public float RadiatorCondition01 { get; private set; }
    public float BatteryCondition01 { get; private set; }
    public float TireCondition01 { get; private set; }
    public float EngineTemperatureC { get; private set; }

    public readonly bool IsOverheating => EngineTemperatureC >= OverheatThresholdC;
    public readonly bool CanStartEngine => BatteryCondition01 >= MinBatteryToStart01;

    public static VehicleMechanicalHealth Create(
        float radiator = 1f,
        float battery = 1f,
        float tires = 1f,
        float ambientTempC = 24f)
    {
        ArgumentOutOfRangeException.ThrowIfNotNormalized(radiator);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(battery);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(tires);
        ArgumentOutOfRangeException.ThrowIfNotFinite(ambientTempC);

        return new VehicleMechanicalHealth
        {
            RadiatorCondition01 = radiator,
            BatteryCondition01 = battery,
            TireCondition01 = tires,
            EngineTemperatureC = Math.Clamp(ambientTempC, -20f, 140f)
        };
    }

    /// <summary>
    /// Steps engine temperature, battery charge/drain, and tire wear; returns engine wear induced by overheating.
    /// </summary>
    public float Step(
        float deltaSeconds,
        bool engineRunning,
        float throttle01,
        bool headlightsOn,
        float ambientTempC,
        float distanceMeters,
        float surfaceWearMultiplier)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaSeconds);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(throttle01);
        ArgumentOutOfRangeException.ThrowIfNotFinite(ambientTempC);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(distanceMeters);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(surfaceWearMultiplier);

        if (deltaSeconds <= 0f)
            return 0f;

        if (distanceMeters > 0f && surfaceWearMultiplier > 0f)
        {
            const float baseTireWearPerMeter = 0.00008f;
            TireCondition01 = MathF.Max(0f, TireCondition01 - distanceMeters * baseTireWearPerMeter * surfaceWearMultiplier);
        }

        if (engineRunning)
        {
            BatteryCondition01 = MathF.Min(1f, BatteryCondition01 + deltaSeconds * 0.012f);

            var coolingEfficiency = float.Lerp(0.28f, 1.0f, RadiatorCondition01);
            var targetTemp = 86f + throttle01 * 18f + (1f - coolingEfficiency) * 42f;
            var rate = EngineTemperatureC < targetTemp ? 0.22f : 0.10f;
            EngineTemperatureC = float.Lerp(EngineTemperatureC, targetTemp, Math.Clamp(deltaSeconds * rate, 0f, 1f));
        }
        else
        {
            if (headlightsOn)
                BatteryCondition01 = MathF.Max(0f, BatteryCondition01 - deltaSeconds * 0.0045f);

            EngineTemperatureC = float.Lerp(EngineTemperatureC, ambientTempC, Math.Clamp(deltaSeconds * 0.08f, 0f, 1f));
        }

        if (!IsOverheating)
            return 0f;

        var overheatSeverity = Math.Clamp((EngineTemperatureC - OverheatThresholdC) / 24f, 0.1f, 1f);
        return deltaSeconds * 0.008f * overheatSeverity;
    }

    public void DamageComponent(VehicleComponentKind kind, float amount01)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(amount01);
        if (amount01 <= 0f)
            return;

        switch (kind)
        {
            case VehicleComponentKind.Radiator:
                RadiatorCondition01 = MathF.Max(0f, RadiatorCondition01 - amount01);
                break;
            case VehicleComponentKind.Battery:
                BatteryCondition01 = MathF.Max(0f, BatteryCondition01 - amount01);
                break;
            case VehicleComponentKind.Tires:
                TireCondition01 = MathF.Max(0f, TireCondition01 - amount01);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }

    public bool TryRepairComponent(VehicleComponentKind kind, float restoreAmount01)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(restoreAmount01);

        switch (kind)
        {
            case VehicleComponentKind.Radiator:
                if (RadiatorCondition01 >= 0.999f)
                    return false;
                RadiatorCondition01 = MathF.Min(1f, RadiatorCondition01 + restoreAmount01);
                return true;
            case VehicleComponentKind.Battery:
                if (BatteryCondition01 >= 0.999f)
                    return false;
                BatteryCondition01 = MathF.Min(1f, BatteryCondition01 + restoreAmount01);
                return true;
            case VehicleComponentKind.Tires:
                if (TireCondition01 >= 0.999f)
                    return false;
                TireCondition01 = MathF.Min(1f, TireCondition01 + restoreAmount01);
                return true;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }

    public readonly VehicleDiagnosticReport Inspect(float fuelPercent01)
    {
        ArgumentOutOfRangeException.ThrowIfNotNormalized(fuelPercent01);

        var lowest = VehicleComponentKind.Radiator;
        var lowestValue = RadiatorCondition01;
        if (BatteryCondition01 < lowestValue)
        {
            lowest = VehicleComponentKind.Battery;
            lowestValue = BatteryCondition01;
        }
        if (TireCondition01 < lowestValue)
            lowest = VehicleComponentKind.Tires;

        return new VehicleDiagnosticReport(
            RadiatorCondition01,
            BatteryCondition01,
            TireCondition01,
            EngineTemperatureC,
            fuelPercent01,
            IsOverheating,
            CanStartEngine,
            lowest);
    }
}

/// <summary>Stateless helper for hose fuel siphoning between tanks and containers.</summary>
public static class FuelSiphonTransfer
{
    public static bool TryTransfer(
        ref float sourceFuelLiters,
        ref float destinationFuelLiters,
        float destinationCapacityLiters,
        float deltaSeconds,
        float flowRateLitersPerSecond,
        out float transferredLiters)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(sourceFuelLiters);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(destinationFuelLiters);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(destinationCapacityLiters);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaSeconds);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(flowRateLitersPerSecond);

        transferredLiters = 0f;
        if (deltaSeconds <= 0f || sourceFuelLiters <= 0.001f || destinationFuelLiters >= destinationCapacityLiters - 0.001f)
            return false;

        var maxTransfer = flowRateLitersPerSecond * deltaSeconds;
        var remainingCapacity = destinationCapacityLiters - destinationFuelLiters;
        transferredLiters = MathF.Min(sourceFuelLiters, MathF.Min(remainingCapacity, maxTransfer));
        if (transferredLiters <= 1e-4f)
        {
            transferredLiters = 0f;
            return false;
        }

        sourceFuelLiters = MathF.Max(0f, sourceFuelLiters - transferredLiters);
        destinationFuelLiters = MathF.Min(destinationCapacityLiters, destinationFuelLiters + transferredLiters);
        return true;
    }
}
