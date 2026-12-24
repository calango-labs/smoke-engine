using System.Numerics;

namespace Smoke.Interaction;

/// <summary>Spatial interactable candidate evaluated by <see cref="InteractionResolverBase"/>.</summary>
public interface IInteractableTarget
{
    Vector3 InteractionPosition { get; }
    float InteractionRadius { get; }
    int InteractionPriority { get; }
    bool CanInteract { get; }
}

/// <summary>Player or agent spatial query for selecting the best nearby interactable.</summary>
public readonly record struct InteractionQuery(Vector3 Origin, Vector3 Forward);

/// <summary>
/// Extensible, zero-allocation proximity and look-alignment interaction resolver.
/// Games subclass to override eligibility (<see cref="CanConsider"/>) or scoring (<see cref="ScoreCandidate"/>).
/// </summary>
public class InteractionResolverBase
{
    /// <summary>Weight applied to look-direction alignment (dot product in [-1, 1]).</summary>
    public float LookAlignmentWeight { get; set; } = 0.75f;

    /// <summary>Weight applied to <see cref="IInteractableTarget.InteractionPriority"/>.</summary>
    public float PriorityWeight { get; set; } = 1.5f;

    /// <summary>Returns the index of the highest-scoring interactable in <paramref name="candidates"/>, or -1 if none qualify.</summary>
    public int FindBest<TTarget>(in InteractionQuery query, ReadOnlySpan<TTarget> candidates)
        where TTarget : IInteractableTarget
    {
        var bestIndex = -1;
        var bestScore = float.NegativeInfinity;

        for (var i = 0; i < candidates.Length; i++)
        {
            var candidate = candidates[i];
            if (!CanConsider(in query, candidate.InteractionPosition, candidate.InteractionRadius, candidate.CanInteract))
                continue;

            var distSq = ComputeDistanceSquared(query.Origin, candidate.InteractionPosition);
            var radiusSq = candidate.InteractionRadius * candidate.InteractionRadius;
            if (distSq > radiusSq)
                continue;

            var score = ScoreCandidate(in query, candidate.InteractionPosition, candidate.InteractionRadius, candidate.InteractionPriority, distSq);
            if (score > bestScore)
            {
                bestScore = score;
                bestIndex = i;
            }
        }

        return bestIndex;
    }

    protected virtual float ComputeDistanceSquared(Vector3 origin, Vector3 target) =>
        Vector3.DistanceSquared(origin, target);

    protected virtual bool CanConsider(in InteractionQuery query, Vector3 position, float radius, bool canInteract) =>
        canInteract && radius > 0f;

    protected virtual float ScoreCandidate(
        in InteractionQuery query,
        Vector3 position,
        float radius,
        int priority,
        float distanceSquared)
    {
        var distance = MathF.Sqrt(distanceSquared);
        var normalizedProximity = 1f - Math.Clamp(distance / MathF.Max(radius, 0.001f), 0f, 1f);

        var lookDot = 0f;
        if (distance > 1e-4f && query.Forward.LengthSquared() > 1e-6f)
        {
            var toTarget = (position - query.Origin) / distance;
            lookDot = Vector3.Dot(Vector3.Normalize(query.Forward), toTarget);
        }

        return normalizedProximity + lookDot * LookAlignmentWeight + priority * PriorityWeight;
    }
}
