using Smoke.Core;
using Smoke.Simulation;
using System.Diagnostics;
using System.Numerics;
using Xunit;

namespace Smoke.GameFramework.Tests;

public sealed class SpatialScalarField3DTests
{
    [Fact]
    public void NegativeCoordinatesAndRegionBoundarySamplingAreContinuous()
    {
        var field = new SpatialScalarField3D(new SpatialScalarField3DOptions
        {
            CellSizeMeters = 2f,
            MaxActiveCells = 1024,
            DissipationRatePerSecond = 0.1f,
            DiffusionRate = 1.5f,
            SleepThreshold = 1e-4f,
            MaxCellValue = 10_000f
        });

        // Place source right across the negative-to-positive origin / region boundary (-1, -1, -1).
        var sourcePos = new Vector3(-0.5f, -0.5f, -0.5f);
        field.AddOrUpdateSource(1, sourcePos, emissionRatePerSecond: 100f);

        for (var i = 0; i < 20; i++)
            field.Step(0.1f);

        var atSource = field.Sample(sourcePos);
        var acrossZero = field.Sample(new Vector3(0.5f, 0.5f, 0.5f));
        var furtherNeg = field.Sample(new Vector3(-2.5f, -0.5f, -0.5f));
        var farAway = field.Sample(new Vector3(-100f, 50f, 100f));

        Assert.True(atSource > 1f, $"Expected significant density at negative source, got {atSource}.");
        Assert.True(acrossZero > 0f, "Field must diffuse across the X=0/Y=0/Z=0 region boundary.");
        Assert.True(furtherNeg > 0f, "Field must diffuse into deeper negative coordinates.");
        Assert.Equal(0f, farAway);
    }

    [Fact]
    public void RemovedSourceDissipatesToZeroActiveCells()
    {
        var field = new SpatialScalarField3D(new SpatialScalarField3DOptions
        {
            CellSizeMeters = 1f,
            MaxActiveCells = 512,
            DissipationRatePerSecond = 1.0f,
            DiffusionRate = 0.25f,
            SleepThreshold = 1e-3f,
            MaxCellValue = 10_000f
        });

        field.AddOrUpdateSource(1, new Vector3(4.5f, 1.5f, -3.5f), emissionRatePerSecond: 50f);
        for (var i = 0; i < 10; i++)
            field.Step(0.1f);

        Assert.True(field.ActiveCellCount > 0);
        Assert.True(field.RemoveSource(1));
        Assert.False(field.RemoveSource(1)); // Idempotent

        for (var i = 0; i < 120; i++)
            field.Step(0.1f);

        Assert.Equal(0, field.ActiveCellCount);
        Assert.Equal(0f, field.Sample(new Vector3(4.5f, 1.5f, -3.5f)));

        // Stepping an empty field does zero cell work.
        field.Step(0.1f);
        Assert.Equal(0, field.LastSteppedCellCount);
    }

    [Fact]
    public void ExcessiveStepRemainsFiniteBoundedAndNonNegative()
    {
        var field = new SpatialScalarField3D(new SpatialScalarField3DOptions
        {
            CellSizeMeters = 0.5f,
            MaxActiveCells = 512,
            DissipationRatePerSecond = 0.5f,
            DiffusionRate = 25f,
            SleepThreshold = 1e-5f,
            MaxCellValue = 1000f
        });

        field.AddOrUpdateSource(1, new Vector3(1f, 2f, 3f), emissionRatePerSecond: 20f);
        field.Step(10_000f); // Massive step that would explode naive explicit Euler.

        var sample = field.Sample(new Vector3(1f, 2f, 3f));
        Assert.True(float.IsFinite(sample));
        Assert.InRange(sample, 0f, 1000f);
        Assert.True(field.ActiveCellCount <= field.MaxActiveCells);

        // Also test SimulationTime overload with large jump.
        field.Step(SimulationTime.FromHours(1));
        var sampleAfterHour = field.Sample(new Vector3(1f, 2f, 3f));
        Assert.True(float.IsFinite(sampleAfterHour));
        Assert.InRange(sampleAfterHour, 0f, 1000f);
    }

    [Fact]
    public void MemoryCapAndZeroSteadyStateAllocationsHoldPerActiveCell()
    {
        var field = new SpatialScalarField3D(new SpatialScalarField3DOptions
        {
            CellSizeMeters = 1f,
            MaxActiveCells = 64,
            DissipationRatePerSecond = 0.2f,
            DiffusionRate = 0.5f,
            SleepThreshold = 1e-4f,
            MaxCellValue = 1000f
        });

        field.AddOrUpdateSource(1, new Vector3(0.5f, 0.5f, 0.5f), emissionRatePerSecond: 10f);

        // Warmup to populate active cells up to cap.
        for (var i = 0; i < 40; i++)
            field.Step(0.05f);

        Assert.True(field.ActiveCellCount > 0);
        Assert.True(field.ActiveCellCount <= 64);

        var beforeAlloc = GC.GetAllocatedBytesForCurrentThread();
        var startTs = Stopwatch.GetTimestamp();
        const int steps = 200;
        for (var i = 0; i < steps; i++)
            field.Step(0.05f);
        var elapsed = Stopwatch.GetElapsedTime(startTs);
        var afterAlloc = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(0, afterAlloc - beforeAlloc);
        Assert.True(field.LastSteppedCellCount <= field.MaxActiveCells + field.SourceCount);
        Assert.True(elapsed.TotalMilliseconds < 2000, $"Unexpectedly slow stepping: {elapsed.TotalMilliseconds}ms");
    }

    [Fact]
    public void LargeFiniteEmissionSaturatesInsteadOfDisappearing()
    {
        var field = new SpatialScalarField3D(new SpatialScalarField3DOptions
        {
            CellSizeMeters = 1, MaxActiveCells = 16, MaxCellValue = 100,
            DissipationRatePerSecond = 0, DiffusionRate = 0
        });
        field.AddOrUpdateSource(1, Vector3.Zero, float.MaxValue);
        field.Step(2f);
        Assert.Equal(100f, field.SampleCell(0, 0, 0));
    }
}
