using System.Numerics;
using Smoke.Core;

namespace Smoke.Perception;

/// <summary>Opaque sensory stimulus emitted into a <see cref="StimulusPropagator"/>.</summary>
public readonly record struct PropagatedStimulus(
    ulong EventId,
    ulong SourceId,
    int Category,
    Vector3 Origin,
    float BaseIntensity,
    float MaxRadiusMeters,
    SimulationTime EmittedAt,
    int PayloadTag = 0);

/// <summary>Observer endpoint registered for spatial broadphase filtering during stimulus propagation.</summary>
public readonly record struct StimulusObserverEndpoint(
    int ObserverIndex,
    Vector3 WorldPosition,
    bool IsActive = true);

/// <summary>Context passed to a consumer's attenuation/obstruction evaluator after spatial broadphase filtering.</summary>
public readonly record struct StimulusPropagationQuery(
    PropagatedStimulus Stimulus,
    StimulusObserverEndpoint Observer,
    float DistanceMeters);

/// <summary>Delivered stimulus after spatial filtering, attenuation, obstruction, and deduplication.</summary>
public readonly record struct DeliveredStimulus(
    int ObserverIndex,
    PropagatedStimulus Stimulus,
    float PerceivedStrength,
    SimulationTime DeliveredAt);

/// <summary>
/// Opt-in, allocation-free (once warmed) stimulus propagator that reuses <see cref="SpatialCellGrid"/>
/// to filter observers spatially before running consumer-supplied attenuation/obstruction queries.
/// Deduplicates multiple deliveries of the same <c>(ObserverIndex, EventId)</c> within a propagation cycle.
/// Requires no audio, physics, or rendering subsystem.
/// </summary>
public sealed class StimulusPropagator
{
    private readonly SpatialCellGrid _grid;
    private readonly StimulusObserverEndpoint[] _observers;
    private readonly int[] _candidateScratch;
    private readonly ulong[] _lastEventPerObserver;
    private readonly float[] _bestStrengthPerObserver;
    private int _observerCount;

    public StimulusPropagator(int maxObservers, float cellSizeMeters = 16f, int bucketCount = 256)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxObservers);
        _grid = new SpatialCellGrid(maxObservers, cellSizeMeters, bucketCount);
        _observers = new StimulusObserverEndpoint[maxObservers];
        _candidateScratch = new int[maxObservers];
        _lastEventPerObserver = new ulong[maxObservers];
        _bestStrengthPerObserver = new float[maxObservers];
    }

    public int Capacity => _observers.Length;
    public int ObserverCount => _observerCount;

    /// <summary>Number of broadphase spatial candidates examined in the most recent <see cref="Propagate"/> call.</summary>
    public int LastBroadphaseCandidates { get; private set; }

    /// <summary>Number of expensive attenuation/obstruction evaluations invoked in the most recent <see cref="Propagate"/> call.</summary>
    public int LastExpensiveQueries { get; private set; }

    /// <summary>Number of stimuli delivered in the most recent <see cref="Propagate"/> call.</summary>
    public int LastDeliveredCount { get; private set; }

    /// <summary>Rebuilds the spatial grid from the current frame's active observers without allocating.</summary>
    public void RebuildObservers(ReadOnlySpan<StimulusObserverEndpoint> observers)
    {
        if (observers.Length > _observers.Length)
            throw new ArgumentException("Observer count exceeds propagator capacity.", nameof(observers));

        _grid.Clear();
        _observerCount = observers.Length;
        for (var i = 0; i < observers.Length; i++)
        {
            _observers[i] = observers[i];
            if (observers[i].IsActive)
                _grid.TryAdd(i, observers[i].WorldPosition);
        }
    }

    /// <summary>Resets per-observer deduplication state (call at the start of a new propagation batch or when reusing event IDs).</summary>
    public void ResetDeduplication()
    {
        Array.Clear(_lastEventPerObserver);
        Array.Clear(_bestStrengthPerObserver);
    }

    /// <summary>
    /// Propagates <paramref name="stimulus"/> to spatially eligible observers using consumer-supplied
    /// <paramref name="evaluateTransmission"/> (returning multiplier in <c>[0, 1]</c>, where <c>0</c> blocks delivery).
    /// Writes delivered events into <paramref name="deliveries"/> and returns the count written.
    /// </summary>
    public int Propagate(
        in PropagatedStimulus stimulus,
        SimulationTime currentTime,
        Func<StimulusPropagationQuery, float> evaluateTransmission,
        Span<DeliveredStimulus> deliveries,
        float minimumStrength = 1e-4f)
    {
        ArgumentNullException.ThrowIfNull(evaluateTransmission);
        LastBroadphaseCandidates = 0;
        LastExpensiveQueries = 0;
        LastDeliveredCount = 0;

        if (stimulus.MaxRadiusMeters <= 0f || stimulus.BaseIntensity <= 0f || _observerCount == 0 || deliveries.IsEmpty)
            return 0;

        var candidateCount = _grid.QueryRadius(stimulus.Origin, stimulus.MaxRadiusMeters, _candidateScratch);
        LastBroadphaseCandidates = candidateCount;

        var radiusSq = stimulus.MaxRadiusMeters * stimulus.MaxRadiusMeters;
        var invRadius = 1f / stimulus.MaxRadiusMeters;
        var delivered = 0;

        for (var i = 0; i < candidateCount && delivered < deliveries.Length; i++)
        {
            var slot = _candidateScratch[i];
            ref readonly var observer = ref _observers[slot];
            if (!observer.IsActive)
                continue;

            // Exact 3D radius check before expensive query.
            var distSq = Vector3.DistanceSquared(observer.WorldPosition, stimulus.Origin);
            if (distSq > radiusSq)
                continue;

            var dist = MathF.Sqrt(distSq);
            var distanceAttenuation = 1f - dist * invRadius;
            if (stimulus.BaseIntensity * distanceAttenuation < minimumStrength)
                continue;

            // Deduplicate identical EventId for this observer unless a stronger transmission arrives.
            if (stimulus.EventId != 0 && _lastEventPerObserver[slot] == stimulus.EventId &&
                stimulus.BaseIntensity * distanceAttenuation <= _bestStrengthPerObserver[slot])
            {
                continue;
            }

            LastExpensiveQueries++;
            var transmission = evaluateTransmission(new StimulusPropagationQuery(stimulus, observer, dist));
            if (!float.IsFinite(transmission) || transmission <= 0f)
                continue;

            var strength = stimulus.BaseIntensity * distanceAttenuation * Math.Clamp(transmission, 0f, 1f);
            if (strength < minimumStrength)
                continue;

            if (stimulus.EventId != 0)
            {
                if (_lastEventPerObserver[slot] == stimulus.EventId && strength <= _bestStrengthPerObserver[slot])
                    continue;

                _lastEventPerObserver[slot] = stimulus.EventId;
                _bestStrengthPerObserver[slot] = strength;
            }

            deliveries[delivered++] = new DeliveredStimulus(
                observer.ObserverIndex,
                stimulus,
                strength,
                currentTime);
        }

        LastDeliveredCount = delivered;
        return delivered;
    }
}
