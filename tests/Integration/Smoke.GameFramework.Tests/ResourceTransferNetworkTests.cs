using Smoke.Simulation;
using Xunit;

namespace Smoke.GameFramework.Tests;

public sealed class ResourceTransferNetworkTests
{
    [Fact]
    public void CycleConservesTotalStockExactlyAcrossMultipleSteps()
    {
        var net = new ResourceTransferNetwork();
        net.AddNode(1, capacity: 100, initialStock: 60);
        net.AddNode(2, capacity: 100, initialStock: 20);
        net.AddNode(3, capacity: 100, initialStock: 10);

        net.AddConnection(10, fromNodeId: 1, toNodeId: 2, capacityPerStep: 15);
        net.AddConnection(20, fromNodeId: 2, toNodeId: 3, capacityPerStep: 15);
        net.AddConnection(30, fromNodeId: 3, toNodeId: 1, capacityPerStep: 15);

        var initialTotal = net.ComputeTotalStock();
        Assert.Equal((Int128)90, initialTotal);

        for (var step = 0; step < 25; step++)
        {
            net.Step();
            Assert.Equal(initialTotal, net.ComputeTotalStock());
        }
    }

    [Fact]
    public void ContendingDestinationsSplitProportionallyWithDeterministicRemainder()
    {
        var net = new ResourceTransferNetwork();
        net.AddNode(1, capacity: 100, initialStock: 10, maxOutputPerStep: 10);
        net.AddNode(2, capacity: 100, initialStock: 0);
        net.AddNode(3, capacity: 100, initialStock: 0);

        // Equal demand (10 each) competing for 10 available -> 5 and 5; now test odd stock (11) -> 6 and 5 (canonical order).
        net.InjectStock(1, 1); // stock = 11, maxOutput = 10 -> budget = 10; bump maxOutput by recreating
        var netOdd = new ResourceTransferNetwork();
        netOdd.AddNode(1, capacity: 100, initialStock: 11, maxOutputPerStep: 11);
        netOdd.AddNode(2, capacity: 100, initialStock: 0);
        netOdd.AddNode(3, capacity: 100, initialStock: 0);
        netOdd.AddConnection(100, fromNodeId: 1, toNodeId: 2, capacityPerStep: 10);
        netOdd.AddConnection(200, fromNodeId: 1, toNodeId: 3, capacityPerStep: 10);

        netOdd.Step();
        Assert.Equal(0, netOdd.GetStock(1));
        Assert.Equal(6, netOdd.GetStock(2)); // Receives remainder +1 in canonical (From, To, Id) order.
        Assert.Equal(5, netOdd.GetStock(3));
        Assert.Equal((Int128)11, netOdd.ComputeTotalStock());
    }

    [Fact]
    public void FullReceiverBlocksInflowAndPreservesConservation()
    {
        var net = new ResourceTransferNetwork();
        net.AddNode(1, capacity: 100, initialStock: 50);
        net.AddNode(2, capacity: 20, initialStock: 20); // Full
        net.AddNode(3, capacity: 100, initialStock: 0);

        net.AddConnection(1, fromNodeId: 1, toNodeId: 2, capacityPerStep: 30);
        net.AddConnection(2, fromNodeId: 1, toNodeId: 3, capacityPerStep: 30);

        net.Step();
        Assert.Equal(20, net.GetStock(1));
        Assert.Equal(20, net.GetStock(2)); // Still full, no overflow
        Assert.Equal(30, net.GetStock(3)); // Uncontested receiver gets full 30
        Assert.Equal((Int128)70, net.ComputeTotalStock());
    }

    [Fact]
    public void DisconnectionBetweenPlanAndApplySkipsSeveredEdgeSafely()
    {
        var net = new ResourceTransferNetwork();
        net.AddNode(1, capacity: 100, initialStock: 40);
        net.AddNode(2, capacity: 100, initialStock: 0);
        net.AddNode(3, capacity: 100, initialStock: 0);

        net.AddConnection(10, fromNodeId: 1, toNodeId: 2, capacityPerStep: 15);
        net.AddConnection(20, fromNodeId: 1, toNodeId: 3, capacityPerStep: 15);

        Assert.Equal(2, net.PlanStep());

        // Disconnect edge 10 before ApplyPlannedStep.
        Assert.True(net.RemoveConnection(10));

        var applied = net.ApplyPlannedStep();
        Assert.Equal(1, applied);
        Assert.Equal(25, net.GetStock(1)); // Only 15 left for node 3
        Assert.Equal(0, net.GetStock(2));  // Severed edge transferred nothing
        Assert.Equal(15, net.GetStock(3));
        Assert.Equal((Int128)40, net.ComputeTotalStock());
    }

    [Fact]
    public void NearInt64MaxValuesTransferWithoutOverflow()
    {
        var net = new ResourceTransferNetwork();
        const long huge = long.MaxValue - 10;
        net.AddNode(1, capacity: long.MaxValue, initialStock: huge);
        net.AddNode(2, capacity: long.MaxValue, initialStock: huge);
        net.AddNode(3, capacity: long.MaxValue, initialStock: huge - 100);

        net.AddConnection(1, fromNodeId: 1, toNodeId: 3, capacityPerStep: 500);
        net.AddConnection(2, fromNodeId: 2, toNodeId: 3, capacityPerStep: 500);

        var initialTotal = net.ComputeTotalStock();
        net.Step();

        Assert.Equal(initialTotal, net.ComputeTotalStock());
        Assert.Equal(long.MaxValue, net.GetStock(3));
    }

    [Fact]
    public void InputPermutationProducesIdenticalTransfersAndFinalStocks()
    {
        static (long[], PlannedResourceTransfer[]) RunScenario(bool reversed)
        {
            var net = new ResourceTransferNetwork();
            var nodes = new (int Id, long Cap, long Stock, long MaxIn, long MaxOut)[]
            {
                (1, 100, 37, 50, 25),
                (2, 100, 19, 20, 30),
                (3, 80, 5, 17, 15),
                (4, 50, 10, 12, 20)
            };
            var conns = new (int Id, int From, int To, long Cap)[]
            {
                (101, 1, 2, 15),
                (102, 1, 3, 18),
                (103, 2, 3, 14),
                (104, 2, 4, 13),
                (105, 3, 4, 11),
                (106, 4, 1, 9)
            };

            if (!reversed)
            {
                foreach (var n in nodes) net.AddNode(n.Id, n.Cap, n.Stock, n.MaxIn, n.MaxOut);
                foreach (var c in conns) net.AddConnection(c.Id, c.From, c.To, c.Cap);
            }
            else
            {
                for (var i = nodes.Length - 1; i >= 0; i--)
                    net.AddNode(nodes[i].Id, nodes[i].Cap, nodes[i].Stock, nodes[i].MaxIn, nodes[i].MaxOut);
                for (var i = conns.Length - 1; i >= 0; i--)
                    net.AddConnection(conns[i].Id, conns[i].From, conns[i].To, conns[i].Cap);
            }

            var plannedCount = net.PlanStep();
            var planned = new PlannedResourceTransfer[plannedCount];
            net.CopyPlannedTransfers(planned);
            net.ApplyPlannedStep();

            var stocks = new[] { net.GetStock(1), net.GetStock(2), net.GetStock(3), net.GetStock(4) };
            return (stocks, planned);
        }

        var (stocksA, planA) = RunScenario(reversed: false);
        var (stocksB, planB) = RunScenario(reversed: true);

        Assert.Equal(planA, planB);
        Assert.Equal(stocksA, stocksB);
    }

    [Fact]
    public void ReceiverRemainderCannotExceedSourceOutputBudget()
    {
        var net = new ResourceTransferNetwork();
        net.AddNode(1, 10, 10, maxOutputPerStep: 1);
        net.AddNode(2, 1, 1);
        net.AddNode(3, 1, 1);
        net.AddNode(4, 1);
        net.AddNode(5, 1);
        net.AddConnection(10, 1, 4, 1);
        net.AddConnection(11, 1, 5, 1);
        net.AddConnection(12, 2, 5, 1);
        net.AddConnection(13, 3, 5, 1);
        net.Step();
        Assert.Equal(9, net.GetStock(1));
        Assert.Equal(0, net.GetStock(2));
        Assert.Equal(1, net.GetStock(5));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RecreatedConnectionCannotApplyAnOldPlan(bool removeNode)
    {
        var net = new ResourceTransferNetwork();
        net.AddNode(1, 10, 10);
        net.AddNode(2, 10);
        net.AddConnection(7, 1, 2, 10);
        net.PlanStep();
        if (removeNode)
        {
            net.RemoveNode(2);
            net.AddNode(2, 10);
        }
        else
            net.RemoveConnection(7);
        net.AddConnection(7, 1, 2, 1);
        Assert.Equal(0, net.ApplyPlannedStep());
        Assert.Equal(10, net.GetStock(1));
        net.Step();
        Assert.Equal(1, net.GetStock(2));
    }
}
