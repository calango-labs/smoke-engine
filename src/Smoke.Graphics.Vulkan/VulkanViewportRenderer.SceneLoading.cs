using Smoke.Graphics.Abstractions;
using System.Diagnostics;
using System.Numerics;

namespace Smoke.Graphics.Vulkan;

public sealed unsafe partial class VulkanViewportRenderer
{
    private readonly List<MeshBatchHandle> _loadQueue = [];
    private int _loadIndex;
    private bool _loadingFrame;
    private bool _externalLoading;
    private bool _usedExternalLoading;
    private float _externalLoadingProgress;
    private bool _loadingOverlaySaved;
    private ReadOnlyMemory<ViewportOverlayRectangle> _overlayBeforeLoading;
    private ViewportOverlayRectangle[]? _loadingBar;
    // Uploading each batch costs a couple of milliseconds. Vsync paces loading frames at ~16 ms, so a step of 50 ms keeps the GPU
    // upload busy most of the time while the window still pumps messages about 15 times a second.
    private const double LoadingStepMilliseconds = 50.0;

    /// <summary>
    /// When true, the batches added before the first frame are not uploaded inside it: <see cref="RenderFrame"/> uploads them in
    /// steps, drawing a loading frame (sky and a progress bar, no meshes) between steps, and the first frame of the scene follows
    /// once everything is resident. Set before the first <see cref="RenderFrame"/>. Defaults to false: everything uploads in the
    /// first frame.
    /// </summary>
    public bool DeferSceneUploads { get; set; }

    /// <summary>
    /// True until the deferred first-scene upload has finished. The host should not run application updates meanwhile.
    /// <see cref="PresentedFrameCount"/> does not count loading frames.
    /// </summary>
    public bool IsLoadingScene => DeferSceneUploads && (_externalLoading || !_initialized || _loadIndex < _loadQueue.Count);

    /// <summary>0 to 1 progress of the deferred first-scene upload.</summary>
    public float SceneLoadingProgress
    {
        get
        {
            if (_externalLoading)
                return _externalLoadingProgress * 0.55f;
            if (_loadQueue.Count == 0)
                return IsLoadingScene ? 0f : 1f;
            var gpuFraction = _loadIndex / (float)_loadQueue.Count;
            return _usedExternalLoading ? 0.55f + gpuFraction * 0.45f : gpuFraction;
        }
    }

    public void SetExternalSceneLoading(bool active, float progress = 0f)
    {
        _externalLoading = active;
        if (active)
            _usedExternalLoading = true;
        else if (_loadQueue.Count == 0 && _loadingOverlaySaved)
            FinishSceneLoading();
        _externalLoadingProgress = Math.Clamp(progress, 0f, 1f);
    }

    private void AdvanceSceneLoading()
    {
        if (!_loadingOverlaySaved)
        {
            _overlayBeforeLoading = _overlayPass.Rectangles;
            _loadingOverlaySaved = true;
        }

        if (!_externalLoading && _loadIndex < _loadQueue.Count)
        {
            var start = Stopwatch.GetTimestamp();
            // Without a group every mesh would wait for its own GPU submission.
            IMeshUploadBatch uploads = this;
            var ownsGroup = !_groupUploads;
            if (ownsGroup)
                uploads.BeginMeshUploads();
            try
            {
                while (_loadIndex < _loadQueue.Count && Stopwatch.GetElapsedTime(start).TotalMilliseconds < LoadingStepMilliseconds)
                {
                    var id = _loadQueue[_loadIndex++];
                    // A batch may have been removed, or already uploaded as the shared-material source of an earlier one.
                    if (_deferredMeshBatches.TryGetValue(id, out var batch) && batch.Pending is not null)
                        UploadBatch(batch);
                }
            }
            finally
            {
                if (ownsGroup)
                    uploads.EndMeshUploads();
            }
        }

        var width = (float)_extent.Width;
        var height = (float)_extent.Height;
        var barWidth = MathF.Min(width * 0.4f, 520f);
        var barHeight = MathF.Max(4f, height * 0.006f);
        var x = (width - barWidth) * 0.5f;
        var y = height * 0.82f;
        var fraction = Math.Clamp(SceneLoadingProgress, 0.02f, 1f);
        _loadingBar ??= new ViewportOverlayRectangle[2];
        _loadingBar[0] = new ViewportOverlayRectangle(new Vector4(x, y, barWidth, barHeight), new Vector4(0f, 0f, 0f, 0.45f));
        _loadingBar[1] = new ViewportOverlayRectangle(new Vector4(x, y, MathF.Max(barWidth * fraction, 1f), barHeight),
            new Vector4(0.93f, 0.80f, 0.45f, 0.95f));
        _overlayPass.SetRectangles(_loadingBar);
    }

    /// <summary>
    /// After the last loading frame (it shows the full bar): every batch joins the scene at once, so the loading screen never
    /// shows a half-built world, and the overlay goes back to what it was.
    /// </summary>
    private void FinishSceneLoading()
    {
        foreach (var id in _loadQueue)
        {
            if (_deferredMeshBatches.Remove(id, out var batch))
                AddResidentBatch(id, batch);
        }
        _loadQueue.Clear();
        _loadIndex = 0;
        _usedExternalLoading = false;
        if (_loadingOverlaySaved)
        {
            _overlayPass.SetRectangles(_overlayBeforeLoading);
            _overlayBeforeLoading = default;
            _loadingOverlaySaved = false;
        }
        _loadingBar = null;
    }
}
