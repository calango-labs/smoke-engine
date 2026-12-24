using Smoke.Graphics.Abstractions;
using Silk.NET.Vulkan;
using System.Numerics;

namespace Smoke.Graphics.Vulkan;

public sealed unsafe partial class VulkanViewportRenderer : IVolumetricCloudRenderer
{
    private readonly VulkanVolumetricCloudPass _cloudPass;
    private ImageView _cloudDistanceView;

    /// <inheritdoc/>
    public VolumetricCloudSettings? VolumetricClouds
    {
        get;
        set
        {
            value?.Validate();
            field = value;
        }
    }

    /// <inheritdoc/>
    public VolumetricCloudDrift VolumetricCloudDrift { get; set; }

    /// <inheritdoc/>
    public DirectionalLight? VolumetricCloudSun { get; set; }

    private DirectionalLight CloudSun => VolumetricCloudSun ?? _light;

    /// <inheritdoc/>
    public void SetVolumetricCloudNoise(VolumetricCloudNoise noise)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(noise);
        _cloudPass.SetNoise(noise);
    }

    /// <inheritdoc/>
    public void SetVolumetricCloudLights(ReadOnlySpan<VolumetricCloudLight> lights) => _cloudPass.SetLights(lights);

    /// <inheritdoc/>
    public void SetVolumetricCloudEffectors(ReadOnlySpan<VolumetricCloudEffector> effectors) => _cloudPass.SetEffectors(effectors);

    private bool PrepareVolumetricClouds(int slot, Vector3 eye, Vector3 worldEye, float modelScale, Vector4 projection)
    {
        _computePost.CloudDistanceActive = false;
        if (VolumetricClouds is not { } settings || _loadingFrame)
        {
            _cloudPass.ResetHistory();
            return false;
        }
        // The same basis viewport.vert builds.
        var forward = Vector3.Normalize(-eye);
        var right = Vector3.Normalize(Vector3.Cross(forward, Vector3.UnitY));
        var up = Vector3.Cross(right, forward);
        var camera = new VulkanVolumetricCloudPass.Camera(
            worldEye, new Vector4(right, projection.X), new Vector4(up, projection.Y), forward);
        var sun = CloudSun;
        if (!_cloudPass.Prepare(slot, in settings, VolumetricCloudDrift, in sun, in camera, projection, modelScale,
                _sceneDepthSampledView, _hdrFormat, _msaaSamples))
            return false;
        // Prepare waits for the GPU before it replaces the view, so the TAA sets are free to change.
        var distance = _cloudPass.DistanceView;
        if (distance.Handle != _cloudDistanceView.Handle)
        {
            _computePost.SetCloudDistance(_postLayouts.NearestClampSampler, distance, ImageLayout.General);
            _cloudDistanceView = distance;
        }
        _computePost.CloudDistanceActive = true;
        return true;
    }
}
