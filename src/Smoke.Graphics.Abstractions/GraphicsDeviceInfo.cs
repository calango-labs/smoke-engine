namespace Smoke.Graphics.Abstractions;

/// <summary>Stable, API-independent information about a graphics adapter.</summary>
public sealed record GraphicsDeviceInfo(string Name, string ApiVersion, bool IsDiscrete)
{
    public uint VendorId { get; init; }
    public uint DeviceId { get; init; }
    public uint DriverVersion { get; init; }
    public GraphicsHardwareCapabilities? Capabilities { get; init; }
}

/// <summary>Reports adapters available to a graphics backend.</summary>
public interface IGraphicsDeviceProbe
{
    IReadOnlyList<GraphicsDeviceInfo> EnumerateDevices();
}
