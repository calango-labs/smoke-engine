using Smoke.Navigation;
using System.Numerics;

namespace Smoke.Platform.Tests.NavMeshTraversal;

internal readonly record struct NavMeshConnectivityWaypoint(
    string Label,
    Vector3 Position,
    int FloorLevel);

internal readonly record struct NavMeshConnectivityLegReport(
    string FromLabel,
    string ToLabel,
    int FromFloorLevel,
    int ToFloorLevel,
    NavMeshPathStatus Status,
    NavMeshPathFlags Flags,
    bool IsConnected,
    Vector3? ProjectedStart,
    Vector3? ProjectedGoal,
    Vector3? LastReachedWaypoint);

internal sealed record NavMeshConnectivityReport(
    bool AllConnected,
    int FirstBrokenLegIndex,
    IReadOnlyList<NavMeshConnectivityLegReport> Legs)
{
    public NavMeshConnectivityLegReport? FirstBrokenLeg =>
        FirstBrokenLegIndex >= 0 && FirstBrokenLegIndex < Legs.Count
            ? Legs[FirstBrokenLegIndex]
            : null;
}

/// <summary>
/// Diagnostic helper that probes multi-level NavMesh connectivity across ordered vertical
/// checkpoints (for example lower floor -> ramp base -> ramp mid -> ramp top -> upper goal)
/// so bake or tile-seam disconnections are localized to the exact failing transition.
/// </summary>
internal static class NavMeshConnectivityDiagnostics
{
    public static NavMeshConnectivityReport ProbeChain(
        NavMeshQuery query,
        ReadOnlySpan<NavMeshConnectivityWaypoint> chain,
        Vector3 halfExtents)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (chain.Length < 2)
            throw new ArgumentException("Connectivity chain requires at least two waypoints.", nameof(chain));

        var legs = new NavMeshConnectivityLegReport[chain.Length - 1];
        Span<Vector3> scratch = stackalloc Vector3[64];
        var firstBroken = -1;

        for (var i = 0; i < chain.Length - 1; i++)
        {
            var from = chain[i];
            var to = chain[i + 1];
            var result = query.PlanPath(from.Position, to.Position, scratch, halfExtents);
            var lastWaypoint = result.Count > 0 ? scratch[result.Count - 1] : (Vector3?)null;
            var connected = result.IsComplete;

            if (!connected && firstBroken < 0)
                firstBroken = i;

            legs[i] = new NavMeshConnectivityLegReport(
                FromLabel: from.Label,
                ToLabel: to.Label,
                FromFloorLevel: from.FloorLevel,
                ToFloorLevel: to.FloorLevel,
                Status: result.Status,
                Flags: result.Flags,
                IsConnected: connected,
                ProjectedStart: result.ProjectedStart,
                ProjectedGoal: result.ProjectedGoal,
                LastReachedWaypoint: lastWaypoint);
        }

        return new NavMeshConnectivityReport(
            AllConnected: firstBroken < 0,
            FirstBrokenLegIndex: firstBroken,
            Legs: legs);
    }
}
