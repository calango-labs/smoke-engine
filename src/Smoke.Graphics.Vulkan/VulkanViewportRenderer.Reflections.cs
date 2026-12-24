using System.Numerics;

namespace Smoke.Graphics.Vulkan;

public sealed partial class VulkanViewportRenderer
{
    /// <inheritdoc />
    public bool ScreenSpaceReflectionsEnabled { get; set; } = true;

    /// <summary>
    /// Points screen-space reflections at the temporal anti-aliasing history this frame reads: last frame's resolved colour,
    /// with the view depth in alpha, seen by last frame's camera. Without a history (temporal anti-aliasing off, or its first
    /// frame) reflections fall back to the environment map.
    /// </summary>
    private void WriteReflectionHistory(ref SceneUniforms uniforms)
    {
        if (!ScreenSpaceReflectionsEnabled || !_taa.HasHistory)
        {
            uniforms.ReflectionCenter = new Vector4(0f, 0f, 0f, -1f);
            return;
        }
        uniforms.ReflectionEye = _taa.HistoryEye;
        uniforms.ReflectionCenter = new Vector4(_taa.HistoryCenter, _taa.HistoryIndex);
        uniforms.ReflectionFocal = _taa.HistoryFocalAndUvScale;
    }
}
