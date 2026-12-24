using Smoke.Graphics.Abstractions;

namespace Smoke.Characters;

/// <summary>Tracks visibility for a single-instance character attachment batch.</summary>
public struct CharacterVisualBatch<THandle>(THandle id) where THandle : struct
{
    public readonly THandle Id = id;
    public bool Visible { get; internal set; }
}

public static class CharacterVisualSubmission
{
    public static void Submit(IViewportRenderer renderer, ref CharacterVisualBatch<SkinnedBatchHandle> batch,
        in ViewportMeshInstance pose, ReadOnlySpan<System.Numerics.Matrix4x4> joints, bool visible)
    {
        if (!visible && !batch.Visible)
            return;

        renderer.SetSkinnedMeshInstance(batch.Id, 0, pose with { Visible = visible });
        if (visible)
            renderer.SetSkinnedMeshPalettes(batch.Id, joints);
        batch.Visible = visible;
    }

    public static void Submit(IViewportRenderer renderer, ref CharacterVisualBatch<MeshBatchHandle> batch,
        in ViewportMeshInstance pose, bool visible)
    {
        if (!visible && !batch.Visible)
            return;

        renderer.SetMeshBatchInstance(batch.Id, 0, pose with { Visible = visible });
        batch.Visible = visible;
    }
}
