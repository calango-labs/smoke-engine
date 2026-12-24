using Smoke.Mathematics;
using Smoke.Platform;
using System.Numerics;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Built-in orbit camera and model-bounds framing used by <see cref="VulkanViewportRenderer"/>
/// when no external follow/game camera is supplied.
/// </summary>
internal sealed class VulkanPreviewOrbitCamera
{
    private float _lastPointerX;
    private float _lastPointerY;
    private bool _dragging;
    private bool _hasPointerPosition;

    public float Yaw { get; private set; } = 0.709f;
    public float Pitch { get; private set; } = 0.463f;
    public float Distance { get; private set; } = 5.152f;
    public float ModelScale { get; private set; } = 1f;
    public Vector3 ModelCenter { get; private set; }
    public BoundingBox3 Bounds { get; private set; } = new(-Vector3.One, Vector3.One);

    public void ProcessInput(in PointerInput input)
    {
        switch (input.Kind)
        {
            case PointerInputKind.SecondaryButton:
                _dragging = input.IsDown;
                _hasPointerPosition = false;
                break;
            case PointerInputKind.Position:
                if (input.X < -1e20f || input.Y < -1e20f || !float.IsFinite(input.X) || !float.IsFinite(input.Y))
                {
                    _hasPointerPosition = false;
                    break;
                }
                if (_dragging && _hasPointerPosition)
                {
                    Yaw -= (input.X - _lastPointerX) * 0.006f;
                    Pitch = Math.Clamp(Pitch - (input.Y - _lastPointerY) * 0.006f, -1.35f, 1.35f);
                }
                _lastPointerX = input.X;
                _lastPointerY = input.Y;
                _hasPointerPosition = true;
                break;
            case PointerInputKind.Wheel:
                Distance = Math.Clamp(Distance * MathF.Pow(0.9f, input.Y), 2f, 12f);
                break;
            case PointerInputKind.FocusLost:
                _dragging = false;
                _hasPointerPosition = false;
                break;
        }
    }

    public void FitBounds(Vector3 minimum, Vector3 maximum)
    {
        Bounds = new BoundingBox3(minimum, maximum);
        ModelCenter = minimum * 0.5f + maximum * 0.5f;
        var halfExtent = maximum * 0.5f - minimum * 0.5f;
        var largestHalfExtent = MathF.Max(halfExtent.X, MathF.Max(halfExtent.Y, halfExtent.Z));
        ModelScale = largestHalfExtent > 5e-7f ? 0.72f / largestHalfExtent : 1f;
    }
}
