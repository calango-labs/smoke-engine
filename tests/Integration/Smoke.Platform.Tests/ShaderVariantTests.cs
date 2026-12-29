using Smoke.AssetTool;
using Smoke.Graphics.Abstractions;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class ShaderVariantTests
{
    [Fact]
    public void ShaderFeatureSet_ResolvesTransitiveDependenciesAndFormatsSuffix()
    {
        var set = new ShaderFeatureSet(
        [
            new("ALPHA_MASK", 0),
            new("WETNESS", 1, RequiredMask: 1UL << 0),
            new("RAIN_STREAKS", 2, RequiredMask: 1UL << 1),
            new("UNLIT", 3, ConflictMask: 1UL << 1)
        ]);

        var resolved = set.ResolveMask(1UL << 2);
        Assert.Equal((1UL << 0) | (1UL << 1) | (1UL << 2), resolved);
        Assert.Equal("_ALPHA_MASK_WETNESS_RAIN_STREAKS", set.FormatVariantSuffix(resolved));
        Assert.Equal(string.Empty, set.FormatVariantSuffix(0UL));
    }

    [Fact]
    public void ShaderFeatureSet_DetectsConflictsAndCycles()
    {
        var set = new ShaderFeatureSet(
        [
            new("A", 0),
            new("B", 1, RequiredMask: 1UL << 0),
            new("C", 2, ConflictMask: 1UL << 0)
        ]);

        Assert.Throws<InvalidOperationException>(() => set.ResolveMask((1UL << 1) | (1UL << 2)));
        Assert.False(set.TryResolveMask((1UL << 1) | (1UL << 2), out _));

        Assert.Throws<InvalidOperationException>(() => new ShaderFeatureSet(
        [
            new("X", 0, RequiredMask: 1UL << 1),
            new("Y", 1, RequiredMask: 1UL << 0)
        ]));
    }

    [Fact]
    public void MaterialShaderVariantSet_ResolvesExactDependencyAndFallback()
    {
        var features = new ShaderFeatureSet(
        [
            new("MASK", 0),
            new("WIND", 1, RequiredMask: 1UL << 0)
        ]);
        var baseHandle = new MaterialShaderHandle(1);
        var windHandle = new MaterialShaderHandle(2);
        var variants = new MaterialShaderVariantSet(features, baseHandle);
        variants.Register(1UL << 1, windHandle);

        Assert.Equal(windHandle, variants.Resolve(1UL << 1));
        Assert.Equal(windHandle, variants.Resolve((1UL << 0) | (1UL << 1)));
        Assert.Equal(baseHandle, variants.Resolve(1UL << 0));
        Assert.False(variants.TryResolve(1UL << 0, out _));
        Assert.True(variants.TryResolve(1UL << 1, out var exact));
        Assert.Equal(windHandle, exact);
    }

    [Fact]
    public void ShaderVariantPlanner_ExpandsDependenciesPrunesConflictsAndGuardsLimit()
    {
        var manifest = new ShaderVariantManifest
        {
            Compiler = "auto",
            Shaders =
            [
                new ShaderVariantEntry
                {
                    Name = "surface",
                    Source = "surface.slang",
                    Stage = "fragment",
                    EntryPoint = "fragMain",
                    Features =
                    [
                        new() { Name = "NORMAL_MAP" },
                        new() { Name = "WETNESS", Requires = ["NORMAL_MAP"] },
                        new() { Name = "UNLIT", Conflicts = ["WETNESS"] }
                    ]
                }
            ]
        };

        var batch = ShaderVariantPlanner.Plan(manifest, Path.GetTempPath());

        // Valid combinations:
        // 0: {}
        // 1: {NORMAL_MAP}
        // 3: {NORMAL_MAP, WETNESS}
        // 4: {UNLIT}
        // 5: {NORMAL_MAP, UNLIT}
        Assert.Equal(5, batch.Variants.Length);
        Assert.Equal("surface.frag.spv", batch.Variants[0].OutputFileName);
        Assert.Equal(ShaderCompilerKind.Slang, batch.Variants[0].CompilerKind);
        Assert.Contains("-entry", batch.Variants[0].CompilerArguments);
        Assert.Contains("fragMain", batch.Variants[0].CompilerArguments);
        Assert.Contains(batch.Variants, v => v.OutputFileName == "surface.normal_map.wetness.frag.spv" && v.FeatureMask == 3UL);
        Assert.DoesNotContain(batch.Variants, v => v.OutputFileName.Contains("wetness.unlit"));

        manifest.Shaders[0].MaxVariants = 2;
        Assert.Throws<InvalidDataException>(() => ShaderVariantPlanner.Plan(manifest, Path.GetTempPath()));
    }

    [Fact]
    public void ShaderVariantCompiler_CompilesAndVerifiesSlangVariantsWhenAvailable()
    {
        if (ShaderVariantCompiler.FindCompiler(ShaderCompilerKind.Slang) is null)
            return;

        var tempDir = Path.Combine(Path.GetTempPath(), "smoke-slang-variants-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var sourcePath = Path.Combine(tempDir, "test_variant.slang");
            File.WriteAllText(sourcePath, """
                struct FragmentInput {
                    float4 position : SV_Position;
                    float2 uv : TEXCOORD0;
                };

                [shader("fragment")]
                float4 fragMain(FragmentInput input) : SV_Target {
                    float3 color = float3(input.uv, 0.5);
                #ifdef TINT
                    color *= float3(1.0, 0.5, 0.25);
                #endif
                #ifdef BRIGHT
                    color *= 1.5;
                #endif
                    return float4(color, 1.0);
                }
                """);

            var outDir = Path.Combine(tempDir, "out");
            var manifest = new ShaderVariantManifest
            {
                Compiler = "slang",
                Shaders =
                [
                    new ShaderVariantEntry
                    {
                        Name = "test_variant",
                        Source = sourcePath,
                        Stage = "fragment",
                        EntryPoint = "fragMain",
                        Features =
                        [
                            new() { Name = "TINT" },
                            new() { Name = "BRIGHT", Requires = ["TINT"] }
                        ]
                    }
                ]
            };

            var batch = ShaderVariantPlanner.Plan(manifest, tempDir);
            Assert.Equal(3, batch.Variants.Length);

            var exitCode = ShaderVariantCompiler.Compile(batch, outDir);
            Assert.Equal(0, exitCode);

            var verifyErrors = new List<string>();
            ShaderVariantCompiler.Verify(batch, outDir, (file, message) => verifyErrors.Add($"{file}: {message}"));
            Assert.Empty(verifyErrors);

            foreach (var variant in batch.Variants)
            {
                var bytes = File.ReadAllBytes(Path.Combine(outDir, variant.OutputFileName));
                var desc = new MaterialShaderDescription
                {
                    Name = variant.OutputFileName,
                    FragmentSpirv = bytes
                };
                desc.Validate();
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ShaderFeatureSet_SupportsBit63()
    {
        var set = new ShaderFeatureSet(
        [
            new("BASE", 0),
            new("HIGH", 63, RequiredMask: 1UL << 0)
        ]);

        var resolved = set.ResolveMask(1UL << 63);
        Assert.Equal((1UL << 0) | (1UL << 63), resolved);
        Assert.Equal("_BASE_HIGH", set.FormatVariantSuffix(resolved));
    }

    [Fact]
    public void ShaderVariantPlanner_RejectsPathTraversalAndBadDefinesAndNullSpecs()
    {
        var traversal = new ShaderVariantManifest
        {
            Shaders = [new ShaderVariantEntry { Name = "../escape", Source = "a.slang", Stage = "fragment" }]
        };
        Assert.Throws<InvalidDataException>(() => ShaderVariantPlanner.Plan(traversal, Path.GetTempPath()));

        var dupDefine = new ShaderVariantManifest
        {
            Shaders =
            [
                new ShaderVariantEntry
                {
                    Name = "dup",
                    Source = "a.slang",
                    Stage = "fragment",
                    Features = [new() { Name = "A", Define = "SHARED" }, new() { Name = "B", Define = "SHARED" }]
                }
            ]
        };
        Assert.Throws<InvalidDataException>(() => ShaderVariantPlanner.Plan(dupDefine, Path.GetTempPath()));

        var badDefine = new ShaderVariantManifest
        {
            Shaders =
            [
                new ShaderVariantEntry
                {
                    Name = "bad",
                    Source = "a.slang",
                    Stage = "fragment",
                    Features = [new() { Name = "A", Define = "BAD=1 -O0" }]
                }
            ]
        };
        Assert.Throws<InvalidDataException>(() => ShaderVariantPlanner.Plan(badDefine, Path.GetTempPath()));

        var nullReq = new ShaderVariantManifest
        {
            Shaders =
            [
                new ShaderVariantEntry
                {
                    Name = "nullreq",
                    Source = "a.slang",
                    Stage = "fragment",
                    Features = [new() { Name = "A", Requires = [null!] }]
                }
            ]
        };
        Assert.Throws<InvalidDataException>(() => ShaderVariantPlanner.Plan(nullReq, Path.GetTempPath()));
    }

    [Fact]
    public void ShaderVariantPlanner_HandlesForwardAndReverseRequirementsWithoutDuplicates()
    {
        var manifest = new ShaderVariantManifest
        {
            Shaders =
            [
                new ShaderVariantEntry
                {
                    Name = "fwd",
                    Source = "fwd.frag",
                    Stage = "fragment",
                    EntryPoint = "customMain",
                    Features =
                    [
                        new() { Name = "A", Requires = ["B"] },
                        new() { Name = "B" },
                        new() { Name = "C", Requires = ["B"] }
                    ]
                }
            ]
        };

        var batch = ShaderVariantPlanner.Plan(manifest, Path.GetTempPath());
        // Valid closed subsets: {}, {B}, {A,B}, {B,C}, {A,B,C}
        Assert.Equal(5, batch.Variants.Length);
        Assert.Contains("-fentry-point=customMain", batch.Variants[0].CompilerArguments);
    }

    [Fact]
    public void ShaderVariantCompiler_RejectsSingleOverrideForMixedCompilersAndCompilesGlsl()
    {
        var mixed = new ShaderVariantManifest
        {
            Compiler = "auto",
            Shaders =
            [
                new ShaderVariantEntry { Name = "s", Source = "s.slang", Stage = "fragment", EntryPoint = "fragMain" },
                new ShaderVariantEntry { Name = "g", Source = "g.frag", Stage = "fragment", EntryPoint = "main" }
            ]
        };
        var mixedBatch = ShaderVariantPlanner.Plan(mixed, Path.GetTempPath());
        var dummyOut = Path.Combine(Path.GetTempPath(), "smoke-mixed-" + Guid.NewGuid().ToString("N"));
        try
        {
            Assert.Throws<InvalidDataException>(() => ShaderVariantCompiler.Compile(mixedBatch, dummyOut, "dummy-compiler"));
        }
        finally
        {
            if (Directory.Exists(dummyOut))
                Directory.Delete(dummyOut, recursive: true);
        }

        if (ShaderVariantCompiler.FindCompiler(ShaderCompilerKind.Glsl) is null)
            return;

        var tempDir = Path.Combine(Path.GetTempPath(), "smoke-glsl-variants-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var sourcePath = Path.Combine(tempDir, "test_variant.frag");
            File.WriteAllText(sourcePath, """
                #version 450
                layout(location = 0) out vec4 outColor;
                void main() {
                    vec3 color = vec3(0.5);
                #ifdef TINT
                    color *= vec3(1.0, 0.5, 0.25);
                #endif
                    outColor = vec4(color, 1.0);
                }
                """);

            var outDir = Path.Combine(tempDir, "out");
            var manifest = new ShaderVariantManifest
            {
                Compiler = "glsl",
                Shaders =
                [
                    new ShaderVariantEntry
                    {
                        Name = "test_variant",
                        Source = sourcePath,
                        Stage = "fragment",
                        EntryPoint = "main",
                        Features = [new() { Name = "TINT" }]
                    }
                ]
            };

            var batch = ShaderVariantPlanner.Plan(manifest, tempDir);
            Assert.Equal(2, batch.Variants.Length);
            Assert.Equal(0, ShaderVariantCompiler.Compile(batch, outDir));

            var verifyErrors = new List<string>();
            ShaderVariantCompiler.Verify(batch, outDir, (file, message) => verifyErrors.Add($"{file}: {message}"));
            Assert.Empty(verifyErrors);

            // Missing source should be reported via callback instead of throwing.
            File.Delete(sourcePath);
            ShaderVariantCompiler.Verify(batch, outDir, (file, message) => verifyErrors.Add($"{file}: {message}"));
            Assert.NotEmpty(verifyErrors);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }
}
