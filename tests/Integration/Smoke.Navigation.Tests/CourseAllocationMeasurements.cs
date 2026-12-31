using Xunit;

namespace Smoke.Navigation.Tests;

/// <summary>Runs the course tests on their own, because parallel tests disturb allocation measurements.</summary>
[CollectionDefinition(DisableParallelization = true)]
public sealed class CourseAllocationMeasurements;
