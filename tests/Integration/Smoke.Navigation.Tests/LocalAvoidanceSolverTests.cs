using System.Numerics;
using Xunit;

namespace Smoke.Navigation.Tests;

public sealed class LocalAvoidanceSolverTests
{
    [Fact]
    public void UnobstructedAgentKeepsPreferredVelocity()
    {
        var self = new AvoidanceAgent(Vector3.Zero, new Vector3(2f, 0f, 0f), Radius: 0.45f, MaxSpeed: 3f);
        var distant = new AvoidanceAgent(new Vector3(50f, 0f, 50f), new Vector3(-2f, 0f, 0f), Radius: 0.45f, MaxSpeed: 3f);
        ReadOnlySpan<AvoidanceAgent> neighbors = [self, distant];
        var settings = new AvoidanceSettings();
        var preferred = new Vector3(2.5f, -0.5f, 0f);

        var result = LocalAvoidanceSolver.ComputeVelocity(in self, preferred, neighbors, in settings, selfIndex: 0);

        Assert.Equal(preferred, result);
    }

    [Fact]
    public void HeadOnPairResolvesSymmetricallyWithoutDeadlock()
    {
        var agentA = new AvoidanceAgent(new Vector3(-2f, 0f, 0f), new Vector3(2f, 0f, 0f), Radius: 0.5f, MaxSpeed: 2.5f);
        var agentB = new AvoidanceAgent(new Vector3(2f, 0f, 0f), new Vector3(-2f, 0f, 0f), Radius: 0.5f, MaxSpeed: 2.5f);
        ReadOnlySpan<AvoidanceAgent> agents = [agentA, agentB];
        ReadOnlySpan<Vector3> preferred = [new Vector3(2.5f, 0f, 0f), new Vector3(-2.5f, 0f, 0f)];
        Span<Vector3> output = stackalloc Vector3[2];
        var settings = new AvoidanceSettings();

        LocalAvoidanceSolver.ComputeBatch(agents, preferred, output, in settings);

        // Both agents should deflect laterally to opposite sides so they pass each other cleanly.
        Assert.True(MathF.Abs(output[0].Z) > 0.25f, $"Expected lateral deflection for A, got {output[0]}");
        Assert.True(MathF.Abs(output[1].Z) > 0.25f, $"Expected lateral deflection for B, got {output[1]}");
        Assert.True(output[0].Z * output[1].Z < 0f, $"Expected opposite Z deflection, got A={output[0]}, B={output[1]}");
        Assert.True(new Vector2(output[0].X, output[0].Z).Length() <= agentA.MaxSpeed + 1e-4f);
        Assert.True(new Vector2(output[1].X, output[1].Z).Length() <= agentB.MaxSpeed + 1e-4f);
    }

    [Fact]
    public void OverlappingAgentsPushApart()
    {
        var agentA = new AvoidanceAgent(new Vector3(0f, 0f, 0f), Vector3.Zero, Radius: 0.6f, MaxSpeed: 3f);
        var agentB = new AvoidanceAgent(new Vector3(0.4f, 0f, 0f), Vector3.Zero, Radius: 0.6f, MaxSpeed: 3f);
        ReadOnlySpan<AvoidanceAgent> agents = [agentA, agentB];
        var settings = new AvoidanceSettings();

        var velA = LocalAvoidanceSolver.ComputeVelocity(in agentA, Vector3.Zero, agents, in settings, selfIndex: 0);
        var velB = LocalAvoidanceSolver.ComputeVelocity(in agentB, Vector3.Zero, agents, in settings, selfIndex: 1);

        Assert.True(velA.X < -0.1f, $"Expected A pushed toward -X, got {velA}");
        Assert.True(velB.X > 0.1f, $"Expected B pushed toward +X, got {velB}");
    }

    [Fact]
    public void SteadyStateBatchComputeAllocatesZeroBytes()
    {
        var agents = new AvoidanceAgent[24];
        var preferred = new Vector3[24];
        var output = new Vector3[24];
        for (var i = 0; i < agents.Length; i++)
        {
            var angle = i * (MathF.Tau / agents.Length);
            var (sin, cos) = MathF.SinCos(angle);
            agents[i] = new AvoidanceAgent(new Vector3(cos * 5f, 0f, sin * 5f), new Vector3(-cos * 1.5f, 0f, -sin * 1.5f), 0.45f, 2.5f);
            preferred[i] = new Vector3(-cos * 2f, 0f, -sin * 2f);
        }
        var settings = new AvoidanceSettings();

        for (var i = 0; i < 10; i++)
            LocalAvoidanceSolver.ComputeBatch(agents, preferred, output, in settings);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
            LocalAvoidanceSolver.ComputeBatch(agents, preferred, output, in settings);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0L, allocated);
    }

    [Fact]
    public void VerticalSeparationIgnoresAgentsOnOtherFloorsAndValidatesThreshold()
    {
        var lower = new AvoidanceAgent(new Vector3(-2f, 0f, 0f), new Vector3(2f, 0f, 0f), Radius: 0.5f, MaxSpeed: 2.5f);
        var upperFar = new AvoidanceAgent(new Vector3(2f, 3.5f, 0f), new Vector3(-2f, 0f, 0f), Radius: 0.5f, MaxSpeed: 2.5f);
        var upperNear = new AvoidanceAgent(new Vector3(2f, 0.5f, 0f), new Vector3(-2f, 0f, 0f), Radius: 0.5f, MaxSpeed: 2.5f);
        var preferred = new Vector3(2.5f, 0f, 0f);
        var defaultSettings = AvoidanceSettings.Default;

        var velFar = LocalAvoidanceSolver.ComputeVelocity(in lower, preferred, [lower, upperFar], in defaultSettings, selfIndex: 0);
        Assert.Equal(preferred, velFar);

        var velNear = LocalAvoidanceSolver.ComputeVelocity(in lower, preferred, [lower, upperNear], in defaultSettings, selfIndex: 0);
        Assert.True(MathF.Abs(velNear.Z) > 0.25f, $"Expected avoidance for agent within vertical threshold, got {velNear}.");

        var wideVertical = defaultSettings with { VerticalSeparation = 5f };
        var velWide = LocalAvoidanceSolver.ComputeVelocity(in lower, preferred, [lower, upperFar], in wideVertical, selfIndex: 0);
        Assert.True(MathF.Abs(velWide.Z) > 0.25f, $"Expected avoidance with expanded vertical separation, got {velWide}.");

        var negative = defaultSettings with { VerticalSeparation = -0.1f };
        Assert.Throws<ArgumentOutOfRangeException>(() => LocalAvoidanceSolver.ComputeVelocity(in lower, preferred, [lower], in negative, selfIndex: 0));
        var nan = defaultSettings with { VerticalSeparation = float.NaN };
        Assert.Throws<ArgumentOutOfRangeException>(() => LocalAvoidanceSolver.ComputeVelocity(in lower, preferred, [lower], in nan, selfIndex: 0));
    }
}
