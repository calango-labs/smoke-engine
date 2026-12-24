using Silk.NET.Vulkan;
using System.Numerics;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// The temporal anti-aliasing frame state: the sub-pixel jitter of the frame being drawn, which history image
/// holds the previous result and the camera it was drawn with. <see cref="BeginFrame"/> picks the jitter before the scene is
/// drawn, <see cref="Resolve"/> gives the post-process recorder what the resolve needs, and <see cref="EndFrame"/> makes this
/// frame's result the history. The images themselves live in <see cref="VulkanTaaTargets"/>.
/// </summary>
internal sealed class VulkanTaaPass
{
    // Share of the reprojected history kept each frame.
    private const float Feedback = 0.9f;

    private int _frame;
    private int _historyIndex;
    private bool _historyValid;
    private Vector3 _center;
    private Vector3 _prevEye;
    private Vector2 _prevFocal;
    private Vector3 _prevCenter;
    private float _prevScale;
    private Vector2 _prevUvScale = Vector2.One;

    /// <summary>
    /// The camera of the history image this frame reads, for screen-space reflections: eye (xyz) and scale (w), scene centre
    /// (xyz), focal lengths (xy) and UV scale (zw). <see cref="HistoryIndex"/> names the image; nothing is valid while
    /// <see cref="HasHistory"/> is false.
    /// </summary>
    public bool HasHistory => Active && _historyValid;

    public int HistoryIndex => _historyIndex;

    public Vector4 HistoryEye => new(_prevEye, _prevScale);

    public Vector3 HistoryCenter => _prevCenter;

    public Vector4 HistoryFocalAndUvScale => new(_prevFocal, _prevUvScale.X, _prevUvScale.Y);

    /// <summary>True when this frame is resolved against the history.</summary>
    public bool Active { get; private set; }

    /// <summary>This frame's offset in NDC, applied to the scene's projection (zero when inactive).</summary>
    public Vector2 Jitter { get; private set; }

    /// <summary>Starts a frame: picks the next jitter of a Halton (2, 3) sequence over eight frames.</summary>
    public void BeginFrame(bool active, Extent2D extent, Vector3 sceneCenter)
    {
        Active = active;
        _center = sceneCenter;
        Jitter = Vector2.Zero;
        if (!active)
            return;
        _frame = (_frame + 1) % 8;
        Jitter = new Vector2((Halton(_frame + 1, 2) - 0.5f) * 2f / extent.Width, (Halton(_frame + 1, 3) - 0.5f) * 2f / extent.Height);
    }

    /// <summary>The resolve of this frame: the history image it reads, the one it writes, and its push constants.</summary>
    public VulkanPostProcessRecorder.TaaResolve Resolve(
        Vector3 eye, float modelScale, Vector4 projection, Extent2D renderExtent, Extent2D maxRenderExtent)
    {
        var currUvScale = new Vector2(
            (float)renderExtent.Width / Math.Max(1u, maxRenderExtent.Width),
            (float)renderExtent.Height / Math.Max(1u, maxRenderExtent.Height));
        var prevUvScale = _historyValid ? _prevUvScale : currUvScale;
        return new(Active, _historyIndex, 1 - _historyIndex, new VulkanPostProcessRecorder.TaaConstants
        {
            Eye = new Vector4(eye, modelScale),
            Center = new Vector4(_center, _historyValid ? 1f : 0f),
            PrevEye = new Vector4(_prevEye, _prevScale),
            PrevCenter = new Vector4(_prevCenter, Feedback),
            Projection = projection,
            HistoryFocalAndTexel = new Vector4(_historyValid ? _prevFocal : new Vector2(projection.X, projection.Y),
                1f / renderExtent.Width, 1f / renderExtent.Height),
            UvScales = new Vector4(currUvScale.X, currUvScale.Y, prevUvScale.X, prevUvScale.Y)
        });
    }

    /// <summary>After the frame is recorded: its result becomes the history, or the history is dropped if it was not resolved.</summary>
    public void EndFrame(Vector3 eye, float modelScale, Vector4 projection, Extent2D renderExtent, Extent2D maxRenderExtent)
    {
        if (!Active)
        {
            _historyValid = false;
            return;
        }
        _historyIndex = 1 - _historyIndex;
        _historyValid = true;
        _prevEye = eye;
        _prevFocal = new Vector2(projection.X, projection.Y);
        _prevCenter = _center;
        _prevScale = modelScale;
        _prevUvScale = new Vector2(
            (float)renderExtent.Width / Math.Max(1u, maxRenderExtent.Width),
            (float)renderExtent.Height / Math.Max(1u, maxRenderExtent.Height));
    }

    /// <summary>Drops the history (new or resized images): the next resolve starts from the current frame alone.</summary>
    public void Reset()
    {
        _historyIndex = 0;
        _historyValid = false;
        _prevUvScale = Vector2.One;
    }

    private static float Halton(int index, int radix)
    {
        var result = 0f;
        var fraction = 1f / radix;
        while (index > 0)
        {
            result += fraction * (index % radix);
            index /= radix;
            fraction /= radix;
        }
        return result;
    }
}
