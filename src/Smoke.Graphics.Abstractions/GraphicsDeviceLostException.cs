namespace Smoke.Graphics.Abstractions;

/// <summary>
/// The graphics device stopped responding, for example after a driver reset or update. The renderer and everything uploaded to it
/// are gone. Save what matters and run the game again to get a new device.
/// </summary>
public sealed class GraphicsDeviceLostException(string operation)
    : Exception($"The graphics device was lost during {operation}. The renderer cannot continue.");
