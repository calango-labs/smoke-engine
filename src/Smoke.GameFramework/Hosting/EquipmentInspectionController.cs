using Smoke.Graphics.Abstractions;
using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.Hosting;

/// <summary>
/// Opt-in 3D equipment inspection camera and isolated preview scene controller.
/// Uses semantic orbit/zoom/select inputs, fits framing to target bounds, allocates exclusive
/// preview batches only while open, enforces renderer ownership on close, and never mutates
/// the main gameplay camera or main scene batches.
/// </summary>
public sealed class EquipmentInspectionController
{
    public const float DefaultMinPitch = -1.35f;
    public const float DefaultMaxPitch = 1.35f;

    private readonly float _fovRadians;
    private float _yaw;
    private float _pitch;
    private float _distance;
    private float _minDistance;
    private float _maxDistance;
    private Vector3 _target;
    private bool _isOpen;
    private GameScene? _inspectionScene;
    private IViewportRenderer? _ownerRenderer;
    private readonly Dictionary<string, Entity> _slotPreviewEntities = new(StringComparer.Ordinal);
    private string? _selectedSlotId;
    private string? _previewSlotId;
    private string? _previewPartId;
    private bool _previewPreviousVisible;
    private int _openCount;
    private int _closeCount;

    public EquipmentInspectionController(float verticalFovRadians = MathF.PI / 3.5f)
    {
        if (!float.IsFinite(verticalFovRadians) || verticalFovRadians <= 0.05f || verticalFovRadians >= MathF.PI - 0.05f)
            throw new ArgumentOutOfRangeException(nameof(verticalFovRadians));
        _fovRadians = verticalFovRadians;
        _minDistance = 0.5f;
        _maxDistance = 20f;
        _distance = 3f;
    }

    public bool IsOpen => _isOpen;
    public float Yaw => _yaw;
    public float Pitch => _pitch;
    public float Distance => _distance;
    public float MinDistance => _minDistance;
    public float MaxDistance => _maxDistance;
    public Vector3 Target => _target;
    public string? SelectedSlotId => _selectedSlotId;
    public string? PreviewSlotId => _previewSlotId;
    public string? PreviewPartId => _previewPartId;
    public int OpenCount => _openCount;
    public int CloseCount => _closeCount;
    public bool HasExclusiveResources => _inspectionScene is not null;

    /// <summary>Fits camera target and clamped zoom limits to the inspected object's 3D bounds.</summary>
    public void FrameBounds(BoundingBox3 bounds, float padding = 1.35f)
    {
        if (!float.IsFinite(padding) || padding <= 0f)
            throw new ArgumentOutOfRangeException(nameof(padding));

        _target = (bounds.Min + bounds.Max) * 0.5f;
        float radius = MathF.Max(0.25f, Vector3.Distance(bounds.Min, bounds.Max) * 0.5f);
        float fitDistance = (radius * padding) / MathF.Sin(_fovRadians * 0.5f);
        _minDistance = MathF.Max(0.25f, radius * 1.1f);
        _maxDistance = MathF.Max(_minDistance + 1f, fitDistance * 3.0f);
        _distance = Math.Clamp(fitDistance, _minDistance, _maxDistance);
    }

    /// <summary>Applies semantic orbit deltas (radians), clamping pitch safely away from poles.</summary>
    public void Orbit(float deltaYawRadians, float deltaPitchRadians)
    {
        if (!float.IsFinite(deltaYawRadians) || !float.IsFinite(deltaPitchRadians))
            return;
        _yaw += deltaYawRadians;
        _pitch = Math.Clamp(_pitch + deltaPitchRadians, DefaultMinPitch, DefaultMaxPitch);
    }

    /// <summary>Applies a semantic zoom delta (positive zooms out, negative zooms in) within clamped bounds.</summary>
    public void Zoom(float deltaDistance)
    {
        if (!float.IsFinite(deltaDistance))
            return;
        _distance = Math.Clamp(_distance + deltaDistance, _minDistance, _maxDistance);
    }

    public void SelectSlot(string? slotId) => _selectedSlotId = slotId;

    /// <summary>Computes the isolated inspection <see cref="Camera3D"/> without modifying the main game camera.</summary>
    public Camera3D GetInspectionCamera(float nearPlane = 0.05f, float farPlane = 100f)
    {
        float cosPitch = MathF.Cos(_pitch);
        var offset = new Vector3(
            MathF.Sin(_yaw) * cosPitch * _distance,
            MathF.Sin(_pitch) * _distance,
            MathF.Cos(_yaw) * cosPitch * _distance);
        return new Camera3D(_target + offset, _target, Vector3.UnitY, _fovRadians, nearPlane, farPlane);
    }

    /// <summary>
    /// Opens an isolated inspection session, allocating exclusive GPU batches only while open.
    /// If already open, closes the prior session on its owning renderer before opening on <paramref name="renderer"/>.
    /// If committing the inspection scene fails, rolls back cleanly leaving zero leaked batches.
    /// </summary>
    public void Open(
        IViewportRenderer renderer,
        BoundingBox3 bounds,
        Func<GameScene, Dictionary<string, Entity>> buildInspectionScene)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        ArgumentNullException.ThrowIfNull(buildInspectionScene);

        if (_isOpen)
            Close(_ownerRenderer ?? renderer);

        FrameBounds(bounds);
        var scene = new GameScene();
        var slotMap = buildInspectionScene(scene) ?? throw new InvalidOperationException("Inspection scene builder returned null slot map.");
        try
        {
            scene.InitializeAdditive(renderer);
        }
        catch
        {
            if (scene.IsAttachedToRenderer)
                scene.ReleaseRendererResources(renderer);
            throw;
        }

        _inspectionScene = scene;
        _ownerRenderer = renderer;
        _slotPreviewEntities.Clear();
        foreach (var kv in slotMap)
            _slotPreviewEntities[kv.Key] = kv.Value;

        _previewSlotId = null;
        _previewPartId = null;
        _previewPreviousVisible = false;
        _isOpen = true;
        _openCount++;
    }

    /// <summary>
    /// Shows a candidate preview entity for <paramref name="slotId"/> before transaction commit.
    /// Rejects invalid or whitespace <paramref name="slotId"/>/<paramref name="partId"/> without mutating any active preview.
    /// Switching to a different slot restores the previous slot's exact pre-preview visibility first.
    /// Switching <paramref name="partId"/> on the same slot preserves the original pre-preview visibility for cancellation.
    /// </summary>
    public bool BeginPartPreview(string slotId, string partId)
    {
        if (!_isOpen || string.IsNullOrWhiteSpace(slotId) || string.IsNullOrWhiteSpace(partId))
            return false;
        if (!_slotPreviewEntities.TryGetValue(slotId, out var entity))
            return false;

        if (_previewSlotId is not null)
        {
            if (string.Equals(_previewSlotId, slotId, StringComparison.Ordinal))
            {
                _previewPartId = partId;
                entity.Visible = true;
                return true;
            }

            if (_slotPreviewEntities.TryGetValue(_previewSlotId, out var previousEntity))
                previousEntity.Visible = _previewPreviousVisible;
        }

        _previewPreviousVisible = entity.Visible;
        _previewSlotId = slotId;
        _previewPartId = partId;
        entity.Visible = true;
        return true;
    }

    /// <summary>Cancels the active part preview and restores the slot's exact pre-preview visibility.</summary>
    public void CancelPartPreview()
    {
        if (_previewSlotId is not null && _slotPreviewEntities.TryGetValue(_previewSlotId, out var entity))
            entity.Visible = _previewPreviousVisible;
        _previewSlotId = null;
        _previewPartId = null;
        _previewPreviousVisible = false;
    }

    /// <summary>Confirms the active part preview, leaving the installed part visible.</summary>
    public void ConfirmPartPreview()
    {
        _previewSlotId = null;
        _previewPartId = null;
        _previewPreviousVisible = false;
    }

    /// <summary>Flushes dirty inspection scene updates to <paramref name="renderer"/> while open.</summary>
    public void Draw(IViewportRenderer renderer)
    {
        if (_isOpen && _inspectionScene is not null)
            _inspectionScene.Draw(renderer);
    }

    /// <summary>
    /// Closes the inspection session and releases all exclusive GPU batches on the owning renderer and managed references.
    /// When <paramref name="renderer"/> is <see langword="null"/>, releases using the renderer the session was opened on.
    /// Throws <see cref="InvalidOperationException"/> without mutating state if a non-null <paramref name="renderer"/>
    /// does not match the owning renderer. Safe to call repeatedly once closed.
    /// </summary>
    public void Close(IViewportRenderer? renderer = null)
    {
        if (!_isOpen && _inspectionScene is null)
            return;

        var scene = _inspectionScene;
        var ownerRenderer = _ownerRenderer ?? scene?.AttachedRenderer;
        if (renderer is not null && ownerRenderer is not null && !ReferenceEquals(renderer, ownerRenderer))
        {
            throw new InvalidOperationException(
                "Cannot close equipment inspection using a different renderer than the one it was opened on.");
        }

        var targetRenderer = renderer ?? ownerRenderer;
        if (scene is { IsAttachedToRenderer: true } && targetRenderer is null)
        {
            throw new InvalidOperationException(
                "Cannot close equipment inspection without its owning renderer.");
        }

        _inspectionScene = null;
        _ownerRenderer = null;
        _slotPreviewEntities.Clear();
        _previewSlotId = null;
        _previewPartId = null;
        _previewPreviousVisible = false;
        _selectedSlotId = null;
        _isOpen = false;
        _closeCount++;

        if (scene is not null && targetRenderer is not null)
            scene.ReleaseRendererResources(targetRenderer);
    }
}
