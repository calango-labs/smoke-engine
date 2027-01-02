using Smoke.Assets;
using Smoke.Graphics.Abstractions;
using Smoke.Hosting;

namespace Smoke;

/// <summary>Connects cooked models to <see cref="GameScene"/>.</summary>
public static class StaticModelVisuals
{
    private const float Lod1ScreenSize = 0.25f;
    private const float Lod2ScreenSize = 0.08f;

    /// <summary>
    /// Creates a visual with the textures of the model and its levels of detail. The mid-distance level is drawn below 25% of the view
    /// height and the far one below 8%. Keep the result and add it repeatedly to draw the entities as instances.
    /// </summary>
    /// <remarks>Use a <c>with</c> expression to choose other <see cref="MeshVisual.Lods"/> or a <see cref="MeshVisual.MaxDrawDistance"/>.</remarks>
    public static MeshVisual ToVisual(this StaticModelAsset model)
    {
        ArgumentNullException.ThrowIfNull(model);
        MeshLod[] lods = (model.Lod1Mesh, model.Lod2Mesh) switch
        {
            ({ } lod1, { } lod2) => [new(lod1, Lod1ScreenSize), new(lod2, Lod2ScreenSize)],
            ({ } lod1, null) => [new(lod1, Lod1ScreenSize)],
            (null, { } lod2) => [new(lod2, Lod2ScreenSize)],
            _ => []
        };
        return new MeshVisual(model.Mesh, null, model.Images, model.Textures) { Lods = lods };
    }
}
