using Smoke.Assets;
using Smoke.Assets.Gltf;
using Smoke.Cli;
using Smoke.Graphics.Abstractions;
using Smoke.Platform.Tests.VisualTesting;
using System.IO.Compression;
using System.Numerics;
using System.Text.Json;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class ModelCookTests : IDisposable
{
    // 16 by 16 pixels, red on the left half and blue on the right.
    private static readonly byte[] Jpeg = Convert.FromBase64String(
        "/9j/4AAQSkZJRgABAQEAYABgAAD/2wBDAAMCAgMCAgMDAwMEAwMEBQgFBQQEBQoHBwYIDAoMDAsKCwsNDhIQDQ4RDgsLEBYQERMUFRUVDA8XGBYUGBIUFRT/2wBDAQMEBAUEBQkFBQkUDQsNFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBT/wAARCAAQABADASIAAhEBAxEB/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUFBAQAAAF9AQIDAAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlqc3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi4+Tl5ufo6erx8vP09fb3+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoL/8QAtREAAgECBAQDBAcFBAQAAQJ3AAECAxEEBSExBhJBUQdhcRMiMoEIFEKRobHBCSMzUvAVYnLRChYkNOEl8RcYGRomJygpKjU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVmZ2hpanN0dXZ3eHl6goOEhYaHiImKkpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq8vP09fb3+Pn6/9oADAMBAAIRAxEAPwDxSs+tCs+vtfCr/mN/7h/+3n6H4yf8y/8A7i/+4z//2Q==");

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
        Assert.Equal(3, report.RootElement.GetProperty("joints").GetInt32());
        Assert.Equal("Idle", report.RootElement.GetProperty("clips")[0].GetString());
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
        Assert.Equal(0.6f, report.RootElement.GetProperty("clips")[2].GetProperty("duration").GetSingle(), 1e-5f);
    }

    [Fact]
    public async Task ModelCommandReadsJpegAndAddsLodsAndACollider()
    {
        WriteGrid(At("grid.glb"), Jpeg);
        var (exitCode, output, error) = SmokeCliTests.Run("model", "cook", At("grid.glb"), "--out", At("grid.smasset"), "--lods", "0.5,0.2", "--box-collider");
        Assert.True(exitCode == ExitCodes.Success, error);

        var model = StaticModelAsset.LoadCooked(At("grid.smasset"));
        var pixels = model.Images[0].Pixels.Span;
        Assert.True(pixels[0] > 150 && pixels[2] < 90 && pixels[3] == 255, $"Left pixel {pixels[0]},{pixels[1]},{pixels[2]}");
        Assert.True(pixels[15 * 4] < 90 && pixels[15 * 4 + 2] > 150, $"Right pixel {pixels[60]},{pixels[61]},{pixels[62]}");
        var full = model.Mesh.Indices.Length;
        Assert.True(model.Lod2Mesh!.Indices.Length < model.Lod1Mesh!.Indices.Length && model.Lod1Mesh.Indices.Length < full);
        var box = Assert.Single(model.Colliders.ToArray());
        Assert.Equal((new Vector3(8f, 0f, 8f), new Vector3(16f, 0f, 16f)), (box.Center, box.Size));
        using (var report = JsonDocument.Parse(output))
            Assert.Equal(full / 3, report.RootElement.GetProperty("triangles").GetInt32());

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
    public async Task TruncatedJpegNeverHangs()
    {
        for (var length = 3; length < Jpeg.Length; length += 31)
        {
            var path = At($"cut-{length}.glb");
            WriteGrid(path, Jpeg[..length]);
            var error = await Task.Run(() => Record.Exception(() => StaticModelAuthoring.LoadGlb(path)), Token).WaitAsync(TimeSpan.FromSeconds(20), Token);
            Assert.True(error is null or InvalidDataException, $"{length} bytes: {error}");
        }
    }

    [Fact]
    public void InvalidCooksFailWithoutWritingAFile()
    {
        File.WriteAllBytes(At("column.glb"), SkinnedColumnFixture.BuildGlb());
        WriteGrid(At("grid.glb"), Jpeg);
        File.WriteAllBytes(At("still.glb"), SkinnedColumnFixture.BuildGlb(static g => g.Remove("animations")));
        WriteGrid(At("broken.glb"), Jpeg[..40]);
        string[][] commands =
        [
            ["model", "cook", At("missing.glb"), "--out", At("x.smasset")],
            ["model", "cook", At("broken.glb"), "--out", At("x.smasset")],
            ["model", "cook", At("grid.glb"), "--out", At("x.bin")],
            ["model", "cook", At("grid.glb"), "--out", At("x.smasset"), "--lods", "0.2,0.5"],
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
    private static void WriteGrid(string path, byte[] jpeg)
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
        var material = new MeshMaterial("Photo", 1, 1, 1, 1, 0, 0.5f) { BaseColorTextureIndex = 0 };
        var mesh = new MeshData("Grid", [.. vertices], [.. indices], [new MeshPrimitive(0, (uint)indices.Count, 0)], [material]);
        GlbWriter.Write(path, mesh, [new ImportedImage("photo", ImportedImageFormat.Jpeg, jpeg)], [new MeshTexture(0, default)]);
    }
}
