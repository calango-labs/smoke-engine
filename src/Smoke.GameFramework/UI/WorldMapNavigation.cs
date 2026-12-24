using System.Numerics;

namespace Smoke.UI;

public enum MapPointerCommandKind : byte
{
    Move, BeginDrag, EndDrag, Mark, Zoom, Cancel
}

public readonly record struct MapPointerCommand(MapPointerCommandKind Kind, Vector2 Position = default, float Scroll = 0);

public readonly record struct WorldMapPresentation(Vector2 Center, Vector2 Cursor, Vector2? Marker, int ZoomLevel);

/// <summary>Session navigation state shared by the full map and minimap.</summary>
public sealed class WorldMapNavigation(Vector2 size)
{
    private const int MaximumZoomLevel = 5;
    private const float EdgePaddingPixels = 18f;
    private const float MarkerSelectionRadiusPixels = 18f;
    private int _zoomLevel = 2;
    private Vector2 _viewCenter;
    private Vector2? _pointer;
    private bool _dragging;
    private float _scrollRemainder;

    public Vector2 Size { get; } = size;
    public Vector2 CursorPosition { get; private set; }
    public Vector2? Marker { get; private set; }
    public WorldMapPresentation Presentation => new(_viewCenter, CursorPosition, Marker, _zoomLevel);

    public void Open(Vector2 position)
    {
        CursorPosition = _viewCenter = ClampToWorld(position);
        CancelPointer();
    }

    public void Update(Vector2 pan, int zoomSteps, bool toggleMarker, float dt, Vector2 viewportSize)
    {
        if (zoomSteps != 0)
        {
            _zoomLevel = Math.Clamp(_zoomLevel + zoomSteps, 0, MaximumZoomLevel);
            _viewCenter = CursorPosition;
        }
        var pixelsPerMeter = GetPixelsPerMeter(GetInnerViewportSize(viewportSize));
        if (pan != Vector2.Zero)
            CursorPosition = _viewCenter = ClampToWorld(CursorPosition + pan * (400f * dt / pixelsPerMeter));

        if (toggleMarker)
            ToggleMarker(pixelsPerMeter);
    }

    public void HandlePointer(in MapPointerCommand command, Vector2 min, Vector2 max, float pixelsToVirtual)
    {
        var point = command.Position * pixelsToVirtual;
        var view = GetView(min, max);
        switch (command.Kind)
        {
            case MapPointerCommandKind.Move:
                MovePointer(point, view);
                break;
            case MapPointerCommandKind.BeginDrag:
                _pointer = point;
                _dragging = view.Contains(point, 0f);
                SelectPointerPosition(point, view);
                break;
            case MapPointerCommandKind.EndDrag:
                MovePointer(point, view);
                _dragging = false;
                break;
            case MapPointerCommandKind.Mark:
                _pointer = point;
                if (!_dragging && SelectPointerPosition(point, view))
                    ToggleMarker(view.PixelsPerMeter);
                break;
            case MapPointerCommandKind.Zoom:
                ZoomAtPointer(command.Scroll, view);
                break;
            case MapPointerCommandKind.Cancel:
                CancelPointer();
                break;
        }
    }

    private void MovePointer(Vector2 point, MapView view)
    {
        if (_dragging && _pointer is { } previous)
        {
            var center = ClampViewCenter(view.Center - (point - previous) / view.PixelsPerMeter, view.Max - view.Min, view.PixelsPerMeter);
            _viewCenter = center;
            view = view with { Center = center };
        }
        _pointer = point;
        SelectPointerPosition(point, view);
    }

    private void ZoomAtPointer(float scroll, MapView view)
    {
        var anchor = _pointer ?? view.Project(CursorPosition);
        if (!view.Contains(anchor, 0f) || !float.IsFinite(scroll))
            return;

        _scrollRemainder += Math.Clamp(scroll, -MaximumZoomLevel, MaximumZoomLevel);
        var steps = (int)_scrollRemainder;
        _scrollRemainder -= steps;
        var level = Math.Clamp(_zoomLevel + steps, 0, MaximumZoomLevel);
        if (level == _zoomLevel)
            return;

        var world = view.Unproject(anchor);
        _zoomLevel = level;
        var viewport = view.Max - view.Min;
        var scale = GetPixelsPerMeter(GetInnerViewportSize(viewport));
        _viewCenter = ClampViewCenter(world - (anchor - view.ScreenCenter) / scale, viewport, scale);
        if (_pointer.HasValue)
            SelectPointerPosition(anchor, view with { Center = _viewCenter, PixelsPerMeter = scale });
    }

    private bool SelectPointerPosition(Vector2 point, in MapView view)
    {
        if (!view.Contains(point, 0f))
            return false;

        var world = view.Unproject(point);
        var clamped = ClampToWorld(world);
        // Allow a click just outside the terrain to snap onto the exact edge.
        if (Vector2.DistanceSquared(clamped, world) > EdgePaddingPixels * EdgePaddingPixels /
            (view.PixelsPerMeter * view.PixelsPerMeter))
            return false;

        CursorPosition = clamped;
        return true;
    }

    private void CancelPointer()
    {
        _dragging = false;
        _pointer = null;
        _scrollRemainder = 0f;
    }

    private void ToggleMarker(float pixelsPerMeter) =>
        Marker = IsMarkerAtCursor(pixelsPerMeter) ? null : CursorPosition;

    public bool IsMarkerAtCursor(float pixelsPerMeter)
    {
        var radius = MarkerSelectionRadiusPixels / pixelsPerMeter;
        return Marker is { } marker && Vector2.DistanceSquared(marker, CursorPosition) <= radius * radius;
    }

    public MapView GetView(Vector2 min, Vector2 max)
    {
        // Keep the reach of the cursor independent of the camera's visible bounds. The gutter
        // leaves space for the cursor and marker to remain fully visible on the world's edge.
        var viewport = max - min;
        var pixelsPerMeter = GetPixelsPerMeter(GetInnerViewportSize(viewport));
        return new MapView(min, max, ClampViewCenter(_viewCenter, viewport, pixelsPerMeter), pixelsPerMeter);
    }

    private Vector2 ClampViewCenter(Vector2 center, Vector2 viewport, float pixelsPerMeter)
    {
        var margin = Vector2.Min(GetInnerViewportSize(viewport) / pixelsPerMeter, Size) * 0.5f;
        return Vector2.Clamp(center, margin, Size - margin);
    }

    private Vector2 ClampToWorld(Vector2 position) => Vector2.Clamp(position, Vector2.Zero, Size);

    private static Vector2 GetInnerViewportSize(Vector2 viewport) =>
        Vector2.Max(Vector2.One, viewport - new Vector2(2f * EdgePaddingPixels));

    private float GetPixelsPerMeter(Vector2 innerViewport) =>
        MathF.Min(innerViewport.X / Size.X, innerViewport.Y / Size.Y) * MathF.Pow(1.6f, _zoomLevel);
}

public readonly record struct MapView(Vector2 Min, Vector2 Max, Vector2 Center, float PixelsPerMeter)
{
    public Vector2 ScreenCenter => (Min + Max) * 0.5f;
    public Vector2 WorldSpan => (Max - Min) / PixelsPerMeter;

    public Vector2 Project(Vector2 worldPosition) => ScreenCenter + (worldPosition - Center) * PixelsPerMeter;
    public Vector2 Unproject(Vector2 screenPosition) => Center + (screenPosition - ScreenCenter) / PixelsPerMeter;

    public Vector4 ImageUv(Vector2 worldSize)
    {
        var half = WorldSpan * 0.5f;
        var min = (Center - half) / worldSize;
        var max = (Center + half) / worldSize;
        return new Vector4(min, max.X, max.Y);
    }

    public bool Contains(Vector2 point, float margin) =>
        point.X >= Min.X + margin && point.X <= Max.X - margin &&
        point.Y >= Min.Y + margin && point.Y <= Max.Y - margin;
}
