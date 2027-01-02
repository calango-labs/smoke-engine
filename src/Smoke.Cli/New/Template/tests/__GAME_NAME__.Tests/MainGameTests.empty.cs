using Smoke.Testing;
using Xunit;

public sealed class MainGameTests
{
    [Fact]
    public async Task GameAdvancesSimulation()
    {
        await using var session = await GameTestSession<MainGame>.CreateAsync(() => new MainGame(),
            cancellationToken: TestContext.Current.CancellationToken);
        session.AdvanceBy(0.1, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(session.SimulationStep > 0);
    }
}
