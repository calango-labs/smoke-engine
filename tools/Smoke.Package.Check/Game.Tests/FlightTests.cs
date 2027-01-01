using System.Numerics;
using Smoke.Testing;
using Xunit;

public sealed class FlightTests
{
    [Fact]
    public async Task MovesAtEightMetersPerSecond()
    {
        await using var session = await GameTestSession<Flight>.CreateAsync(() => new Flight(),
            cancellationToken: TestContext.Current.CancellationToken);
        session.SetMovement(-Vector3.UnitZ);
        session.AdvanceBy(1, cancellationToken: TestContext.Current.CancellationToken);
        Assert.InRange(session.Read(game => game.PlayerPosition.Z), -8.001f, -7.999f);
    }
}
