using Smoke.Assets.Authoring.World;
using Smoke.Assets.World;
using Xunit;

namespace Smoke.Platform.Tests.GlbWorld;

/// <summary>
/// Stage 6 headless proofs (no Blender or Vulkan required): non-mutating analysis, lossless vertex-cache
/// optimization + quality-gated decorative mesh simplification, protection of collider/navigation meshes,
/// and rejection of overly aggressive candidates while preserving the reference world.
/// </summary>
public sealed class GlbWorldOptimizationTests
{
    [Fact]
    public async Task AnalyzeAndOptimize_AppliesLosslessAndControlledLossyPasses_AndRejectsExcessiveCandidate()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), $"smoke-stage6-{Guid.NewGuid():N}");
        var srcDir = Path.Combine(root, "src");
        var refDir = Path.Combine(root, "ref");
        var goodDir = Path.Combine(root, "opt-good");
        var badDir = Path.Combine(root, "opt-bad");
        try
        {
            var paths = GlbReferenceWorldFactory.WriteReferenceWorld(srcDir);

            // 1. Non-mutating analysis emits justified lossless & lossy proposals
            var analysis = GlbWorldOptimizer.Analyze(paths.IndexGlbPath, cancellationToken: token);
            Assert.NotEmpty(analysis.Proposals);
            Assert.Contains(analysis.Proposals, p => p.Kind == "lossless_image_dedup" && p.IsLossless);
            Assert.Contains(analysis.Proposals, p => p.Kind == "lossless_shared_mesh_dedup" && p.IsLossless);
            Assert.Contains(analysis.Proposals, p => p.Kind == "lossy_decorative_mesh_simplify" && !p.IsLossless);

            // 2. Cook valid reference
            var cook = await GlbWorldPipeline.CookWorldAsync(paths.IndexGlbPath, refDir, cancellationToken: token);
            Assert.True(cook.Published);
            var refIndexPath = cook.IndexPath!;
            var refWorldHash = cook.WorldIndex!.WorldHash;

            // 3. Quality-gated optimization (accepted)
            var good = await GlbWorldOptimizer.OptimizeCookedWorldAsync(
                refIndexPath,
                goodDir,
                new WorldOptimizationOptions
                {
                    OptimizeVertexCache = true,
                    SimplifyDenseDecorativeMeshes = true,
                    SimplificationTargetRatio = 0.5f,
                    SimplificationMaxError = 0.05f,
                    MaxBoundsDriftMeters = 0.05f,
                    MaxTriangleLossFraction = 0.75f
                },
                cancellationToken: token);

            Assert.True(good.Accepted);
            Assert.True(good.InvariantsPreserved);
            Assert.NotNull(good.CandidateIndexPath);
            Assert.True(good.CandidateUniqueTriangles < good.ReferenceUniqueTriangles);
            Assert.Contains(good.Attempts, a => a.Kind == "lossy_qem_simplify" && a.Target == "DomeStatueMesh" && a.Applied);

            // 4. Deliberately excessive optimization (must be rejected by quality gate!)
            var bad = await GlbWorldOptimizer.OptimizeCookedWorldAsync(
                refIndexPath,
                badDir,
                new WorldOptimizationOptions
                {
                    OptimizeVertexCache = true,
                    SimplifyDenseDecorativeMeshes = true,
                    SimplificationTargetRatio = 0.05f,
                    SimplificationMaxError = 10.0f,
                    MaxBoundsDriftMeters = 0.005f,
                    MaxTriangleLossFraction = 0.50f
                },
                cancellationToken: token);

            Assert.False(bad.Accepted);
            Assert.Null(bad.CandidateIndexPath);
            Assert.Contains(bad.Attempts, a => a.Kind == "lossy_qem_simplify" && a.RejectedByGate);

            // 5. Reference remains intact and loadable
            var refReloaded = CookedWorldIndex.Load(refIndexPath);
            Assert.Equal(refWorldHash, refReloaded.WorldHash);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
