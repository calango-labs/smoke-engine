using Smoke.Graphics.Abstractions;
using Smoke.Mathematics;
using Smoke.Platform.Tests.VisualTesting;
using System.Numerics;
using System.Text.Json;
using Xunit;

namespace Smoke.Platform.Tests;

[Trait("Category", "VisualPortable")]
public sealed class VisualComparisonTests
{
    private static VisualImageBuffer CreatePatternBuffer(int width, int height, TextureColorSpace colorSpace = TextureColorSpace.Srgb)
    {
        var bytes = new byte[checked(width * height * 4)];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var offset = (y * width + x) * 4;
                bytes[offset] = (byte)(20 + (x * 200) / Math.Max(1, width - 1));
                bytes[offset + 1] = (byte)(40 + (y * 180) / Math.Max(1, height - 1));
                bytes[offset + 2] = (byte)(x < width / 2 ? 220 : 30);
                bytes[offset + 3] = (byte)(128 + ((x + y) % 120));
            }
        }
        return new VisualImageBuffer(width, height, bytes, colorSpace, VisualImageOrientation.TopDown);
    }

    private static VisualImageBuffer CloneWithPixel(VisualImageBuffer source, int x, int y, byte r, byte g, byte b, byte a)
    {
        var copy = source.Pixels.ToArray();
        var offset = (y * source.Width + x) * 4;
        copy[offset] = r;
        copy[offset + 1] = g;
        copy[offset + 2] = b;
        copy[offset + 3] = a;
        return new VisualImageBuffer(source.Width, source.Height, copy, source.ColorSpace, source.Orientation, source.PixelFormat);
    }

    private static VisualCaptureMetadata CreateSyntheticCaptureMetadata(int width, int height) =>
        new(
            Backend: "synthetic-cpu",
            DeviceName: "Headless CPU fixture",
            ApiVersion: null,
            IsDiscrete: null,
            VendorId: null,
            DeviceId: null,
            DriverVersion: null,
            SurfaceFormat: "R8G8B8A8Srgb",
            ColorSpace: TextureColorSpace.Srgb,
            Orientation: VisualImageOrientation.TopDown,
            PixelFormat: TexturePixelFormat.Rgba8,
            Width: width,
            Height: height,
            Preset: "portable",
            Seed: VisualBeaconFlightScene.DefaultSeed,
            WarmupFrames: 0);

    private static string CreateTempDirectory(string label)
    {
        var path = Path.Combine(Path.GetTempPath(), $"smoke-visual-{label}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTempDirectory(string path)
    {
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
    }

    [Fact]
    public void IdenticalImagesPassWithZeroErrorAndNoDiffBounds()
    {
        var image = CreatePatternBuffer(8, 6);
        var result = VisualImageComparer.Compare(image, image, new VisualComparisonOptions());

        Assert.True(result.Passed);
        Assert.Null(result.FailureCode);
        Assert.NotNull(result.Metrics);
        var m = result.Metrics!.Value;
        Assert.Equal(48, m.TotalPixels);
        Assert.Equal(0, m.MaskedPixels);
        Assert.Equal(48, m.ValidPixels);
        Assert.Equal(0, m.DivergentPixels);
        Assert.Equal(0.0, m.DivergentFraction);
        Assert.Equal(0, m.MaxChannelError);
        Assert.Equal(0.0, m.MeanChannelError);
        Assert.Null(m.DiffBounds);
        Assert.NotNull(result.DiffImage);
    }

    [Fact]
    public void SingleDivergentPixelFailsWithExactBoundsAndHighlightedDiff()
    {
        var reference = CreatePatternBuffer(8, 6);
        var refOffset = (3 * 8 + 5) * 4;
        var span = reference.Pixels.Span;
        var actual = CloneWithPixel(reference, 5, 3, (byte)(span[refOffset] ^ 0x40), span[refOffset + 1], span[refOffset + 2], span[refOffset + 3]);

        var result = VisualImageComparer.Compare(actual, reference, new VisualComparisonOptions());

        Assert.False(result.Passed);
        Assert.Equal(VisualImageComparer.RegressionCode, result.FailureCode);
        var m = result.Metrics!.Value;
        Assert.Equal(1, m.DivergentPixels);
        Assert.Equal(48, m.ValidPixels);
        Assert.Equal(1.0 / 48.0, m.DivergentFraction, 12);
        Assert.Equal(new VisualDiffBounds(5, 3, 1, 1), m.DiffBounds);

        var diffOffset = (3 * 8 + 5) * 4;
        Assert.Equal(255, result.DiffImage!.Pixels.Span[diffOffset]);
    }

    [Fact]
    public void SwappedRedBlueChannelsAreDetected()
    {
        var reference = CreatePatternBuffer(8, 6);
        var swapped = reference.SwapRedBlue();

        var result = VisualImageComparer.Compare(swapped, reference, new VisualComparisonOptions());

        Assert.False(result.Passed);
        Assert.Equal(VisualImageComparer.RegressionCode, result.FailureCode);
        Assert.True(result.Metrics!.Value.DivergentPixels > 0);
        Assert.True(result.Metrics.Value.MaxChannelError > 100);
    }

    [Fact]
    public void VerticalFlipIsDetectedBothAsOrientationMismatchAndPixelMismatch()
    {
        var reference = CreatePatternBuffer(8, 6);
        var flippedWithFlag = reference.FlipVertical();

        var orientationResult = VisualImageComparer.Compare(flippedWithFlag, reference, new VisualComparisonOptions());
        Assert.False(orientationResult.Passed);
        Assert.Equal(VisualImageComparer.OrientationMismatchCode, orientationResult.FailureCode);

        var flippedSameFlag = new VisualImageBuffer(
            flippedWithFlag.Width,
            flippedWithFlag.Height,
            flippedWithFlag.Pixels,
            flippedWithFlag.ColorSpace,
            VisualImageOrientation.TopDown);
        var pixelResult = VisualImageComparer.Compare(flippedSameFlag, reference, new VisualComparisonOptions());
        Assert.False(pixelResult.Passed);
        Assert.Equal(VisualImageComparer.RegressionCode, pixelResult.FailureCode);
        Assert.True(pixelResult.Metrics!.Value.DivergentPixels > 0);
    }

    [Fact]
    public void AlphaModeControlsWhetherAlphaOnlyDifferencesFail()
    {
        var reference = CreatePatternBuffer(4, 4);
        var span = reference.Pixels.Span;
        var actual = CloneWithPixel(reference, 2, 1, span[(1 * 4 + 2) * 4], span[(1 * 4 + 2) * 4 + 1], span[(1 * 4 + 2) * 4 + 2], (byte)(span[(1 * 4 + 2) * 4 + 3] ^ 20));

        var compareAlpha = VisualImageComparer.Compare(actual, reference, new VisualComparisonOptions { AlphaMode = VisualAlphaComparisonMode.Compare });
        Assert.False(compareAlpha.Passed);
        Assert.Equal(1, compareAlpha.Metrics!.Value.DivergentPixels);
        Assert.Equal(new VisualDiffBounds(2, 1, 1, 1), compareAlpha.Metrics.Value.DiffBounds);

        var ignoreAlpha = VisualImageComparer.Compare(actual, reference, new VisualComparisonOptions { AlphaMode = VisualAlphaComparisonMode.Ignore });
        Assert.True(ignoreAlpha.Passed);
        Assert.Equal(0, ignoreAlpha.Metrics!.Value.DivergentPixels);
        Assert.Equal(0, ignoreAlpha.Metrics.Value.MaxChannelError);
    }

    [Fact]
    public void ExactChannelAndFractionBoundariesPassAndOneStepPastFails()
    {
        var reference = new VisualImageBuffer(2, 2, new byte[16]);
        var bytes = new byte[16];
        bytes[0] = 10; // pixel (0,0): R diff = 10
        var actual = new VisualImageBuffer(2, 2, bytes);

        var equalChannelTol = VisualImageComparer.Compare(actual, reference, new VisualComparisonOptions { ChannelTolerance = 10, MaxDivergentFraction = 0.0 });
        Assert.True(equalChannelTol.Passed);
        Assert.Equal(0, equalChannelTol.Metrics!.Value.DivergentPixels);
        Assert.Equal(10, equalChannelTol.Metrics.Value.MaxChannelError);

        var oneOverChannelTol = VisualImageComparer.Compare(actual, reference, new VisualComparisonOptions { ChannelTolerance = 9, MaxDivergentFraction = 0.0 });
        Assert.False(oneOverChannelTol.Passed);
        Assert.Equal(1, oneOverChannelTol.Metrics!.Value.DivergentPixels);

        var equalFraction = VisualImageComparer.Compare(actual, reference, new VisualComparisonOptions { ChannelTolerance = 9, MaxDivergentFraction = 0.25 });
        Assert.True(equalFraction.Passed);
        Assert.Equal(0.25, equalFraction.Metrics!.Value.DivergentFraction);

        var underFraction = VisualImageComparer.Compare(actual, reference, new VisualComparisonOptions { ChannelTolerance = 9, MaxDivergentFraction = 0.249999 });
        Assert.False(underFraction.Passed);
    }

    [Fact]
    public void MasksDeduplicateOverlapsAndRejectFullOrInvalidMasks()
    {
        var reference = new VisualImageBuffer(4, 4, new byte[4 * 4 * 4]);
        var actual = CloneWithPixel(reference, 0, 0, 200, 0, 0, 0);

        VisualMaskRectangle[] overlapping =
        [
            new(0, 0, 2, 2, "HUD clock"),
            new(1, 0, 2, 2, "Overlapping watermark")
        ];
        var masked = VisualImageComparer.Compare(actual, reference, new VisualComparisonOptions { Masks = overlapping });
        Assert.True(masked.Passed);
        Assert.Equal(6, masked.Metrics!.Value.MaskedPixels); // union of [0..2)x[0..2) and [1..3)x[0..2) = 3x2 = 6
        Assert.Equal(10, masked.Metrics.Value.ValidPixels);
        Assert.Equal(0, masked.Metrics.Value.DivergentPixels);

        Assert.Throws<ArgumentException>(() => VisualImageComparer.Compare(actual, reference,
            new VisualComparisonOptions { Masks = [new(0, 0, 4, 4, "Whole screen")] }));
        Assert.Throws<ArgumentException>(() => VisualImageComparer.Compare(actual, reference,
            new VisualComparisonOptions { Masks = [new(0, 0, 1, 1, "   ")] }));
        Assert.Throws<ArgumentOutOfRangeException>(() => VisualImageComparer.Compare(actual, reference,
            new VisualComparisonOptions { Masks = [new(3, 0, 2, 1, "Overflow right")] }));
        Assert.Throws<ArgumentOutOfRangeException>(() => VisualImageComparer.Compare(actual, reference,
            new VisualComparisonOptions { Masks = [new(0, 0, 0, 1, "Zero width")] }));
        Assert.Throws<ArgumentOutOfRangeException>(() => VisualImageComparer.Compare(actual, reference,
            new VisualComparisonOptions { ChannelTolerance = -1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => VisualImageComparer.Compare(actual, reference,
            new VisualComparisonOptions { ChannelTolerance = 256 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => VisualImageComparer.Compare(actual, reference,
            new VisualComparisonOptions { MaxDivergentFraction = double.NaN }));
        Assert.Throws<ArgumentOutOfRangeException>(() => VisualImageComparer.Compare(actual, reference,
            new VisualComparisonOptions { MaxDivergentFraction = 1.1 }));
    }

    [Fact]
    public void BufferRejectsOverflowAndIncompatibleDimensionsColorSpaceOrFormat()
    {
        Assert.Throws<OverflowException>(() => new VisualImageBuffer(65536, 65536, Array.Empty<byte>()));
        Assert.Throws<ArgumentException>(() => new VisualImageBuffer(4, 4, new byte[12]));
        Assert.Throws<ArgumentException>(() => new VisualImageBuffer(4, 4, new byte[64], pixelFormat: TexturePixelFormat.Bc1Rgba));

        var a = CreatePatternBuffer(8, 6, TextureColorSpace.Srgb);
        var b = CreatePatternBuffer(6, 6, TextureColorSpace.Srgb);
        var dimResult = VisualImageComparer.Compare(a, b, new VisualComparisonOptions());
        Assert.False(dimResult.Passed);
        Assert.Equal(VisualImageComparer.DimensionMismatchCode, dimResult.FailureCode);

        var c = CreatePatternBuffer(8, 6, TextureColorSpace.Linear);
        var spaceResult = VisualImageComparer.Compare(a, c, new VisualComparisonOptions());
        Assert.False(spaceResult.Passed);
        Assert.Equal(VisualImageComparer.ColorSpaceMismatchCode, spaceResult.FailureCode);
    }

    [Fact]
    public void StrictPngCodecRejectsCorruptedSignatureCrcTruncationAndTrailingBytes()
    {
        var image = CreatePatternBuffer(4, 4);
        var validPng = VisualPngCodec.Encode(image);
        var decoded = VisualPngCodec.Decode(validPng);
        Assert.Equal(image.Width, decoded.Width);
        Assert.Equal(image.Height, decoded.Height);
        Assert.True(image.Pixels.Span.SequenceEqual(decoded.Pixels.Span));

        var badSig = validPng.ToArray();
        badSig[0] = 0;
        Assert.Throws<InvalidDataException>(() => VisualPngCodec.Decode(badSig));

        var truncated = validPng[..^6];
        Assert.Throws<InvalidDataException>(() => VisualPngCodec.Decode(truncated));

        var badCrc = validPng.ToArray();
        badCrc[16] ^= 0xFF; // flip inside IHDR data without updating CRC
        Assert.Throws<InvalidDataException>(() => VisualPngCodec.Decode(badCrc));

        var trailing = new byte[validPng.Length + 1];
        validPng.CopyTo(trailing, 0);
        trailing[^1] = 0xAA;
        Assert.Throws<InvalidDataException>(() => VisualPngCodec.Decode(trailing));
    }

    [Theory]
    [InlineData("actual.png", false)]
    [InlineData("diff.png", false)]
    [InlineData("visual.json", false)]
    [InlineData("actual.png", true)]
    public void EvaluationRejectsReferenceCollisionsBeforeWriting(string artifact, bool candidateMode)
    {
        var root = CreateTempDirectory("reference-collision");
        try
        {
            var directory = VisualPathRules.GetPartDirectory(root, "flight", "approach");
            Directory.CreateDirectory(directory);
            var reference = Path.Combine(directory, artifact);
            var original = VisualPngCodec.Encode(CreatePatternBuffer(4, 4));
            File.WriteAllBytes(reference, original);

            Assert.Throws<ArgumentException>("referencePath", () => VisualEvaluationRunner.Evaluate(
                root, "flight", "approach", CreatePatternBuffer(8, 6), reference, "portable",
                new VisualComparisonOptions(), CreateSyntheticCaptureMetadata(8, 6),
                60, 60, 5, "gameplay", candidateMode));

            Assert.Equal(original, File.ReadAllBytes(reference));
            Assert.Single(Directory.GetFiles(directory));
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void MissingReferenceFailsWithoutSelfApprovingAndPromotionIsExplicit()
    {
        var root = CreateTempDirectory("missing-ref");
        try
        {
            var runDir = Path.Combine(root, "run-1");
            var refsDir = Path.Combine(root, "refs");
            var profile = VisualReferenceStore.GetProfileKey("synthetic-cpu", "portable", 8, 6);
            var refPath = VisualReferenceStore.GetReferencePath(refsDir, "beacon-flight", "approach", profile);
            var actual = CreatePatternBuffer(8, 6);

            var outcome = VisualEvaluationRunner.Evaluate(
                runDir, "beacon-flight", "approach", actual, refPath, profile,
                new VisualComparisonOptions(), CreateSyntheticCaptureMetadata(8, 6),
                frameIndex: 60, simulationStep: 60, presentedFrameIndex: 5, view: "gameplay");

            Assert.Equal("failed", outcome.Report.Status);
            Assert.False(File.Exists(refPath));
            Assert.True(File.Exists(outcome.ActualPath));
            Assert.True(File.Exists(outcome.ReportPath));
            Assert.Contains(outcome.Report.Issues, static i => i.Code == VisualEvaluationRunner.ReferenceMissingCode);

            var candidateRun = Path.Combine(root, "run-candidate");
            var candidate = VisualEvaluationRunner.Evaluate(
                candidateRun, "beacon-flight", "approach", actual, refPath, profile,
                new VisualComparisonOptions(), CreateSyntheticCaptureMetadata(8, 6),
                frameIndex: 60, simulationStep: 60, presentedFrameIndex: 5, view: "gameplay", candidateMode: true);
            Assert.Equal("passed", candidate.Report.Status);
            Assert.Equal("candidate", candidate.Report.Mode);
            Assert.False(File.Exists(refPath));

            VisualReferenceStore.PromoteCandidate(candidate.ActualPath, refPath, overwriteApproved: false);
            Assert.True(File.Exists(refPath));
            Assert.Throws<IOException>(() => VisualReferenceStore.PromoteCandidate(candidate.ActualPath, refPath, overwriteApproved: false));

            VisualReferenceStore.PromoteCandidate(candidate.ActualPath, refPath, overwriteApproved: true);
            Assert.True(File.Exists(refPath));
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void ControlledRegressionProducesContractV1ReportDiffAndPreservesReference()
    {
        var root = CreateTempDirectory("regression");
        try
        {
            var runDir = Path.Combine(root, "run-reg");
            var refsDir = Path.Combine(root, "refs");
            var profile = VisualReferenceStore.GetProfileKey("synthetic-cpu", "portable", 12, 8);
            var refPath = VisualReferenceStore.GetReferencePath(refsDir, "beacon-flight", "approach", profile);
            var reference = CreatePatternBuffer(12, 8);
            VisualPngCodec.SaveToFileAtomic(refPath, reference);
            var originalHash = VisualReferenceStore.ComputeSha256Hex(File.ReadAllBytes(refPath));

            var regressed = CloneWithPixel(reference, 3, 2, 255, 0, 255, 255);
            regressed = CloneWithPixel(regressed, 6, 5, 0, 255, 0, 255);

            var outcome = VisualEvaluationRunner.Evaluate(
                runDir, "beacon-flight", "approach", regressed, refPath, profile,
                new VisualComparisonOptions
                {
                    ChannelTolerance = 0,
                    MaxDivergentFraction = 0.0,
                    Masks = [new(10, 6, 2, 2, "Bottom-right diagnostic corner")]
                },
                CreateSyntheticCaptureMetadata(12, 8),
                frameIndex: 60, simulationStep: 60, presentedFrameIndex: 7, view: "gameplay");

            Assert.Equal("failed", outcome.Report.Status);
            Assert.NotNull(outcome.DiffPath);
            Assert.True(File.Exists(outcome.DiffPath!));
            Assert.Equal(originalHash, VisualReferenceStore.ComputeSha256Hex(File.ReadAllBytes(refPath)));

            var decodedDiff = VisualPngCodec.LoadFromFile(outcome.DiffPath!);
            Assert.Equal(12, decodedDiff.Width);
            Assert.Equal(8, decodedDiff.Height);

            using var json = JsonDocument.Parse(File.ReadAllBytes(outcome.ReportPath));
            var rootObj = json.RootElement;
            Assert.Equal(1, rootObj.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("visual", rootObj.GetProperty("kind").GetString());
            Assert.Equal("beacon-flight", rootObj.GetProperty("scenario").GetString());
            Assert.Equal("approach", rootObj.GetProperty("checkpoint").GetString());
            Assert.Equal(60, rootObj.GetProperty("frameIndex").GetInt32());
            Assert.Equal(60, rootObj.GetProperty("simulationStep").GetInt32());
            Assert.Equal(7UL, rootObj.GetProperty("presentedFrameIndex").GetUInt64());
            Assert.Equal("failed", rootObj.GetProperty("status").GetString());
            Assert.Equal(VisualImageComparer.RegressionCode, rootObj.GetProperty("issues")[0].GetProperty("code").GetString());

            var bounds = rootObj.GetProperty("metrics").GetProperty("diffBounds");
            Assert.Equal(3, bounds.GetProperty("x").GetInt32());
            Assert.Equal(2, bounds.GetProperty("y").GetInt32());
            Assert.Equal(4, bounds.GetProperty("width").GetInt32());
            Assert.Equal(4, bounds.GetProperty("height").GetInt32());

            var artifacts = rootObj.GetProperty("artifacts");
            Assert.Equal("visual.json", artifacts.GetProperty("report").GetString());
            Assert.Equal("actual.png", artifacts.GetProperty("actual").GetString());
            Assert.Equal("diff.png", artifacts.GetProperty("diff").GetString());
            Assert.False(Path.IsPathRooted(artifacts.GetProperty("reference").GetString()!));

            // Dimension mismatch also preserves reference untouched.
            var wrongSize = CreatePatternBuffer(10, 8);
            var dimOutcome = VisualEvaluationRunner.Evaluate(
                Path.Combine(root, "run-dim"), "beacon-flight", "approach", wrongSize, refPath, profile,
                new VisualComparisonOptions(), CreateSyntheticCaptureMetadata(10, 8),
                frameIndex: 60, simulationStep: 60, presentedFrameIndex: 8, view: "gameplay");
            Assert.Equal("failed", dimOutcome.Report.Status);
            Assert.Contains(dimOutcome.Report.Issues, static i => i.Code == VisualImageComparer.DimensionMismatchCode);
            Assert.Equal(originalHash, VisualReferenceStore.ComputeSha256Hex(File.ReadAllBytes(refPath)));
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void PathSegmentValidatorRejectsTraversalAndUnsafeNames()
    {
        Assert.Equal("beacon-flight", VisualPathRules.ValidateSegment("beacon-flight", "scenario"));
        Assert.Equal("approach.v1_a", VisualPathRules.ValidateSegment("approach.v1_a", "checkpoint"));

        string[] invalid = ["", " ", "../escape", "a/b", "a\\b", "Upper", "trailing.", "con", "nul.txt", new string('a', 65)];
        foreach (var bad in invalid)
            Assert.Throws<ArgumentException>(() => VisualPathRules.ValidateSegment(bad, "segment"));
    }

    [Fact]
    public void BeaconFlightSceneAdvancesDeterministicallyToApproachCheckpoint()
    {
        var (host, fixture, frameIndex, simulationStep) = VisualBeaconFlightScene.CreateAtApproachCheckpoint();
        using (host)
        {
            Assert.Equal(60, frameIndex);
            Assert.Equal(60, simulationStep);
            Assert.True(Vector3.Distance(new Vector3(0f, 2f, -8f), fixture.ShipPosition) < 1e-4f,
                $"Expected ship near (0, 2, -8) after 60 fixed steps, got {fixture.ShipPosition}.");
            Assert.Equal(new Vector3(0f, 2f, -12f), fixture.BeaconPosition);

            fixture.ApplyUnambiguousMutation();
            Assert.NotEqual(new Vector3(0f, 2f, -8f), fixture.ShipPosition);
        }
    }

    [Fact]
    public void HardwarePolicySkipsOptionalAndFailsMandatoryWhenUnavailable()
    {
        var optional = VisualHardwarePolicy.EvaluateAvailability(available: false, required: false, "no GPU");
        Assert.Equal("skipped", optional.Status);
        Assert.False(optional.ShouldFail);

        var required = VisualHardwarePolicy.EvaluateAvailability(available: false, required: true, "no GPU");
        Assert.Equal("error", required.Status);
        Assert.True(required.ShouldFail);
        Assert.Equal(VisualHardwarePolicy.UnavailableCode, required.Code);
    }

    // ---- Contract tests over mocked backends (NOT proof of real Vulkan behavior) ----

    [Fact]
    public void CaptureControllerRejectsDefaultUnsupportedBackend()
    {
        var root = CreateTempDirectory("unsupported");
        try
        {
            var renderer = new UnsupportedMockRenderer();
            using var controller = new VisualCaptureController();
            var started = controller.BeginCapture(renderer, new VisualCaptureRequest(Path.Combine(root, "out.png"), 4, 4), TestContext.Current.CancellationToken);
            Assert.False(started);
            Assert.Equal("error", controller.CurrentOutcome!.Status);
            Assert.Equal(VisualCaptureController.UnsupportedCode, controller.CurrentOutcome.ErrorCode);
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public async Task CaptureControllerHandlesDelayedSubmissionNonBlockingReadWriteFailureAndStaleFile()
    {
        var root = CreateTempDirectory("controller");
        try
        {
            var expectedImage = CreatePatternBuffer(4, 4);
            var outPath = Path.Combine(root, "capture.png");

            // 1. Happy path: loading frames -> warmup -> delayed submission -> GPU completion 1 frame later -> save + verify.
            var mock = new ScriptedMockRenderer(expectedImage) { IsLoadingScene = true };
            using (var controller = new VisualCaptureController())
            {
                Assert.True(controller.BeginCapture(mock, new VisualCaptureRequest(outPath, 4, 4, WarmupFrames: 2), TestContext.Current.CancellationToken));
                Assert.True(mock.FrameReadbackEnabled);

                // Loading frame is ignored.
                Assert.True(controller.OnAfterPresent(mock, 4, 4, 60, 60));
                Assert.Equal(0, mock.RequestCount);

                // Loading finishes; first present enters WarmingUp.
                mock.IsLoadingScene = false;
                mock.PresentedFrameCount = 1;
                Assert.True(controller.OnAfterPresent(mock, 4, 4, 60, 60));

                // 2 warmup presents.
                mock.PresentedFrameCount = 2;
                Assert.True(controller.OnAfterPresent(mock, 4, 4, 60, 60));
                Assert.Equal(0, mock.RequestCount);
                mock.PresentedFrameCount = 3;
                Assert.True(controller.OnAfterPresent(mock, 4, 4, 60, 60));
                Assert.Equal(1, mock.RequestCount);

                // Next present did NOT consume the request yet.
                mock.PresentedFrameCount = 4;
                Assert.True(controller.OnAfterPresent(mock, 4, 4, 60, 60));
                Assert.True(controller.IsActive);

                // Frame 5 submits readback, GPU fence NOT signaled yet (non-blocking!).
                mock.PresentedFrameCount = 5;
                mock.SubmitCaptured(5, ready: false);
                Assert.True(controller.OnAfterPresent(mock, 4, 4, 62, 61));
                Assert.Equal(0, mock.BlockingWaitCalls);

                // Frame 6 presents while frame 5 completes on GPU.
                mock.PresentedFrameCount = 6;
                mock.MarkCaptureReady();
                Assert.False(controller.OnAfterPresent(mock, 4, 4, 60, 60));
                Assert.False(mock.FrameReadbackEnabled); // restored!

                var outcome = await controller.WaitForCompletionAsync();
                Assert.True(outcome.Succeeded);
                Assert.Equal(62, outcome.FrameIndex);
                Assert.Equal(61, outcome.SimulationStep);
                Assert.Equal(5UL, outcome.PresentedFrameIndex);
                Assert.True(File.Exists(outPath));
                var saved = VisualPngCodec.LoadFromFile(outPath);
                Assert.True(expectedImage.Pixels.Span.SequenceEqual(saved.Pixels.Span));
            }

            // 2. Stale pre-existing file must NOT be trusted if save produces no new file.
            var stalePath = Path.Combine(root, "stale.png");
            VisualPngCodec.SaveToFileAtomic(stalePath, expectedImage);
            var staleMock = new ScriptedMockRenderer(expectedImage);
            using (var controller = new VisualCaptureController())
            {
                Assert.True(controller.BeginCapture(staleMock, new VisualCaptureRequest(
                    stalePath, 4, 4, WarmupFrames: 0, SaveAsyncOverride: static (_, _) => Task.CompletedTask), TestContext.Current.CancellationToken));
                PumpImmediateCapture(controller, staleMock);
                var outcome = await controller.WaitForCompletionAsync();
                Assert.False(outcome.Succeeded);
                Assert.Equal(VisualCaptureController.StaleOutputCode, outcome.ErrorCode);
                Assert.False(staleMock.FrameReadbackEnabled);
            }

            // 3. Write failure reports VISUAL_WRITE_FAILED and restores setting.
            var failMock = new ScriptedMockRenderer(expectedImage);
            using (var controller = new VisualCaptureController())
            {
                Assert.True(controller.BeginCapture(failMock, new VisualCaptureRequest(
                    Path.Combine(root, "fail.png"), 4, 4, WarmupFrames: 0,
                    SaveAsyncOverride: static (_, _) => throw new IOException("disk full")), TestContext.Current.CancellationToken));
                PumpImmediateCapture(controller, failMock);
                var outcome = await controller.WaitForCompletionAsync();
                Assert.False(outcome.Succeeded);
                Assert.Equal(VisualCaptureController.WriteFailedCode, outcome.ErrorCode);
                Assert.False(failMock.FrameReadbackEnabled);
            }
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public async Task CaptureControllerHandlesTimeoutCancellationResizeAndDispose()
    {
        var root = CreateTempDirectory("controls");
        try
        {
            var image = CreatePatternBuffer(4, 4);

            // Timeout.
            var timeoutMock = new ScriptedMockRenderer(image);
            using (var controller = new VisualCaptureController())
            {
                Assert.True(controller.BeginCapture(timeoutMock, new VisualCaptureRequest(
                    Path.Combine(root, "t.png"), 4, 4, WarmupFrames: 1, Timeout: TimeSpan.FromMilliseconds(20)), TestContext.Current.CancellationToken));
                await Task.Delay(40, TestContext.Current.CancellationToken);
                Assert.False(controller.OnAfterPresent(timeoutMock, 4, 4, 60, 60));
                Assert.Equal(VisualCaptureController.TimeoutCode, controller.CurrentOutcome!.ErrorCode);
                Assert.False(timeoutMock.FrameReadbackEnabled);
            }

            // Cancellation.
            using (var cts = new CancellationTokenSource())
            using (var controller = new VisualCaptureController())
            {
                var cancelMock = new ScriptedMockRenderer(image);
                Assert.True(controller.BeginCapture(cancelMock, new VisualCaptureRequest(
                    Path.Combine(root, "c.png"), 4, 4, WarmupFrames: 1), cts.Token));
                cts.Cancel();
                Assert.False(controller.OnAfterPresent(cancelMock, 4, 4, 60, 60));
                Assert.Equal(VisualCaptureController.CancelledCode, controller.CurrentOutcome!.ErrorCode);
                Assert.False(cancelMock.FrameReadbackEnabled);
            }

            // Resize mid-capture.
            var resizeMock = new ScriptedMockRenderer(image);
            using (var controller = new VisualCaptureController())
            {
                Assert.True(controller.BeginCapture(resizeMock, new VisualCaptureRequest(
                    Path.Combine(root, "r.png"), 4, 4, WarmupFrames: 0), TestContext.Current.CancellationToken));
                Assert.False(controller.OnAfterPresent(resizeMock, 8, 4, 60, 60));
                Assert.Equal(VisualCaptureController.ResizedCode, controller.CurrentOutcome!.ErrorCode);
                Assert.False(resizeMock.FrameReadbackEnabled);
            }

            // Dispose mid-capture.
            var disposeMock = new ScriptedMockRenderer(image);
            var disposedController = new VisualCaptureController();
            Assert.True(disposedController.BeginCapture(disposeMock, new VisualCaptureRequest(
                Path.Combine(root, "d.png"), 4, 4, WarmupFrames: 0), TestContext.Current.CancellationToken));
            disposedController.Dispose();
            Assert.Equal(VisualCaptureController.DisposedCode, disposedController.CurrentOutcome!.ErrorCode);
            Assert.False(disposeMock.FrameReadbackEnabled);
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    private static void PumpImmediateCapture(VisualCaptureController controller, ScriptedMockRenderer mock)
    {
        mock.PresentedFrameCount = 1;
        Assert.True(controller.OnAfterPresent(mock, 4, 4, 60, 60));
        mock.PresentedFrameCount = 2;
        mock.SubmitCaptured(2, ready: true);
        Assert.False(controller.OnAfterPresent(mock, 4, 4, 60, 60));
    }

    private sealed class UnsupportedMockRenderer : IViewportRenderer
    {
        public string DeviceName => "Unsupported";
        public uint Width => 4;
        public uint Height => 4;
        public ulong PresentedFrameCount => 0;
        public string MeshName => "";
        public bool FrustumCullingEnabled { get; set; }
        public bool GpuInstancingEnabled { get; set; }
        public bool ShadowsEnabled { get; set; }
        public int ShadowCascadeCount { get; set; }
        public float ShadowDistance { get; set; }
        public int MsaaSampleCount { get; set; }
        public int ActiveMsaaSampleCount => 1;
        public bool PostProcessingEnabled { get; set; }
        public bool AmbientOcclusionEnabled { get; set; }
        public bool BloomEnabled { get; set; }
        public ViewportAtmosphere? Atmosphere { get; set; }
        public DirectionalLight Light { get; set; }
        public void SetLocalLights(ReadOnlySpan<LocalLight> lights) { }
        public void SetMesh(MeshData mesh, ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default) { }
        public void SetMeshInstances(ReadOnlySpan<ViewportMeshInstance> instances, Vector3 boundsMin, Vector3 boundsMax) { }
        public void SetMeshInstance(int index, ViewportMeshInstance instance) { }
        public void SetFollowCamera(Vector3 target, float yaw, float pitch, float distance) { }
        public void SetCamera(in Camera3D camera) { }
        public void ClearCustomCamera() { }
        public MeshBatchHandle AddMeshBatch(MeshData mesh, ReadOnlySpan<ViewportMeshInstance> poses,
            ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default) => default;
        public void SetMeshBatchInstance(MeshBatchHandle batch, int index, ViewportMeshInstance instance) { }
        public bool RemoveMeshBatch(MeshBatchHandle batch) => false;
        public SkinnedBatchHandle AddSkinnedMeshBatch(SkinnedMeshData mesh, ReadOnlySpan<ViewportMeshInstance> poses, Vector3 boundsMin, Vector3 boundsMax,
            ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default) => default;
        public void SetSkinnedMeshPalettes(SkinnedBatchHandle batch, ReadOnlySpan<Matrix4x4> palettes) { }
        public void SetSkinnedMeshInstance(SkinnedBatchHandle batch, int index, ViewportMeshInstance instance) { }
        public bool RemoveSkinnedMeshBatch(SkinnedBatchHandle batch) => false;
        public void SetUIFontAtlases(MsdfFontAtlasSet atlases) { }
        public void SetUIDrawList(UIDrawList? drawList) { }
        public void RenderFrame(uint width, uint height) { }
        public void Dispose() { }
    }

    private sealed class ScriptedMockRenderer(VisualImageBuffer image) : IViewportRenderer
    {
        private bool _requested;
        private bool _submitted;
        private bool _ready;
        private ulong _capturedFrame;

        public bool FrameReadbackSupported => true;
        public bool FrameReadbackEnabled { get; set; }
        public bool IsLoadingScene { get; set; }
        public ulong PresentedFrameCount { get; set; }
        public int RequestCount { get; private set; }
        public int BlockingWaitCalls { get; private set; }

        public void SubmitCaptured(ulong frame, bool ready)
        {
            _requested = false;
            _submitted = true;
            _ready = ready;
            _capturedFrame = frame;
        }

        public void MarkCaptureReady() => _ready = true;

        public FrameReadbackState GetFrameReadbackState() => new(
            IsSupported: true,
            IsEnabled: FrameReadbackEnabled,
            IsRequestPending: _requested,
            HasSubmittedCapture: _submitted,
            IsCaptureReady: _submitted && _ready,
            CapturedPresentedFrame: _submitted ? _capturedFrame : 0UL,
            CapturedWidth: _submitted ? (uint)image.Width : 0u,
            CapturedHeight: _submitted ? (uint)image.Height : 0u,
            CapturedColorSpace: image.ColorSpace);

        public void RequestFrameReadback()
        {
            _requested = true;
            RequestCount++;
        }

        public bool TryReadCapturedFrame(out RgbaTextureImage result, TimeSpan timeout = default)
        {
            if (timeout != TimeSpan.Zero)
                BlockingWaitCalls++;
            if (!_submitted || !_ready)
            {
                result = default;
                return false;
            }
            result = new RgbaTextureImage(image.Width, image.Height, image.Pixels, image.ColorSpace);
            return true;
        }

        public string DeviceName => "Mock";
        public uint Width => (uint)image.Width;
        public uint Height => (uint)image.Height;
        public string MeshName => "";
        public bool FrustumCullingEnabled { get; set; }
        public bool GpuInstancingEnabled { get; set; }
        public bool ShadowsEnabled { get; set; }
        public int ShadowCascadeCount { get; set; }
        public float ShadowDistance { get; set; }
        public int MsaaSampleCount { get; set; }
        public int ActiveMsaaSampleCount => 1;
        public bool PostProcessingEnabled { get; set; }
        public bool AmbientOcclusionEnabled { get; set; }
        public bool BloomEnabled { get; set; }
        public ViewportAtmosphere? Atmosphere { get; set; }
        public DirectionalLight Light { get; set; }
        public void SetLocalLights(ReadOnlySpan<LocalLight> lights) { }
        public void SetMesh(MeshData mesh, ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default) { }
        public void SetMeshInstances(ReadOnlySpan<ViewportMeshInstance> instances, Vector3 boundsMin, Vector3 boundsMax) { }
        public void SetMeshInstance(int index, ViewportMeshInstance instance) { }
        public void SetFollowCamera(Vector3 target, float yaw, float pitch, float distance) { }
        public void SetCamera(in Camera3D camera) { }
        public void ClearCustomCamera() { }
        public MeshBatchHandle AddMeshBatch(MeshData mesh, ReadOnlySpan<ViewportMeshInstance> poses,
            ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default) => default;
        public void SetMeshBatchInstance(MeshBatchHandle batch, int index, ViewportMeshInstance instance) { }
        public bool RemoveMeshBatch(MeshBatchHandle batch) => false;
        public SkinnedBatchHandle AddSkinnedMeshBatch(SkinnedMeshData mesh, ReadOnlySpan<ViewportMeshInstance> poses, Vector3 boundsMin, Vector3 boundsMax,
            ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default) => default;
        public void SetSkinnedMeshPalettes(SkinnedBatchHandle batch, ReadOnlySpan<Matrix4x4> palettes) { }
        public void SetSkinnedMeshInstance(SkinnedBatchHandle batch, int index, ViewportMeshInstance instance) { }
        public bool RemoveSkinnedMeshBatch(SkinnedBatchHandle batch) => false;
        public void SetUIFontAtlases(MsdfFontAtlasSet atlases) { }
        public void SetUIDrawList(UIDrawList? drawList) { }
        public void RenderFrame(uint width, uint height) { }
        public void Dispose() { }
    }
}
