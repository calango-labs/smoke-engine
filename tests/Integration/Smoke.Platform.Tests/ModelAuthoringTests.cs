using Smoke.Assets;
using Smoke.Assets.Gltf;
using Smoke.Graphics.Abstractions;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class ModelAuthoringTests
{
    [Fact]
    public void GlbImportsOnColdCacheAndProjectsAlongsideCookedModels()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "triangle.glb");
            GlbWriter.Write(path, new MeshData("Triangle",
                [
                    new MeshVertex(0, 1, 0, 1, 1, 1, 0, 0, 1),
                    new MeshVertex(-1, -1, 0, 1, 1, 1, 0, 0, 1),
                    new MeshVertex(1, -1, 0, 1, 1, 1, 0, 0, 1)
                ], [0, 1, 2]));

            var asset = StaticModelAuthoring.LoadStaticModelCompressed(path, directory.FullName);
            Assert.Equal(3, asset.Mesh.Indices.Length);
            if (CookedAssetCache.IsEnabled)
            {
                var cached = Assert.Single(directory.GetFiles("*.smasset", SearchOption.AllDirectories));
                Assert.Equal(3, StaticModelAsset.Load(cached.FullName).Mesh.Indices.Length);
            }

            var cooked = Path.Combine(directory.FullName, "triangle.smasset");
            asset.WriteCookedPrecompressed(cooked);
            var scene = new SceneDocument(SceneDocument.CurrentVersion,
                [new ScenePlacement("Cooked") { Model = cooked }]);
            Assert.Equal(1, scene.Project().InstanceCount);
            Assert.Equal(1, SceneBatchProjection.Create(scene).InstanceCount);

            var mixed = scene with { Entities = [.. scene.Entities, new ScenePlacement("Source") { Model = path }] };
            Assert.Equal(2, mixed.Project(StaticModelAuthoring.Load).InstanceCount);
            Assert.Equal(2, SceneBatchProjection.Create(mixed, StaticModelAuthoring.Load).InstanceCount);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
