using Smoke.Graphics.Abstractions;
using Silk.NET.Vulkan;
using System.Numerics;

namespace Smoke.Graphics.Vulkan;

public sealed unsafe partial class VulkanViewportRenderer : IVolumetricCloudRenderer
{
    private VulkanVolumetricCloudPass _cloudPass = null!;
    private ImageView _cloudDistanceView;

    partial void InitializeClouds() => _cloudPass = new VulkanVolumetricCloudPass(this, MaxFramesInFlight);
    partial void CreateCloudShadowTarget() => _cloudPass.CreateShadowTarget();
    partial void GetCloudShadowDescriptor(ref DescriptorImageInfo info) =>
        info = new DescriptorImageInfo(_cloudPass.ShadowSampler, _cloudPass.ShadowView, ImageLayout.General);
    partial void RecordCloudShadow(bool draw) => _cloudPass.RecordShadow(_commandBuffer, draw);
    partial void RecordCloudMarch() => _cloudPass.RecordMarch(_commandBuffer);
    partial void RecordCloudComposite() => _cloudPass.RecordComposite(_commandBuffer);
    partial void DestroyCloudTargets()
    {
        _cloudPass.DestroyTargets();
        _cloudDistanceView = default;
    }
    partial void DestroyCloudPipelines() => _cloudPass.DestroyPipelines();
    partial void DestroyClouds() => _cloudPass.DestroyAll();
    partial void FillCloudShadowUniforms(Vector3 worldEye, ref Vector4 cloudShadowMap, ref ViewportRainCloud rainCloud, ref float rainCellBase)
    {
        if (VolumetricClouds is { } cloudSettings && !_loadingFrame && _cloudPass.HasNoise)
        {
            var region = VulkanVolumetricCloudPass.ShadowMapRegion(worldEye, CloudSun.DirectionToLight, in cloudSettings);
            cloudShadowMap = region with { W = cloudSettings.Floor };
            rainCloud = rainCloud with { BaseAltitude = cloudSettings.Floor };
            rainCellBase = cloudSettings.Floor;
        }
    }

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

    partial void PrepareVolumetricClouds(int slot, Vector3 eye, Vector3 worldEye, float modelScale, Vector4 projection, ref bool active)
    {
        _computePost.CloudDistanceActive = false;
        if (VolumetricClouds is not { } settings || _loadingFrame)
        {
            _cloudPass.ResetHistory();
            return;
        }
        // The same basis viewport.vert builds.
        var forward = Vector3.Normalize(-eye);
        var right = Vector3.Normalize(Vector3.Cross(forward, Vector3.UnitY));
        var up = Vector3.Cross(right, forward);
        var camera = new VulkanVolumetricCloudPass.Camera(
            worldEye, new Vector4(right, projection.X), new Vector4(up, projection.Y), forward);
        if (_cloudPass.ShadowResolution < VulkanVolumetricCloudPass.ShadowSize)
        {
            _cloudPass.EnsureFullShadowTarget();
            _shadowDescriptors.UpdateCloudShadowView(
                new DescriptorImageInfo(_cloudPass.ShadowSampler, _cloudPass.ShadowView, ImageLayout.General));
        }
        var sun = CloudSun;
        if (!_cloudPass.Prepare(slot, in settings, VolumetricCloudDrift, in sun, in camera, projection, modelScale,
                _sceneDepthSampledView, _hdrFormat, _msaaSamples))
            return;
        // Prepare waits for the GPU before it replaces the view, so the TAA sets are free to change.
        var distance = _cloudPass.DistanceView;
        if (distance.Handle != _cloudDistanceView.Handle)
        {
            _computePost.SetCloudDistance(_postLayouts.NearestClampSampler, distance, ImageLayout.General);
            _cloudDistanceView = distance;
        }
        _computePost.CloudDistanceActive = true;
        active = true;
    }
}
