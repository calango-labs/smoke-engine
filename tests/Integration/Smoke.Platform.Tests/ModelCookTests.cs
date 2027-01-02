using Smoke.Animation;
using Smoke.Assets;
using Smoke.Assets.Gltf;
using Smoke.Cli;
using Smoke.Graphics.Abstractions;
using Smoke.Platform.Tests.GlbWorld;
using Smoke.Platform.Tests.VisualTesting;
using System.IO.Compression;
using System.Numerics;
using System.Text.Json;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class ModelCookTests : IDisposable
{
    private static readonly byte[] Png = GlbReferenceWorldFactory.CreateTinyPng(8, 8, (180, 190, 200, 255), (120, 130, 145, 255));

    private readonly string _root = Directory.CreateTempSubdirectory("smoke-cook-").FullName;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string At(string name) => Path.Combine(_root, name);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CharacterKeepsEverythingWhenCooked(bool compressTextures)
    {
        var plain = SkinnedModelAssetTests.LoadColumn();
        var mesh = plain.Mesh.Mesh;
        var deltas = new MorphTargetDelta[mesh.Vertices.Length];
        deltas[3] = new(new Vector3(1f, 2f, 3f));
        var skinned = new SkinnedMeshData(mesh.WithMorphTargets(new(deltas.Length, [new("Smile", deltas)], [0.25f])), plain.Mesh.Weights.ToArray(), 3)
            .WithLods(new SkinnedMeshLod(0.3f, mesh.Indices.Span[..6], [new MeshPrimitive(0, 6, 1)]));
        var pixels = new byte[8 * 8 * 4];
        Array.Fill(pixels, (byte)200);
        var source = new SkinnedModelAsset(skinned, plain.Skeleton, [new(8, 8, pixels)], [new(0, default)], plain.Clips,
            [plain.GetSocket("Hand_R"), plain.GetSocket("Tip")], boundsMargin: 0.5f);

        await source.WriteCookedAsync(At("a.smchar"), Token, compressTextures);
        await source.WriteCookedAsync(At("b.smchar"), Token, compressTextures);
        Assert.Equal(File.ReadAllBytes(At("a.smchar")), File.ReadAllBytes(At("b.smchar")));

        var loaded = SkinnedModelAsset.LoadCooked(At("a.smchar"));
        Assert.Equal(mesh.Vertices.ToArray(), loaded.Mesh.Mesh.Vertices.ToArray());
        Assert.Equal(mesh.Indices.ToArray(), loaded.Mesh.Mesh.Indices.ToArray());
        Assert.Equal(mesh.Primitives.ToArray(), loaded.Mesh.Mesh.Primitives.ToArray());
        Assert.Equal(mesh.Materials.ToArray(), loaded.Mesh.Mesh.Materials.ToArray());
        Assert.Equal(source.Mesh.Weights.ToArray(), loaded.Mesh.Weights.ToArray());
        var (lod, loadedLod) = (source.Mesh.Lods.Span[0], loaded.Mesh.Lods.Span[0]);
        Assert.Equal(lod.ScreenSize, loadedLod.ScreenSize);
        Assert.Equal(lod.Indices.ToArray(), loadedLod.Indices.ToArray());
        Assert.Equal(lod.Primitives.ToArray(), loadedLod.Primitives.ToArray());
        var morphs = loaded.Mesh.Mesh.MorphTargets!;
        Assert.Equal("Smile", morphs.Targets.Span[0].Name);
        Assert.Equal(deltas, morphs.Targets.Span[0].Deltas.ToArray());
        Assert.Equal([0.25f], morphs.DefaultWeights.ToArray());
        Assert.Equal(source.Skeleton.Layout, loaded.Skeleton.Layout);
        Assert.Equal(source.Skeleton.RestPose.ToArray(), loaded.Skeleton.RestPose.ToArray());
        Assert.Equal(source.Skeleton.InverseBindMatrices.ToArray(), loaded.Skeleton.InverseBindMatrices.ToArray());
        Assert.Equal(source.Clips.ToArray().Select(static c => (c.Name, c.Duration)), loaded.Clips.ToArray().Select(static c => (c.Name, c.Duration)));
        Assert.Equal(source.GetSocket("Hand_R"), loaded.GetSocket("Hand_R"));
        Assert.Equal(source.GetSocket("Tip"), loaded.GetSocket("Tip"));
        Assert.Equal(source.AnimatedBounds, loaded.AnimatedBounds);
        Assert.Equal(0.5f, loaded.BoundsMargin);
        Assert.Equal(compressTextures ? TexturePixelFormat.Bc1Rgba : TexturePixelFormat.Rgba8, loaded.Images.Span[0].PixelFormat);
        Assert.Equal(4, loaded.Images.Span[0].MipCount);

        // A loaded character can be changed and saved again without cooking its textures twice.
        await loaded.WriteCookedAsync(At("c.smchar"), Token);
        Assert.Equal(loaded.Images.Span[0].Pixels.ToArray(), SkinnedModelAsset.LoadCooked(At("c.smchar")).Images.Span[0].Pixels.ToArray());
    }

    [Theory]
    [InlineData("character.json")]
    [InlineData("weights.bin")]
    [InlineData("sockets.bin")]
    [InlineData("animation.smanim")]
    public async Task DamagedCharactersAreInvalidData(string entryName)
    {
        var path = At("damaged.smchar");
        await SkinnedModelAssetTests.LoadColumn().WriteCookedAsync(path, Token);
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Update))
        {
            byte[] bytes;
            using (var source = new MemoryStream())
            {
                using (var stream = archive.GetEntry(entryName)!.Open())
                    stream.CopyTo(source);
                bytes = source.ToArray();
            }
            archive.GetEntry(entryName)!.Delete();
            using var target = archive.CreateEntry(entryName).Open();
            target.Write(bytes.AsSpan(0, bytes.Length / 2));
        }
        Assert.Throws<InvalidDataException>(() => SkinnedModelAsset.LoadCooked(path));
    }

    [Fact]
    public void CharacterCommandWritesALoadableCharacter()
    {
        File.WriteAllBytes(At("column.glb"), SkinnedColumnFixture.BuildGlb());
        var (exitCode, output, error) = SmokeCliTests.Run("character", "cook", At("column.glb"), "--out", At("out/column.smchar"), "--lods", "0.3:0.5", "--bounds-margin", "0");
        Assert.True(exitCode == ExitCodes.Success, error);

        // The column has no triangle to spare, so this checks only that the command accepts levels of detail.
        var expected = SkinnedModelAssetTests.LoadColumn(boundsMargin: 0f);
        var model = SkinnedModelAsset.LoadCooked(At("out/column.smchar"));
        Assert.Equal(expected.AnimatedBounds, model.AnimatedBounds);
        using var report = JsonDocument.Parse(output);
        Assert.Equal(3, report.RootElement.GetProperty("files")[0].GetProperty("summary").GetProperty("joints").GetInt32());
        Assert.Equal("Idle", report.RootElement.GetProperty("files")[0].GetProperty("summary").GetProperty("clips")[0].GetString());
    }

    [Fact]
    public void AnimationCommandWritesClipsThatFitTheCharacter()
    {
        File.WriteAllBytes(At("column.glb"), SkinnedColumnFixture.BuildGlb());
        var (exitCode, output, error) = SmokeCliTests.Run("animation", "cook", At("column.glb"), "--out", At("out/column.smanim"));
        Assert.True(exitCode == ExitCodes.Success, error);

        var pack = AnimationPack.Load(At("out/column.smanim"));
        Assert.Equal(SkinnedColumnFixture.ClipSpecs.Select(static c => c.Name), pack.Names.ToArray());
        var character = SkinnedModelAssetTests.LoadColumn();
        Assert.Equal(character.Skeleton.Layout, pack.Skeleton.Layout);
        Assert.Equal(character.Clips.Length + pack.Clips.Length, character.WithClips(pack.Clips).Clips.Length);
        using var report = JsonDocument.Parse(output);
        Assert.Equal(0.6f, report.RootElement.GetProperty("files")[0].GetProperty("summary").GetProperty("clips")[2].GetProperty("duration").GetSingle(), 1e-5f);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnimationCommandAcceptsAFileWithoutMeshes(bool keepsSkin)
    {
        File.WriteAllBytes(At("walk.glb"), SkinnedColumnFixture.BuildGlb(gltf =>
        {
            gltf.Remove("meshes");
            gltf.Remove("materials");
            // What an exporter writes for an armature alone. Nodes keep their numbers.
            var column = gltf["nodes"]![0]!.AsObject();
            column.Remove("mesh");
            column.Remove("skin");
            if (!keepsSkin)
                gltf.Remove("skins");
        }));
        var (exitCode, _, error) = SmokeCliTests.Run("animation", "cook", At("walk.glb"), "--out", At("walk.smanim"));
        Assert.True(exitCode == ExitCodes.Success, error);

        var pack = AnimationPack.Load(At("walk.smanim"));
        var character = SkinnedModelAssetTests.LoadColumn();
        Assert.Equal(SkinnedColumnFixture.ClipSpecs.Select(static c => c.Name), pack.Names.ToArray());
        string[] names = pack.Skeleton.Names.ToArray();
        Assert.Equal(keepsSkin ? ["Tip", "Root", "Mid"] : ["Root", "Mid", "Tip"], names);
        if (keepsSkin)
            Assert.Equal(character.Skeleton.Layout, pack.Skeleton.Layout);

        // Both skeletons put the joints in the same place.
        var clip = pack.Clips[1];
        var expected = JointPositions(character.Skeleton, character.Clips.ToArray().Single(c => c.Name == clip.Name));
        foreach (var (name, position) in JointPositions(pack.Skeleton, clip))
            Assert.True(Vector3.Distance(expected[name], position) < 1e-4f, $"{name}: {position} instead of {expected[name]}");

        (exitCode, _, error) = SmokeCliTests.Run("model", "cook", At("walk.glb"), "--out", At("walk.smasset"));
        Assert.Equal(ExitCodes.InvalidArgumentsOrInput, exitCode);
        Assert.Contains("no meshes", error, StringComparison.Ordinal);

        static Dictionary<string, Vector3> JointPositions(Skeleton skeleton, AnimationClip clip)
        {
            var count = skeleton.JointCount;
            var palette = new Matrix4x4[count];
            SkeletonPose.EvaluateLoopingPalette(skeleton, clip, 0.3f, new JointTransform[count], new Matrix4x4[count], palette);
            var positions = new Dictionary<string, Vector3>();
            for (var joint = 0; joint < count; joint++)
            {
                Assert.True(Matrix4x4.Invert(skeleton.InverseBindMatrices[joint], out var bind));
                positions.Add(skeleton.Names[joint], (bind * palette[joint]).Translation);
            }
            return positions;
        }
    }

    [Fact]
    public void TexturesThatTheEngineCannotLoadFailTheCook()
    {
        // Only the header matters, so the image needs no pixels.
        var png = Png.ToArray();
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(16), 8192);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(20), 4096);
        WriteGrid(At("huge.glb"), png);
        var (exitCode, _, error) = SmokeCliTests.Run("model", "cook", At("huge.glb"), "--out", At("huge.smasset"));
        Assert.Equal(ExitCodes.Unsupported, exitCode);
        Assert.Contains("'Image 0' has 8192 by 4096 pixels. Resize it", error, StringComparison.Ordinal);
        Assert.False(File.Exists(At("huge.smasset")));

        // Images from another decoder or from code reach the same check.
        var strip = new RgbaTextureImage(1, 32768, new byte[32768 * 4]);
        Assert.Throws<NotSupportedException>(() => CookedTexture.CookFromRgba(strip));
        Assert.Throws<NotSupportedException>(() => CookedTexture.FromGpuImage(strip));
    }

    [Fact]
    public async Task ModelCommandAddsLodsAndACollider()
    {
        WriteGrid(At("grid.glb"), Png);
        var (exitCode, output, error) = SmokeCliTests.Run("model", "cook", At("grid.glb"), "--out", At("grid.smasset"), "--lods", "0.3:0.5,0.1:0.2", "--box-collider");
        Assert.True(exitCode == ExitCodes.Success, error);

        var model = StaticModelAsset.LoadCooked(At("grid.smasset"));
        Assert.Equal(PngImageDecoder.Decode(Png).Pixels.ToArray(), model.Images[0].Pixels[..(8 * 8 * 4)].ToArray());
        var full = model.Mesh.Indices.Length;
        Assert.True(model.Lod2Mesh!.Indices.Length < model.Lod1Mesh!.Indices.Length && model.Lod1Mesh.Indices.Length < full);
        Assert.Equal((0.3f, 0.1f), (model.Lod1ScreenSize, model.Lod2ScreenSize));
        Assert.Equal([0.3f, 0.1f], model.ToVisual().Lods.ToArray().Select(static lod => lod.ScreenSize));
        var box = Assert.Single(model.Colliders.ToArray());
        Assert.Equal((new Vector3(8f, 0f, 8f), new Vector3(16f, 0f, 16f)), (box.Center, box.Size));
        using (var report = JsonDocument.Parse(output))
            Assert.Equal(full / 3, report.RootElement.GetProperty("files")[0].GetProperty("summary").GetProperty("triangles").GetInt32());

        // A game tool can adjust a cooked model with the engine package alone.
        MeshMaterial[] materials = [.. model.Mesh.Materials.ToArray().Select(static m => m with { AttenuationColor = new(0.2f, 0.4f, 0.6f), CustomParams0 = new(1, 2, 3, 4) })];
        var mesh = new MeshData("Edited", model.Mesh.Vertices.ToArray(), model.Mesh.Indices.ToArray(), model.Mesh.Primitives.ToArray(), materials);
        await (model with { Mesh = mesh, Colliders = default }).WriteCookedAsync(At("edited.smasset"), Token);
        var edited = StaticModelAsset.LoadCooked(At("edited.smasset"));
        Assert.True(edited.Colliders.IsEmpty);
        Assert.Equal(materials, edited.Mesh.Materials.ToArray());
        Assert.Equal(model.Images[0].Pixels.ToArray(), edited.Images[0].Pixels.ToArray());
    }

    [Fact]
    public void AFolderIsCookedInOneCallAndOnlyChangesAreCookedAgain()
    {
        var source = Directory.CreateDirectory(At("source")).FullName;
        foreach (var name in new[] { "a", "b", "c" })
            WriteGrid(Path.Combine(source, $"{name}.glb"), Png);
        File.WriteAllBytes(Path.Combine(source, "broken.glb"), new byte[64]);

        Assert.Equal(["cooked", "cooked", "failed", "cooked"], Cook(ExitCodes.InvalidArgumentsOrInput));
        File.Delete(Path.Combine(source, "broken.glb"));
        Assert.Equal(["unchanged", "unchanged", "unchanged"], Cook());

        WriteGrid(Path.Combine(source, "a.glb"), GlbReferenceWorldFactory.CreateTinyPng(8, 8, (1, 2, 3, 255), (4, 5, 6, 255)));
        File.WriteAllText(At("out/b.smasset"), "damaged");
        Assert.Equal(["cooked", "cooked", "unchanged"], Cook());
        Assert.NotEmpty(StaticModelAsset.LoadCooked(At("out/b.smasset")).Images);
        Assert.Equal(["cooked", "cooked", "cooked"], Cook(extra: "--box-collider"));
        Assert.Equal(["cooked", "cooked", "cooked"], Cook(extra: ["--box-collider", "--force"]));
        File.WriteAllText(At("out/.smoke-cook.json"), "{");
        Assert.Equal(["cooked", "cooked", "cooked"], Cook(extra: "--box-collider"));

        string[] Cook(int expected = ExitCodes.Success, params string[] extra)
        {
            var (exitCode, output, error) = SmokeCliTests.Run(["model", "cook", source, "--out", At("out"), .. extra]);
            Assert.True(exitCode == expected, error);
            using var report = JsonDocument.Parse(output);
            return [.. report.RootElement.GetProperty("files").EnumerateArray().Select(static file => file.GetProperty("status").GetString()!)];
        }
    }

    [Fact]
    public void ABatchTellsUnsupportedFilesFromBrokenOnes()
    {
        var source = Directory.CreateDirectory(At("source")).FullName;
        WriteGrid(Path.Combine(source, "photo.glb"), [0xFF, 0xD8, 0xFF, 0xE0], ImportedImageFormat.Jpeg);
        Assert.Equal((ExitCodes.Unsupported, "unsupported"), Cook());
        File.WriteAllBytes(Path.Combine(source, "broken.glb"), new byte[64]);
        Assert.Equal((ExitCodes.Failed, "failed,unsupported"), Cook());

        (int, string) Cook()
        {
            var (exitCode, output, _) = SmokeCliTests.Run("model", "cook", source, "--out", At("out"));
            using var report = JsonDocument.Parse(output);
            return (exitCode, string.Join(',', report.RootElement.GetProperty("files").EnumerateArray().Select(static file => file.GetProperty("status").GetString())));
        }
    }

    [Fact]
    public void TexturesCanLieBesideTheModel()
    {
        WriteGrid(At("embedded.glb"), Png);
        Directory.CreateDirectory(At("models"));
        Directory.CreateDirectory(At("my textures"));
        var texture = At("my textures/photo.png");
        File.WriteAllBytes(texture, Png);
        WriteWithImage("../my%20textures/photo.png");

        Assert.Equal("cooked", Cook());
        Assert.Equal(PngImageDecoder.Decode(Png).Pixels.ToArray(), StaticModelAsset.LoadCooked(At("grid.smasset")).Images[0].Pixels[..(8 * 8 * 4)].ToArray());
        Assert.Equal("unchanged", Cook());
        File.WriteAllBytes(texture, GlbReferenceWorldFactory.CreateTinyPng(8, 8, (1, 2, 3, 255), (4, 5, 6, 255)));
        Assert.Equal("cooked", Cook());

        foreach (var uri in new[] { "missing.png", "https://example.com/photo.png", "/photo.png", "data:image/png;base64,AAAA" })
        {
            WriteWithImage(uri);
            Assert.Throws(uri == "missing.png" ? typeof(FileNotFoundException) : typeof(NotSupportedException), () => StaticModelAuthoring.LoadGlb(At("models/grid.glb")));
        }

        string Cook()
        {
            var (exitCode, output, error) = SmokeCliTests.Run("model", "cook", At("models/grid.glb"), "--out", At("grid.smasset"));
            Assert.True(exitCode == ExitCodes.Success, error);
            using var report = JsonDocument.Parse(output);
            return report.RootElement.GetProperty("files")[0].GetProperty("status").GetString()!;
        }

        void WriteWithImage(string uri) => File.WriteAllBytes(At("models/grid.glb"), EditJson(File.ReadAllBytes(At("embedded.glb")), gltf =>
            gltf["images"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["uri"] = uri })));
    }

    private static byte[] EditJson(byte[] glb, Action<System.Text.Json.Nodes.JsonObject> edit)
    {
        var length = BitConverter.ToInt32(glb, 12);
        var gltf = System.Text.Json.Nodes.JsonNode.Parse(glb.AsSpan(20, length))!.AsObject();
        edit(gltf);
        var json = JsonSerializer.SerializeToUtf8Bytes(gltf);
        var padded = new byte[(json.Length + 3) & ~3];
        Array.Fill(padded, (byte)' ');
        json.CopyTo(padded, 0);
        byte[] result = [.. glb[..12], .. BitConverter.GetBytes(padded.Length), .. glb[16..20], .. padded, .. glb[(20 + length)..]];
        BitConverter.GetBytes(result.Length).CopyTo(result, 8);
        return result;
    }

    [Fact]
    public void InspectReportsAModelWithoutWritingFiles()
    {
        WriteGrid(At("grid.glb"), Png);
        var (exitCode, output, error) = SmokeCliTests.Run("model", "inspect", At("grid.glb"));
        Assert.True(exitCode == ExitCodes.Success, error);

        using var report = JsonDocument.Parse(output);
        var root = report.RootElement;
        Assert.Equal(512, root.GetProperty("triangles").GetInt32());
        Assert.Equal([16f, 0f, 16f], root.GetProperty("size").EnumerateArray().Select(static value => value.GetSingle()));
        var material = Assert.Single(root.GetProperty("materials").EnumerateArray());
        Assert.Equal([8, 8], material.GetProperty("baseColor").EnumerateArray().Select(static value => value.GetInt32()));
        Assert.False(material.TryGetProperty("normal", out _));
        Assert.Single(Directory.GetFiles(_root));
    }

    [Fact]
    public async Task CookedModelKeepsEveryVectorOfItsMaterials()
    {
        // Reflection covers vectors added to the material later. Every component differs and is a valid color.
        object material = new MeshMaterial("Vectors", 1, 1, 1, 1, 0, 0.5f);
        var next = 0;
        float Next() => ++next / 128f;
        var vectors = typeof(MeshMaterial).GetProperties().Where(static property => property.CanWrite &&
            (property.PropertyType == typeof(Vector3) || property.PropertyType == typeof(Vector4))).ToArray();
        Assert.NotEmpty(vectors);
        foreach (var property in vectors)
        {
            property.SetValue(material, property.PropertyType == typeof(Vector3)
                ? new Vector3(Next(), Next(), Next())
                : new Vector4(Next(), Next(), Next(), Next()));
        }

        var expected = (MeshMaterial)material with
        {
            FoliageCard = true,
            FoliageColors = new FoliagePalette(new(Next(), Next(), Next()), new(Next(), Next(), Next()),
                new(Next(), Next(), Next()), new(Next(), Next(), Next())),
        };
        var mesh = new MeshData("Triangle",
            [new MeshVertex(0, 1, 0, 1, 1, 1), new MeshVertex(-1, -1, 0, 1, 1, 1), new MeshVertex(1, -1, 0, 1, 1, 1)],
            [0, 1, 2], [new MeshPrimitive(0, 3, 0)], [expected]);

        await new StaticModelAsset(mesh, [], []).WriteCookedAsync(At("vectors.smasset"), Token);
        var actual = StaticModelAsset.LoadCooked(At("vectors.smasset")).Mesh.Materials.Span[0];

        foreach (var property in vectors)
            Assert.Equal((property.Name, property.GetValue(expected)), (property.Name, property.GetValue(actual)));
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void JpegTexturesAskForPng(int images)
    {
        WriteGrid(At("photo.glb"), [0xFF, 0xD8, 0xFF, 0xE0], ImportedImageFormat.Jpeg, images);
        var (exitCode, _, error) = SmokeCliTests.Run("model", "cook", At("photo.glb"), "--out", At("photo.smasset"));
        Assert.Equal(ExitCodes.Unsupported, exitCode);
        Assert.Contains("Convert it to PNG", error, StringComparison.Ordinal);
        Assert.False(File.Exists(At("photo.smasset")));
    }

    [Fact]
    public void InvalidCooksFailWithoutWritingAFile()
    {
        File.WriteAllBytes(At("column.glb"), SkinnedColumnFixture.BuildGlb());
        WriteGrid(At("grid.glb"), Png);
        File.WriteAllBytes(At("still.glb"), SkinnedColumnFixture.BuildGlb(static g => g.Remove("animations")));
        WriteGrid(At("broken.glb"), Png[..40]);
        string[][] commands =
        [
            ["model", "cook", At("missing.glb"), "--out", At("x.smasset")],
            ["model", "cook", At("broken.glb"), "--out", At("x.smasset")],
            ["model", "cook", At("grid.glb"), "--out", At("x.bin")],
            ["model", "cook", At("grid.glb"), "--out", At("x.smasset"), "--lods", "0.3:0.2,0.1:0.5"],
            ["model", "cook", At("grid.glb"), "--out", At("x.smasset"), "--lods", "0.1:0.5,0.3:0.2"],
            ["model", "cook", At("grid.glb"), At("column.glb"), "--out", At("x.smasset")],
            ["model", "cook", At("grid.glb"), "--out", At("x.smasset"), "--lods", "2"],
            ["animation", "cook", At("grid.glb"), "--out", At("x.smanim")],
            ["animation", "cook", At("still.glb"), "--out", At("x.smanim")],
            ["character", "cook", At("grid.glb"), "--out", At("x.smchar")],
            ["character", "cook", At("column.glb"), "--out", At("x.smchar"), "--lods", "0.5"],
            ["character", "cook", At("column.glb"), "--out", At("x.smchar"), "--lods", "0.1:0.5,0.3:0.2"],
        ];
        Parallel.ForEach(commands, command =>
        {
            var (exitCode, _, error) = SmokeCliTests.Run(command);
            Assert.True(exitCode == ExitCodes.InvalidArgumentsOrInput, $"{string.Join(' ', command)} exited with {exitCode}: {error}");
        });
        Assert.Empty(Directory.GetFiles(_root, "x.*"));
    }

    /// <summary>A flat grid of 16 by 16 cells, which simplifies well.</summary>
    private static void WriteGrid(string path, byte[] image, ImportedImageFormat format = ImportedImageFormat.Png, int images = 1)
    {
        const int cells = 16;
        var vertices = new List<MeshVertex>();
        var indices = new List<uint>();
        for (var z = 0; z <= cells; z++)
            for (var x = 0; x <= cells; x++)
                vertices.Add(new(x, 0, z, 1, 1, 1, 0, 1, 0, x / (float)cells, z / (float)cells));
        for (var z = 0u; z < cells; z++)
            for (var x = 0u; x < cells; x++)
            {
                var corner = z * (cells + 1) + x;
                indices.AddRange([corner, corner + cells + 1, corner + 1, corner + 1, corner + cells + 1, corner + cells + 2]);
            }
        var material = new MeshMaterial("Photo", 1, 1, 1, 1, 0, 0.5f) { BaseColorTextureIndex = 0, EmissiveTextureIndex = images - 1 };
        var mesh = new MeshData("Grid", [.. vertices], [.. indices], [new MeshPrimitive(0, (uint)indices.Count, 0)], [material]);
        GlbWriter.Write(path, mesh, [.. Enumerable.Repeat(new ImportedImage("photo", format, image), images)],
            [.. Enumerable.Range(0, images).Select(static i => new MeshTexture(i, default))]);
    }
}
