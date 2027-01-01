using Smoke.Graphics.Abstractions;
using Silk.NET.Vulkan;
using System.Numerics;

namespace Smoke.Graphics.Vulkan;

public sealed unsafe partial class VulkanViewportRenderer : IVolumetricCloudRenderer
{
    private VulkanVolumetricCloudPass? _cloudPass;
    private VulkanVolumetricCloudPass CloudPass => _cloudPass ??= new(this, MaxFramesInFlight);
    private ImageView _cloudDistanceView;

    partial void QueryCloudImageBytes(ref ulong bytes) => bytes = _cloudPass?.ImageBytes() ?? 0;

    partial void GetCloudShadowDescriptor(ref DescriptorImageInfo info)
    {
        if (_cloudPass is { ShadowResolution: > 0 } pass)
            info = new DescriptorImageInfo(pass.ShadowSampler, pass.ShadowView, ImageLayout.General);
    }

    partial void RecordCloudShadow(bool draw)
    {
        if (draw) CloudPass.RecordShadow(_commandBuffer);
    }
    partial void CheckCloudsIgnored(ref bool ignored) => ignored = VolumetricClouds is not null && _cloudPass is not { HasNoise: true };
    partial void RecordCloudMarch() => CloudPass.RecordMarch(_commandBuffer);
    partial void RecordCloudComposite() => CloudPass.RecordComposite(_commandBuffer);
    partial void DestroyCloudTargets()
    {
        _cloudPass?.DestroyTargets();
        _cloudDistanceView = default;
    }
    partial void DestroyCloudPipelines() => _cloudPass?.DestroyPipelines();
    partial void DestroyClouds() => _cloudPass?.DestroyAll();
    partial void FillCloudShadowUniforms(Vector3 worldEye, ref Vector4 cloudShadowMap, ref ViewportRainCloud rainCloud, ref float rainCellBase)
    {
        if (VolumetricClouds is { } cloudSettings && !_loadingFrame && _cloudPass is { HasNoise: true })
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
        CloudPass.SetNoise(noise);
    }

    /// <inheritdoc/>
    public void SetVolumetricCloudLights(ReadOnlySpan<VolumetricCloudLight> lights)
    {
        if (!lights.IsEmpty || _cloudPass is not null)
            CloudPass.SetLights(lights);
    }

    /// <inheritdoc/>
    public void SetVolumetricCloudEffectors(ReadOnlySpan<VolumetricCloudEffector> effectors)
    {
        if (!effectors.IsEmpty || _cloudPass is not null)
            CloudPass.SetEffectors(effectors);
    }

    partial void PrepareVolumetricClouds(int slot, Vector3 eye, Vector3 worldEye, float modelScale, Vector4 projection, ref bool active)
    {
        _cloudPass?.ReleaseUpload(slot);
        _computePost.CloudDistanceActive = false;
        if (VolumetricClouds is not { } settings || _loadingFrame || _cloudPass is not { HasNoise: true })
        {
            _cloudPass?.ResetHistory();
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
            // All frame slots share the scene descriptors updated below.
            WaitAllInFlightFences("first cloud shadow");
            _cloudPass.CreateShadowTarget();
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
