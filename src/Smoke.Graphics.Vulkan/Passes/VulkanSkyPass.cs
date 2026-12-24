using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Self-contained fullscreen sky dome pass owning its graphics pipeline and push-constant recording.
/// </summary>
internal sealed unsafe class VulkanSkyPass(IVulkanPassHost host)
{
    private Pipeline _pipeline;

    public bool IsPipelineCreated => _pipeline.Handle != 0;

    // Matches the push constants in sky.vert. The pipeline shares the viewport's larger push constant range.
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct SkyConstants
    {
        public Vector4 Eye;
        public Vector4 Projection;
        public Vector4 HorizonColor;
        public Vector4 ZenithColor;
        public Vector4 LightDirection;
        public Vector4 LightColor;
        // xy: camera position in world metres (XZ), zw: cloud drift in metres, so the clouds drawn match the cloud shadows.
        public Vector4 Cloud;
        // xy: rain cell center in world metres, zw: ground footprint radii.
        public Vector4 RainRegion;
    }

    public void CreatePipeline(GraphicsPipelineCreateInfo basePipelineInfo, Format colorFormat, Format depthFormat, byte* entryPoint)
    {
        var vk = host.Vk;
        var device = host.Device;
        var vertex = host.CreateShaderModule("Smoke.Graphics.Vulkan.Shaders.sky.vert.spv");
        ShaderModule fragment = default;
        try
        {
            fragment = host.CreateShaderModule("Smoke.Graphics.Vulkan.Shaders.sky.frag.spv");
            var stages = stackalloc PipelineShaderStageCreateInfo[2];
            stages[0] = new()
            {
                SType = StructureType.PipelineShaderStageCreateInfo,
                Stage = ShaderStageFlags.VertexBit,
                Module = vertex,
                PName = entryPoint
            };
            stages[1] = new()
            {
                SType = StructureType.PipelineShaderStageCreateInfo,
                Stage = ShaderStageFlags.FragmentBit,
                Module = fragment,
                PName = entryPoint
            };
            var vertexInput = new PipelineVertexInputStateCreateInfo
            {
                SType = StructureType.PipelineVertexInputStateCreateInfo
            };
            var depth = new PipelineDepthStencilStateCreateInfo
            {
                SType = StructureType.PipelineDepthStencilStateCreateInfo,
                DepthTestEnable = true,
                DepthCompareOp = CompareOp.Equal
            };
            var renderingInfo = new PipelineRenderingCreateInfo
            {
                SType = StructureType.PipelineRenderingCreateInfo,
                ColorAttachmentCount = 1,
                PColorAttachmentFormats = &colorFormat,
                DepthAttachmentFormat = depthFormat,
                StencilAttachmentFormat = VulkanDynamicRendering.GetStencilFormat(depthFormat)
            };
            basePipelineInfo.PNext = &renderingInfo;
            basePipelineInfo.RenderPass = default;
            basePipelineInfo.Subpass = 0;
            basePipelineInfo.PStages = stages;
            basePipelineInfo.PVertexInputState = &vertexInput;
            basePipelineInfo.PDepthStencilState = &depth;
            VulkanResult.EnsureSuccess(
                vk.CreateGraphicsPipelines(device, host.PipelineCache, 1, &basePipelineInfo, null, out _pipeline),
                "vkCreateGraphicsPipelines(sky)");
        }
        finally
        {
            vk.DestroyShaderModule(device, vertex, null);
            if (fragment.Handle != 0)
                vk.DestroyShaderModule(device, fragment, null);
        }
    }

    public void Record(
        in ViewportAtmosphere atmosphere,
        DirectionalLight light,
        Vector3 eye,
        Vector3 worldEye,
        Vector2 cloudDrift,
        Vector4 projection,
        float atmosphereTime,
        ViewportRainCloud rain)
    {
        var vk = host.Vk;
        var commandBuffer = host.CommandBuffer;
        var pipelineLayout = host.ScenePipelineLayout;
        var constants = new SkyConstants
        {
            Eye = new Vector4(eye, rain.IsActive ? rain.Intensity : 0f),
            Projection = new Vector4(projection.X, projection.Y, rain.BaseAltitude - worldEye.Y, rain.HazeLuminance),
            HorizonColor = new Vector4(atmosphere.HorizonColor, atmosphereTime),
            ZenithColor = new Vector4(atmosphere.ZenithColor, rain.IsActive ? MathF.Min(0.55f, atmosphere.CloudCoverage) : atmosphere.CloudCoverage),
            LightDirection = new Vector4(light.DirectionToLight, atmosphere.SunGlowIntensity),
            LightColor = new Vector4(light.Color * light.Intensity, atmosphere.ToneMappingEnabled ? atmosphere.Exposure : 0f),
            Cloud = new Vector4(worldEye.X, worldEye.Z, cloudDrift.X, cloudDrift.Y),
            RainRegion = new Vector4(rain.Center.X, rain.Center.Y, rain.Radii.X, rain.Radii.Y)
        };

        vk.CmdBindPipeline(commandBuffer, PipelineBindPoint.Graphics, _pipeline);
        // The sky pipeline shares the viewport's dynamic cull mode. Without resetting it, the fullscreen triangle inherits
        // the last mesh material's mode and a single-sided material culls the whole sky, leaving the clear color.
        vk.CmdSetCullMode(commandBuffer, CullModeFlags.None);
        vk.CmdPushConstants(
            commandBuffer,
            pipelineLayout,
            ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit,
            0,
            (uint)sizeof(SkyConstants),
            &constants);
        vk.CmdDraw(commandBuffer, 3, 1, 0, 0);
    }

    public void DestroyPipeline()
    {
        if (_pipeline.Handle != 0)
        {
            host.Vk.DestroyPipeline(host.Device, _pipeline, null);
            _pipeline = default;
        }
    }
}
