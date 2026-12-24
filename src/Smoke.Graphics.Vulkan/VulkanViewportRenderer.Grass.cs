using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.Graphics.Vulkan;

public sealed unsafe partial class VulkanViewportRenderer
{
    private readonly VulkanGrassFieldPass _grassPass;

    public bool SetGrassField(GrassFieldDescription? field)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        field?.Validate();
        if (_device.Handle != 0)
            EnsureSuccess(_vk!.DeviceWaitIdle(_device), "vkDeviceWaitIdle(grass field)");
        _grassPass.SetField(field);
        return true;
    }

    public void SetGrassInteractors(ReadOnlySpan<Vector4> spheres) => _grassPass.SetInteractors(spheres);

    private void RecordGrass(int frameSlot, SceneConstants constants)
    {
        _grassPass.Bind(_commandBuffer);
        var layout = _grassPass.GraphicsLayout;
        var grassSet = _grassPass.GetGraphicsDescriptorSet(frameSlot);
        var scene = _shadowSet;
        _vk!.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Graphics, layout, 0, 1, &grassSet, 0, null);
        _vk.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Graphics, layout, 1, 1, &scene, 0, null);
        constants.BaseColor = Vector4.One;
        constants.UseVertexNormals = 1f;
        constants.ShadowCascade = 0f;
        for (var lod = 0; lod < VulkanGrassFieldPass.LodCount; lod++)
        {
            constants.InstanceScale = new Vector4(VulkanGrassFieldPass.Segments(lod), 0f, 0f, 0f);
            _vk.CmdPushConstants(_commandBuffer, layout, ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit, 0,
                (uint)sizeof(SceneConstants), &constants);
            _grassPass.RecordDraw(_commandBuffer, lod);
        }
        // Restore set 1 on the main scene pipeline layout for passes that follow (e.g. sky pass).
        _vk.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Graphics, _pipelineLayout, 1, 1, &scene, 0, null);
    }

    private int RecordGrassShadow(int frameSlot, int cascade, SceneConstants constants)
    {
        if (cascade != 0 || !_grassPass.CastsShadows)
            return 0;
        _grassPass.BindShadow(_commandBuffer);
        var layout = _grassPass.GraphicsLayout;
        var grassSet = _grassPass.GetGraphicsDescriptorSet(frameSlot);
        var scene = _shadowSet;
        _vk!.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Graphics, layout, 0, 1, &grassSet, 0, null);
        _vk.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Graphics, layout, 1, 1, &scene, 0, null);
        constants.ShadowCascade = cascade;
        constants.InstanceScale = new Vector4(VulkanGrassFieldPass.Segments(0), 0f, 0f, 0f);
        _vk.CmdPushConstants(_commandBuffer, layout, ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit, 0,
            (uint)sizeof(SceneConstants), &constants);
        _grassPass.RecordDraw(_commandBuffer, 0);
        _vk.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Graphics, _pipelineLayout, 1, 1, &scene, 0, null);
        return 1;
    }
}
