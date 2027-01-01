using Smoke.Simulation;
using Xunit;

namespace Smoke.GameFramework.Tests;

public sealed class StructuralSupportGraphTests
{
    [Fact]
    public void CycleWithoutAnchorRemainsUnsupported()
    {
        var graph = new StructuralSupportGraph();
        graph.AddPiece(1);
        graph.AddPiece(2);
        graph.AddPiece(3);
        graph.AddPiece(4);

        graph.AddLink(1, 2);
        graph.AddLink(2, 3);
        graph.AddLink(3, 4);
        graph.AddLink(4, 1);

        for (var id = 1; id <= 4; id++)
            Assert.Equal(StructuralSupportStatus.Unsupported, graph.GetStatus(id));

        Span<int> unsupported = stackalloc int[8];
        Assert.Equal(4, graph.CopyUnsupportedPieces(unsupported));
    }

    [Fact]
    public void RedundantSupportsBridgeCutAndReconnectionUpdateIncrementally()
    {
        var graph = new StructuralSupportGraph();
        // Structure A: two anchors (1, 5) joined through a bridge (2 - 3 - 4)
        graph.AddPiece(1, isAnchor: true);
        graph.AddPiece(2);
        graph.AddPiece(3);
        graph.AddPiece(4);
        graph.AddPiece(5, isAnchor: true);
        graph.AddLink(1, 2);
        graph.AddLink(2, 3);
        graph.AddLink(3, 4);
        graph.AddLink(4, 5);

        // Unrelated Structure B (pieces 100..104) to verify incremental locality.
        graph.AddPiece(100, isAnchor: true);
        for (var id = 101; id <= 104; id++)
        {
            graph.AddPiece(id);
            graph.AddLink(id - 1, id);
        }

        // Remove redundant anchor 5: still supported via anchor 1.
        graph.SetAnchor(5, false);
        Assert.Equal(StructuralSupportStatus.Supported, graph.GetStatus(5));
        Assert.Equal(5, graph.LastReevaluatedPieceCount); // Structure B untouched!

        // Cut bridge link 2-3: {1, 2} stays Supported, {3, 4, 5} becomes Unsupported.
        Assert.True(graph.RemoveLink(2, 3));
        Assert.Equal(StructuralSupportStatus.Supported, graph.GetStatus(1));
        Assert.Equal(StructuralSupportStatus.Supported, graph.GetStatus(2));
        Assert.Equal(StructuralSupportStatus.Unsupported, graph.GetStatus(3));
        Assert.Equal(StructuralSupportStatus.Unsupported, graph.GetStatus(4));
        Assert.Equal(StructuralSupportStatus.Unsupported, graph.GetStatus(5));
        Assert.Equal(5, graph.LastReevaluatedPieceCount); // Structure B still untouched!

        // Reconnect 2-3: {3, 4, 5} returns to Supported incrementally.
        Assert.True(graph.AddLink(2, 3));
        Assert.Equal(StructuralSupportStatus.Supported, graph.GetStatus(3));
        Assert.Equal(StructuralSupportStatus.Supported, graph.GetStatus(5));
        Assert.Equal(3, graph.LastReevaluatedPieceCount);
    }

    [Fact]
    public void UnloadedNeighborRegionMarksBoundaryComponentIndeterminateInsteadOfUnsupported()
    {
        var graph = new StructuralSupportGraph();
        // Region 1 has anchor (1) -> piece (2); Region 2 has piece (3) -> piece (4).
        graph.AddPiece(1, isAnchor: true, regionId: 1);
        graph.AddPiece(2, isAnchor: false, regionId: 1);
        graph.AddPiece(3, isAnchor: false, regionId: 2);
        graph.AddPiece(4, isAnchor: false, regionId: 2);
        graph.AddLink(1, 2);
        graph.AddLink(2, 3);
        graph.AddLink(3, 4);

        Assert.Equal(StructuralSupportStatus.Supported, graph.GetStatus(4));

        // Unload region 1: region 2 pieces lose sight of anchor 1, but connect to unloaded region 1 -> Indeterminate.
        graph.SetRegionLoaded(1, false);
        Assert.Equal(StructuralSupportStatus.Indeterminate, graph.GetStatus(1));
        Assert.Equal(StructuralSupportStatus.Indeterminate, graph.GetStatus(2));
        Assert.Equal(StructuralSupportStatus.Indeterminate, graph.GetStatus(3));
        Assert.Equal(StructuralSupportStatus.Indeterminate, graph.GetStatus(4));

        // Cutting 3-4 isolates piece 4 from unloaded region 1 -> piece 4 becomes definitively Unsupported,
        // while piece 3 remains Indeterminate.
        graph.RemoveLink(3, 4);
        Assert.Equal(StructuralSupportStatus.Indeterminate, graph.GetStatus(3));
        Assert.Equal(StructuralSupportStatus.Unsupported, graph.GetStatus(4));

        // Reloading region 1 restores piece 3 to Supported while piece 4 stays Unsupported.
        graph.SetRegionLoaded(1, true);
        Assert.Equal(StructuralSupportStatus.Supported, graph.GetStatus(3));
        Assert.Equal(StructuralSupportStatus.Unsupported, graph.GetStatus(4));
    }

    [Fact]
    public void IncrementalUpdatesMatchReferenceRecomputationAcrossRandomizedEdits()
    {
        var graph = new StructuralSupportGraph();
        var rng = new Random(4043);
        var activeIds = new List<int>();
        var edges = new List<(int A, int B)>();
        var reference = new Dictionary<int, StructuralSupportStatus>();

        const int initialNodes = 30;
        for (var i = 1; i <= initialNodes; i++)
        {
            graph.AddPiece(i, isAnchor: rng.Next(6) == 0, regionId: rng.Next(3));
            activeIds.Add(i);
        }

        for (var step = 0; step < 250; step++)
        {
            var action = rng.Next(6);
            switch (action)
            {
                case 0 when activeIds.Count >= 2:
                {
                    var a = activeIds[rng.Next(activeIds.Count)];
                    var b = activeIds[rng.Next(activeIds.Count)];
                    if (a != b && graph.AddLink(a, b))
                        edges.Add((a, b));
                    break;
                }
                case 1 when edges.Count > 0:
                {
                    var idx = rng.Next(edges.Count);
                    var (a, b) = edges[idx];
                    edges.RemoveAt(idx);
                    graph.RemoveLink(a, b);
                    break;
                }
                case 2 when activeIds.Count > 5:
                {
                    var idx = rng.Next(activeIds.Count);
                    var id = activeIds[idx];
                    activeIds.RemoveAt(idx);
                    edges.RemoveAll(e => e.A == id || e.B == id);
                    graph.RemovePiece(id);
                    break;
                }
                case 3 when activeIds.Count > 0:
                {
                    var id = activeIds[rng.Next(activeIds.Count)];
                    graph.SetAnchor(id, rng.Next(2) == 0);
                    break;
                }
                case 4:
                {
                    var regionId = rng.Next(3);
                    graph.SetRegionLoaded(regionId, rng.Next(2) == 0);
                    break;
                }
                case 5 when activeIds.Count > 0:
                {
                    var id = activeIds[rng.Next(activeIds.Count)];
                    graph.SetExternalBoundaryLink(id, rng.Next(4) == 0);
                    break;
                }
            }

            graph.ComputeReferenceStatuses(reference);
            Assert.Equal(reference.Count, graph.PieceCount);
            foreach (var kvp in reference)
            {
                Assert.Equal(kvp.Value, graph.GetStatus(kvp.Key));
            }
        }
    }
}
