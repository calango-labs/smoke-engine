using System.Numerics;
using Smoke.Testing;
using Xunit;

public sealed class MainGameTests
{
    [Fact]
    public async Task PlayerMovesAtEightMetersPerSecond()
    {
        await using var session = await GameTestSession<MainGame>.CreateAsync(() => new MainGame(),
            cancellationToken: TestContext.Current.CancellationToken);
        session.SetMovement(-Vector3.UnitZ);
        session.AdvanceBy(1, cancellationToken: TestContext.Current.CancellationToken);
        Assert.InRange(session.Read(game => game.PlayerPosition.Z), -8.001f, -7.999f);
    }
}
