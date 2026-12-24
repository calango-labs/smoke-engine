namespace Smoke.Graphics.Abstractions;

/// <summary>Stable, API-independent information about a graphics adapter.</summary>
public sealed record GraphicsDeviceInfo(string Name, string ApiVersion, bool IsDiscrete);

/// <summary>Reports adapters available to a graphics backend.</summary>
public interface IGraphicsDeviceProbe
{
    IReadOnlyList<GraphicsDeviceInfo> EnumerateDevices();
}
