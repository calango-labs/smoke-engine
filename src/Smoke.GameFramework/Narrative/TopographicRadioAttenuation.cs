using Smoke.Extensions;
using Smoke.Physics;
using System.Numerics;

namespace Smoke.Narrative;

/// <summary>Result of terrain diffraction and line-of-sight evaluation for shortwave radio reception.</summary>
public readonly record struct RadioSignalQuality(
    float Clarity01,
    float StaticNoise01,
    float PeakObstructionMeters)
{
    public bool IsReceivable => Clarity01 >= 0.25f;
}

/// <summary>
/// Pure, zero-allocation evaluator computing analog radio attenuation caused by mountain ridges and valleys
/// between a transmitter and receiver.
/// </summary>
public static class TopographicRadioAttenuation
{
    public const int DefaultSampleCount = 24;
    public const float DefaultAntennaHeightMeters = 2.0f;
    public const float MaxReferenceRangeMeters = 4500f;
    public const float FullObstructionMeters = 90f;

    public static RadioSignalQuality Evaluate(
        Vector3 transmitter,
        Vector3 receiver,
        in WorldHeightmapDescriptor heightmap,
        ReadOnlySpan<ushort> heightSamples,
        int sampleCount = DefaultSampleCount,
        float antennaHeightMeters = DefaultAntennaHeightMeters)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(transmitter);
        ArgumentOutOfRangeException.ThrowIfNotFinite(receiver);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleCount);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(antennaHeightMeters);

        var tx = new Vector3(transmitter.X, transmitter.Y + antennaHeightMeters, transmitter.Z);
        var rx = new Vector3(receiver.X, receiver.Y + antennaHeightMeters, receiver.Z);
        var distance = Vector3.Distance(tx, rx);
        if (distance <= 1f)
            return new RadioSignalQuality(1f, 0f, 0f);

        var peakObstruction = 0f;
        var steps = Math.Clamp(sampleCount, 4, 64);
        for (var i = 1; i < steps; i++)
        {
            var t = i / (float)steps;
            var point = Vector3.Lerp(tx, rx, t);
            var terrainY = heightmap.SampleHeightMeters(heightSamples, point.X, point.Z);
            var obstruction = terrainY - point.Y;
            if (obstruction > peakObstruction)
                peakObstruction = obstruction;
        }

        return ComputeQuality(distance, peakObstruction);
    }

    public static RadioSignalQuality Evaluate(
        Vector3 transmitter,
        Vector3 receiver,
        Func<float, float, float> sampleTerrainHeightMeters,
        int sampleCount = DefaultSampleCount,
        float antennaHeightMeters = DefaultAntennaHeightMeters)
    {
        ArgumentNullException.ThrowIfNull(sampleTerrainHeightMeters);
        ArgumentOutOfRangeException.ThrowIfNotFinite(transmitter);
        ArgumentOutOfRangeException.ThrowIfNotFinite(receiver);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleCount);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(antennaHeightMeters);

        var tx = new Vector3(transmitter.X, transmitter.Y + antennaHeightMeters, transmitter.Z);
        var rx = new Vector3(receiver.X, receiver.Y + antennaHeightMeters, receiver.Z);
        var distance = Vector3.Distance(tx, rx);
        if (distance <= 1f)
            return new RadioSignalQuality(1f, 0f, 0f);

        var peakObstruction = 0f;
        var steps = Math.Clamp(sampleCount, 4, 64);
        for (var i = 1; i < steps; i++)
        {
            var t = i / (float)steps;
            var point = Vector3.Lerp(tx, rx, t);
            var terrainY = sampleTerrainHeightMeters(point.X, point.Z);
            if (float.IsFinite(terrainY))
            {
                var obstruction = terrainY - point.Y;
                if (obstruction > peakObstruction)
                    peakObstruction = obstruction;
            }
        }

        return ComputeQuality(distance, peakObstruction);
    }

    private static RadioSignalQuality ComputeQuality(float distanceMeters, float peakObstructionMeters)
    {
        var distanceFactor = Math.Clamp(1f - (distanceMeters / MaxReferenceRangeMeters) * 0.45f, 0.35f, 1f);
        var diffractionLoss = Math.Clamp(peakObstructionMeters / FullObstructionMeters, 0f, 0.92f);
        var clarity = Math.Clamp(distanceFactor * (1f - diffractionLoss), 0.05f, 1f);
        return new RadioSignalQuality(clarity, 1f - clarity, peakObstructionMeters);
    }
}
