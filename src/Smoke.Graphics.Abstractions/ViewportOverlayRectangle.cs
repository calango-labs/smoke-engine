using System.Numerics;
using System.Runtime.InteropServices;

namespace Smoke.Graphics.Abstractions;

/// <summary>A filled rectangle in drawable pixels, measured from the top left.</summary>
/// <param name="Bounds">X, Y, width and height in pixels.</param>
/// <param name="Color">Linear RGB and straight alpha in the range 0–1.</param>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct ViewportOverlayRectangle(Vector4 Bounds, Vector4 Color);
