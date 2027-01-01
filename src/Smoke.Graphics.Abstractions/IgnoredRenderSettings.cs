namespace Smoke.Graphics.Abstractions;

/// <summary>Opt-in settings that are on but change nothing, because something they need is missing.</summary>
[Flags]
public enum IgnoredRenderSettings
{
    None = 0,
    /// <summary>The device does not support the requested sample count. <see cref="IRenderSettings.ActiveMsaaSampleCount"/> has the one in use.</summary>
    MsaaSampleCount = 1 << 0,
    /// <summary>Motion blur needs HDR, post-processing, temporal anti-aliasing, an atmosphere and one MSAA sample.</summary>
    MotionBlur = 1 << 1,
    /// <summary>Depth of field needs post-processing and an atmosphere.</summary>
    DepthOfField = 1 << 2,
    /// <summary>Auto exposure needs post-processing and an atmosphere with tone mapping.</summary>
    AutoExposure = 1 << 3,
    /// <summary>Volumetric clouds need <see cref="IVolumetricCloudRenderer.SetVolumetricCloudNoise"/>.</summary>
    VolumetricClouds = 1 << 4
}
