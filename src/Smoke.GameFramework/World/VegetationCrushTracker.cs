using Smoke.Extensions;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Smoke.World;

/// <summary>
/// Fixed-capacity, zero-allocation tracker for temporary flattened vegetation impressions under vehicle wheels.
/// </summary>
public sealed class VegetationCrushTracker
{
    public const int Capacity = 32;
    private const float DefaultRecoverySeconds = 14f;

    private struct CrushSample
    {
        public Vector3 Center;
        public float Radius;
        public float Flatten01;
        public float RecoveryRate;
    }

    [InlineArray(Capacity)]
    private struct CrushRingBuffer
    {
        private CrushSample _element0;
    }

    private CrushRingBuffer _samples;
    private int _writeCursor;
    private int _activeCount;

    public int ActiveCount => _activeCount;

    /// <summary>Records or refreshes a crushed wheel footprint at <paramref name="worldPosition"/>.</summary>
    public void RecordWheelContact(Vector3 worldPosition, float wheelRadiusMeters, float speedMetersPerSecond)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(wheelRadiusMeters);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(speedMetersPerSecond);

        var targetFlatten = Math.Clamp(0.45f + speedMetersPerSecond * 0.08f, 0.45f, 1.0f);
        var mergeRadiusSq = (wheelRadiusMeters * 0.5f) * (wheelRadiusMeters * 0.5f);

        for (var i = 0; i < Capacity; i++)
        {
            ref var existing = ref _samples[i];
            if (existing.Flatten01 <= 0f)
                continue;

            var dx = existing.Center.X - worldPosition.X;
            var dz = existing.Center.Z - worldPosition.Z;
            if (dx * dx + dz * dz <= mergeRadiusSq)
            {
                existing.Center = worldPosition;
                existing.Radius = MathF.Max(existing.Radius, wheelRadiusMeters);
                existing.Flatten01 = MathF.Max(existing.Flatten01, targetFlatten);
                existing.RecoveryRate = 1f / DefaultRecoverySeconds;
                return;
            }
        }

        ref var slot = ref _samples[_writeCursor];
        if (slot.Flatten01 <= 0f)
            _activeCount++;
        slot.Center = worldPosition;
        slot.Radius = wheelRadiusMeters;
        slot.Flatten01 = targetFlatten;
        slot.RecoveryRate = 1f / DefaultRecoverySeconds;
        _writeCursor = (_writeCursor + 1) % Capacity;
    }

    /// <summary>Recovers active vegetation crush impressions smoothly back toward zero.</summary>
    public void Step(float deltaSeconds)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaSeconds);
        if (_activeCount == 0 || deltaSeconds == 0f)
            return;

        var active = 0;
        for (var i = 0; i < Capacity; i++)
        {
            ref var sample = ref _samples[i];
            if (sample.Flatten01 <= 0f)
                continue;

            sample.Flatten01 = MathF.Max(0f, sample.Flatten01 - sample.RecoveryRate * deltaSeconds);
            if (sample.Flatten01 > 0f)
                active++;
        }
        _activeCount = active;
    }

    /// <summary>Evaluates the maximum vegetation flatten factor [0, 1] at <paramref name="worldPosition"/> in XZ.</summary>
    public float EvaluateFlattenAt(Vector3 worldPosition)
    {
        if (_activeCount == 0)
            return 0f;

        var maxFlatten = 0f;
        for (var i = 0; i < Capacity; i++)
        {
            ref readonly var sample = ref _samples[i];
            if (sample.Flatten01 <= 0f)
                continue;

            var dx = worldPosition.X - sample.Center.X;
            var dz = worldPosition.Z - sample.Center.Z;
            var radiusSq = sample.Radius * sample.Radius;
            var distSq = dx * dx + dz * dz;
            if (distSq >= radiusSq)
                continue;

            var falloff = 1f - MathF.Sqrt(distSq) / sample.Radius;
            var candidate = sample.Flatten01 * falloff;
            if (candidate > maxFlatten)
                maxFlatten = candidate;
        }
        return maxFlatten;
    }

    public void Clear()
    {
        for (var i = 0; i < Capacity; i++)
            _samples[i] = default;
        _writeCursor = 0;
        _activeCount = 0;
    }
}
