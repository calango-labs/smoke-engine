using Smoke.Assets.World;
using Smoke.Graphics.Abstractions;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Smoke.Assets.Authoring.World;

public sealed record OptimizationProposal(
    string Kind,
    string TargetId,
    string Scope,
    bool IsLossless,
    string Reason,
    long EstimatedSavingsBytes,
    int EstimatedTriangleDelta);

public sealed record WorldAnalysisReport(
    int Version,
    string WorldId,
    string WorldHash,
    WorldGlobalStats GlobalStats,
    WorldRegionStats[] Regions,
    OptimizationProposal[] Proposals)
{
    public const int CurrentVersion = 1;

    public string ToJson() => JsonSerializer.Serialize(this, WorldOptimizationJsonContext.Default.WorldAnalysisReport);
}

public sealed record WorldOptimizationOptions
{
    public bool DeduplicateResources { get; init; } = true;
    public bool OptimizeVertexCache { get; init; } = true;
    public bool SimplifyDenseDecorativeMeshes { get; init; } = true;
    public int SimplificationMinTriangles { get; init; } = 300;
    public float SimplificationTargetRatio { get; init; } = 0.5f;
    public float SimplificationMaxError { get; init; } = 0.05f;
    public float MaxBoundsDriftMeters { get; init; } = 0.05f;
    public float MaxTriangleLossFraction { get; init; } = 0.75f;
    public bool CompressTextures { get; init; }
}

public sealed record OptimizationAttemptRecord(
    string Kind,
    string Target,
    bool Applied,
    bool RejectedByGate,
    string Reason,
    string MetricBefore,
    string MetricAfter);

public sealed record WorldOptimizationReport(
    int Version,
    bool Accepted,
    string DecisionReason,
    string ReferenceIndexPath,
    string? CandidateIndexPath,
    long ReferenceTotalAssetBytes,
    long CandidateTotalAssetBytes,
    int ReferenceUniqueTriangles,
    int CandidateUniqueTriangles,
    double ReferenceAverageAcmr,
    double CandidateAverageAcmr,
    bool InvariantsPreserved,
    OptimizationAttemptRecord[] Attempts)
{
    public const int CurrentVersion = 1;

    public string ToJson() => JsonSerializer.Serialize(this, WorldOptimizationJsonContext.Default.WorldOptimizationReport);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(WorldAnalysisReport))]
[JsonSerializable(typeof(OptimizationProposal))]
[JsonSerializable(typeof(WorldOptimizationReport))]
[JsonSerializable(typeof(OptimizationAttemptRecord))]
internal sealed partial class WorldOptimizationJsonContext : JsonSerializerContext;

/// <summary>
/// Stage 6: non-mutating world analysis and quality-gated optimization reusing existing
/// <see cref="MeshVertexCacheOptimizer"/>, <see cref="MeshSimplifier"/>, and cooked asset deduplication.
/// Never modifies source GLBs or replaces collision/navigation geometry with simplified visual meshes.
/// </summary>
public static class GlbWorldOptimizer
{
    /// <summary>Non-mutating analysis that inspects a GLB world and emits justified optimization proposals.</summary>
    public static WorldAnalysisReport Analyze(
        string inputPath,
        WorldCookOptions? cookOptions = null,
        CancellationToken cancellationToken = default)
    {
        var validation = GlbWorldPipeline.InspectAndValidate(inputPath, cookOptions, cancellationToken);
        var proposals = new List<OptimizationProposal>();

        // 1. Lossless duplicate image / resource deduplication proposals
        foreach (var finding in validation.Findings)
        {
            if (finding.Code == "GLB_DUPLICATE_IMAGE_DATA")
            {
                proposals.Add(new OptimizationProposal(
                    Kind: "lossless_image_dedup",
                    TargetId: finding.RegionId ?? "world",
                    Scope: "region_textures",
                    IsLossless: true,
                    Reason: finding.Message,
                    EstimatedSavingsBytes: 256,
                    EstimatedTriangleDelta: 0));
            }
        }

        if (validation.GlobalStats.SharedAssetDeduplicatedBytes > 0)
        {
            proposals.Add(new OptimizationProposal(
                Kind: "lossless_shared_mesh_dedup",
                TargetId: validation.WorldId,
                Scope: "global_shared_assets",
                IsLossless: true,
                Reason: $"Shared mesh/material content across regions deduplicates {validation.GlobalStats.SharedAssetDeduplicatedBytes} CPU bytes.",
                EstimatedSavingsBytes: validation.GlobalStats.SharedAssetDeduplicatedBytes,
                EstimatedTriangleDelta: 0));
        }

        // 2. Vertex cache optimization proposal
        if (validation.GlobalStats.UniqueSharedTriangles > 0)
        {
            proposals.Add(new OptimizationProposal(
                Kind: "lossless_vertex_cache_opt",
                TargetId: validation.WorldId,
                Scope: "static_meshes",
                IsLossless: true,
                Reason: "Apply Tom Forsyth post-transform vertex cache optimization (MeshVertexCacheOptimizer) where ACMR improves.",
                EstimatedSavingsBytes: 0,
                EstimatedTriangleDelta: 0));
        }

        // 3. Controlled LOD / simplification proposal for dense decorative regions
        foreach (var region in validation.Regions)
        {
            if (region.UniqueTriangleCount >= 300)
            {
                proposals.Add(new OptimizationProposal(
                    Kind: "lossy_decorative_mesh_simplify",
                    TargetId: region.RegionId,
                    Scope: "non_collider_static_meshes",
                    IsLossless: false,
                    Reason: $"Region '{region.RegionId}' has {region.UniqueTriangleCount} unique triangles; eligible for quality-gated QEM simplification on non-collider decorative meshes.",
                    EstimatedSavingsBytes: region.EstimatedCpuBytes / 4,
                    EstimatedTriangleDelta: -(region.UniqueTriangleCount / 3)));
            }
        }

        return new WorldAnalysisReport(
            WorldAnalysisReport.CurrentVersion,
            validation.WorldId,
            $"report-{validation.GlobalStats.TotalSourceFileBytes}",
            validation.GlobalStats,
            validation.Regions,
            [.. proposals]);
    }

    /// <summary>
    /// Builds a derived optimized cooked candidate in <paramref name="candidateOutputDir"/> from a valid
    /// cooked reference in <paramref name="referenceIndexPath"/>, applying lossless + controlled lossy passes
    /// and enforcing strict structural/geometric quality gates. Rejects overly aggressive candidates while
    /// keeping the reference intact.
    /// </summary>
    public static async Task<WorldOptimizationReport> OptimizeCookedWorldAsync(
        string referenceIndexPath,
        string candidateOutputDir,
        WorldOptimizationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(referenceIndexPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(candidateOutputDir);
        options ??= new WorldOptimizationOptions();

        var refFull = Path.GetFullPath(referenceIndexPath);
        var refDir = Path.GetDirectoryName(refFull)!;
        var candDir = Path.GetFullPath(candidateOutputDir);
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        if (comparer.Equals(refDir, candDir))
            throw new ArgumentException("Candidate output directory must be separate from the reference directory.", nameof(candidateOutputDir));

        var refIndex = CookedWorldIndex.Load(refFull);
        var refRegions = new Dictionary<string, CookedWorldRegion>(StringComparer.Ordinal);
        var colliderOrNavAssetHashes = new HashSet<string>(StringComparer.Ordinal);

        foreach (var rEntry in refIndex.Regions)
        {
            var reg = CookedWorldRegion.Load(refIndex.ResolveSafePath(refDir, rEntry.PayloadRelativePath));
            refRegions[rEntry.RegionId] = reg;
            foreach (var e in reg.Entities)
            {
                // NEVER simplify meshes used for collision or navigation!
                if ((e.HasCollision || e.IsWalkable) && !string.IsNullOrWhiteSpace(e.AssetHash))
                    colliderOrNavAssetHashes.Add(e.AssetHash);
            }
        }

        Directory.CreateDirectory(candDir);
        var candAssetsDir = Path.Combine(candDir, "assets");
        var candRegionsDir = Path.Combine(candDir, "regions");
        Directory.CreateDirectory(candAssetsDir);
        Directory.CreateDirectory(candRegionsDir);

        var attempts = new List<OptimizationAttemptRecord>();
        var refTotalBytes = 0L;
        var candTotalBytes = 0L;
        var refTotalTris = 0;
        var candTotalTris = 0;
        var refAcmrSum = 0.0;
        var candAcmrSum = 0.0;
        var acmrCount = 0;
        var rejectedByQualityGate = false;
        var rejectionReason = string.Empty;

        var textures = new CookedTextureStore(candDir);
        var refTextures = new Dictionary<string, RgbaTextureImage>(StringComparer.Ordinal);
        var candTextures = new HashSet<string>(StringComparer.Ordinal);
        var newSharedEntries = new List<CookedSharedAssetEntry>(refIndex.SharedAssets.Length);

        foreach (var assetEntry in refIndex.SharedAssets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var srcAssetPath = refIndex.ResolveSafePath(refDir, assetEntry.AssetRelativePath);
            var srcBytes = new FileInfo(srcAssetPath).Length;
            refTotalBytes += srcBytes;

            var model = StaticModelAsset.LoadCooked(srcAssetPath, refTextures);
            var workingMesh = model.Mesh;
            var origVerts = workingMesh.Vertices.Span;
            var origTris = workingMesh.Indices.Length / 3;
            refTotalTris += origTris;

            var origAcmr = MeshVertexCacheOptimizer.ComputeAcmr(workingMesh.Indices.Span);
            refAcmrSum += origAcmr;
            acmrCount++;

            var (origMin, origMax) = ComputeMeshBounds(origVerts);
            var isProtected = colliderOrNavAssetHashes.Contains(assetEntry.AssetHash);

            // Pass 1 (Lossless): Vertex Cache Optimization via MeshVertexCacheOptimizer
            if (options.OptimizeVertexCache && origTris >= 4)
            {
                var optIndices = new uint[workingMesh.Indices.Length];
                MeshVertexCacheOptimizer.OptimizeIndices(workingMesh.Indices.Span, workingMesh.Vertices.Length, optIndices);
                var newAcmr = MeshVertexCacheOptimizer.ComputeAcmr(optIndices);
                if (newAcmr < origAcmr - 1e-4f)
                {
                    workingMesh = MeshData.CreateFromOwnedArrays(
                        workingMesh.Name,
                        workingMesh.Vertices.ToArray(),
                        optIndices,
                        workingMesh.Primitives.ToArray(),
                        workingMesh.Materials.ToArray());
                    attempts.Add(new OptimizationAttemptRecord(
                        "lossless_vertex_cache_opt", assetEntry.MeshName, Applied: true, RejectedByGate: false,
                        "ACMR improved while preserving exact triangle count and attributes.",
                        string.Create(CultureInfo.InvariantCulture, $"ACMR={origAcmr:F3}"),
                        string.Create(CultureInfo.InvariantCulture, $"ACMR={newAcmr:F3}")));
                }
                else
                {
                    attempts.Add(new OptimizationAttemptRecord(
                        "lossless_vertex_cache_opt", assetEntry.MeshName, Applied: false, RejectedByGate: false,
                        "Already cache-optimal; kept reference index order.",
                        string.Create(CultureInfo.InvariantCulture, $"ACMR={origAcmr:F3}"),
                        string.Create(CultureInfo.InvariantCulture, $"ACMR={newAcmr:F3}")));
                }
            }

            // Pass 2 (Lossy, quality-gated): QEM simplification on dense non-collider decorative meshes ONLY
            if (options.SimplifyDenseDecorativeMeshes && !isProtected && origTris >= options.SimplificationMinTriangles)
            {
                var simpOptions = new MeshSimplificationOptions
                {
                    TargetRatio = options.SimplificationTargetRatio,
                    MaxError = options.SimplificationMaxError,
                    PreserveBoundaries = true,
                    PreserveUvSeams = true,
                    OptimizeVertexCache = true
                };

                var simplified = MeshSimplifier.Simplify(workingMesh, simpOptions);
                var (simpMin, simpMax) = ComputeMeshBounds(simplified.Mesh.Vertices.Span);
                var boundsDrift = MathF.Max(Vector3.Distance(origMin, simpMin), Vector3.Distance(origMax, simpMax));
                var lossFraction = 1f - ((float)simplified.OutputTriangleCount / Math.Max(1, origTris));

                if (boundsDrift > options.MaxBoundsDriftMeters || lossFraction > options.MaxTriangleLossFraction)
                {
                    rejectedByQualityGate = true;
                    rejectionReason = string.Create(CultureInfo.InvariantCulture,
                        $"Quality gate rejected '{assetEntry.MeshName}': boundsDrift={boundsDrift:F4}m (limit {options.MaxBoundsDriftMeters:F4}m), triangleLoss={lossFraction * 100f:F1}% (limit {options.MaxTriangleLossFraction * 100f:F1}%).");
                    attempts.Add(new OptimizationAttemptRecord(
                        "lossy_qem_simplify", assetEntry.MeshName, Applied: false, RejectedByGate: true,
                        rejectionReason,
                        string.Create(CultureInfo.InvariantCulture, $"tris={origTris}, boundsDrift=0m"),
                        string.Create(CultureInfo.InvariantCulture, $"tris={simplified.OutputTriangleCount}, boundsDrift={boundsDrift:F4}m, qemErr={simplified.AchievedError:E2}")));
                }
                else if (simplified.OutputTriangleCount < origTris)
                {
                    workingMesh = simplified.Mesh;
                    attempts.Add(new OptimizationAttemptRecord(
                        "lossy_qem_simplify", assetEntry.MeshName, Applied: true, RejectedByGate: false,
                        "Decorative non-collider mesh simplified within error and bounds gates.",
                        string.Create(CultureInfo.InvariantCulture, $"tris={origTris}"),
                        string.Create(CultureInfo.InvariantCulture, $"tris={simplified.OutputTriangleCount}, boundsDrift={boundsDrift:F4}m, qemErr={simplified.AchievedError:E2}")));
                }
            }
            else if (isProtected && origTris >= options.SimplificationMinTriangles)
            {
                attempts.Add(new OptimizationAttemptRecord(
                    "lossy_qem_simplify", assetEntry.MeshName, Applied: false, RejectedByGate: false,
                    "Skipped: mesh is used by collision or navigation geometry.",
                    $"tris={origTris}", $"tris={origTris}"));
            }

            var finalTris = workingMesh.Indices.Length / 3;
            candTotalTris += finalTris;
            candAcmrSum += MeshVertexCacheOptimizer.ComputeAcmr(workingMesh.Indices.Span);

            // Write candidate cooked asset (extract base mip0 when re-cooking mipmapped RGBA8 images)
            var baseImages = new RgbaTextureImage[model.Images.Length];
            for (var i = 0; i < model.Images.Length; i++)
            {
                var img = model.Images[i];
                if (img.PixelFormat == TexturePixelFormat.Rgba8 && img.MipCount > 1)
                {
                    var mip0Bytes = checked(img.Width * img.Height * 4);
                    baseImages[i] = new RgbaTextureImage(img.Width, img.Height, img.Pixels[..mip0Bytes], img.ColorSpace);
                }
                else
                {
                    baseImages[i] = img;
                }
            }

            var candModel = new StaticModelAsset(workingMesh, baseImages, model.Textures)
            {
                Lod1Mesh = model.Lod1Mesh,
                Lod2Mesh = model.Lod2Mesh,
                Colliders = model.Colliders,
                Sockets = model.Sockets
            };
            var destAssetPath = Path.Combine(candDir, assetEntry.AssetRelativePath.Replace('/', Path.DirectorySeparatorChar));
            var textureHashes = await candModel.WriteCookedAsync(destAssetPath, options.CompressTextures, textures, cancellationToken)
                .ConfigureAwait(false);
            candTextures.UnionWith(textureHashes);
            var destBytes = new FileInfo(destAssetPath).Length;
            candTotalBytes += destBytes;

            newSharedEntries.Add(assetEntry with
            {
                VertexCount = workingMesh.Vertices.Length,
                TriangleCount = finalTris,
                CompressedBytes = destBytes,
                TextureHashes = textureHashes,
                ContentSha256 = await GlbWorldPipeline.ComputeFileSha256Async(destAssetPath, cancellationToken).ConfigureAwait(false)
            });
        }

        refTotalBytes += SumTextureBytes(refDir, refTextures.Keys);
        candTotalBytes += SumTextureBytes(candDir, candTextures);

        // If any quality gate failed, do NOT publish candidate index!
        if (rejectedByQualityGate)
        {
            return new WorldOptimizationReport(
                WorldOptimizationReport.CurrentVersion,
                Accepted: false,
                DecisionReason: rejectionReason,
                ReferenceIndexPath: refFull,
                CandidateIndexPath: null,
                ReferenceTotalAssetBytes: refTotalBytes,
                CandidateTotalAssetBytes: candTotalBytes,
                ReferenceUniqueTriangles: refTotalTris,
                CandidateUniqueTriangles: candTotalTris,
                ReferenceAverageAcmr: acmrCount > 0 ? refAcmrSum / acmrCount : 0,
                CandidateAverageAcmr: acmrCount > 0 ? candAcmrSum / acmrCount : 0,
                InvariantsPreserved: false,
                Attempts: [.. attempts]);
        }

        // Copy region payloads preserving all semantic IDs, transforms, markers, portals, and colliders
        foreach (var rEntry in refIndex.Regions)
        {
            var srcReg = refIndex.ResolveSafePath(refDir, rEntry.PayloadRelativePath);
            var dstReg = Path.Combine(candDir, rEntry.PayloadRelativePath.Replace('/', Path.DirectorySeparatorChar));
            File.Copy(srcReg, dstReg, overwrite: true);
        }

        var candIndexPath = Path.Combine(candDir, CookedWorldIndex.FileName);
        var candIndex = refIndex with
        {
            WorldHash = refIndex.WorldHash + "-opt",
            SharedAssets = [.. newSharedEntries]
        };
        await candIndex.SaveAsync(candIndexPath, cancellationToken).ConfigureAwait(false);

        // Verify semantic invariants via DiffCookedWorlds (zero entity/transform/collider/metadata drift!)
        var diff = GlbWorldPipeline.DiffCookedWorlds(refFull, candIndexPath);
        var invariantsOk = !diff.HasSemanticChanges;
        if (!invariantsOk)
        {
            File.Delete(candIndexPath);
            return new WorldOptimizationReport(
                WorldOptimizationReport.CurrentVersion,
                Accepted: false,
                DecisionReason: $"Candidate altered {diff.Changes.Length} semantic entities/colliders and was rejected.",
                ReferenceIndexPath: refFull,
                CandidateIndexPath: null,
                ReferenceTotalAssetBytes: refTotalBytes,
                CandidateTotalAssetBytes: candTotalBytes,
                ReferenceUniqueTriangles: refTotalTris,
                CandidateUniqueTriangles: candTotalTris,
                ReferenceAverageAcmr: acmrCount > 0 ? refAcmrSum / acmrCount : 0,
                CandidateAverageAcmr: acmrCount > 0 ? candAcmrSum / acmrCount : 0,
                InvariantsPreserved: false,
                Attempts: [.. attempts]);
        }

        var appliedCount = attempts.Count(static a => a.Applied);
        var summary = appliedCount > 0
            ? $"Accepted candidate: {appliedCount} optimization(s) applied, all semantic/collider invariants preserved."
            : "Accepted candidate: no further profitable optimizations found; reference geometry preserved.";

        return new WorldOptimizationReport(
            WorldOptimizationReport.CurrentVersion,
            Accepted: true,
            DecisionReason: summary,
            ReferenceIndexPath: refFull,
            CandidateIndexPath: candIndexPath,
            ReferenceTotalAssetBytes: refTotalBytes,
            CandidateTotalAssetBytes: candTotalBytes,
            ReferenceUniqueTriangles: refTotalTris,
            CandidateUniqueTriangles: candTotalTris,
            ReferenceAverageAcmr: acmrCount > 0 ? refAcmrSum / acmrCount : 0,
            CandidateAverageAcmr: acmrCount > 0 ? candAcmrSum / acmrCount : 0,
            InvariantsPreserved: true,
            Attempts: [.. attempts]);
    }

    private static long SumTextureBytes(string worldDirectory, IEnumerable<string> hashes) =>
        hashes.Sum(hash => new FileInfo(Path.Combine(worldDirectory, CookedTextureStore.GetRelativePath(hash))).Length);

    private static (Vector3 Min, Vector3 Max) ComputeMeshBounds(ReadOnlySpan<MeshVertex> vertices)
    {
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        for (var i = 0; i < vertices.Length; i++)
        {
            var p = new Vector3(vertices[i].X, vertices[i].Y, vertices[i].Z);
            min = Vector3.Min(min, p);
            max = Vector3.Max(max, p);
        }
        return vertices.Length == 0 ? (Vector3.Zero, Vector3.Zero) : (min, max);
    }
}
