using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.Graphics.Vulkan;

public sealed unsafe partial class VulkanViewportRenderer
{
    private VulkanGrassFieldPass _grassPass = null!;

    partial void InitializeGrass() => _grassPass = new VulkanGrassFieldPass(this, MaxFramesInFlight);
    partial void CheckGrassActive(ref bool active) => active = _grassPass.IsActive;
    partial void InvalidateGrassHiZ() => _grassPass.InvalidateHiZDescriptors();
    partial void DestroyGrassPipelines() => _grassPass.DestroyPipelines();
    partial void DestroyGrass() => _grassPass.Destroy();
    partial void PrepareAndRecordGrassPlacement(int frameSlot, in Matrix4x4 worldToClip, Vector3 worldEye)
    {
        _grassPass.Prepare(_hdrFormat, _depthFormat, _msaaSamples, _shadowMap.Format, _shadowSetLayout, (uint)sizeof(SceneConstants));
        _grassPass.RecordPlacement(_commandBuffer, frameSlot, in worldToClip, worldEye, _hiZPyramid, _renderExtent);
    }

    public bool SetGrassField(GrassFieldDescription? field)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        field?.Validate();
        if (_grassPass.IsActive)
        {
            // Submitted frames may still draw the old field, so a new pass takes over.
            var previous = _grassPass;
            _grassPass = previous.CreateSuccessor();
            RetirePass(previous);
        }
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

    partial void RecordGrassPass(int frameSlot, in SceneConstants constants, ref int drawCount)
    {
        RecordGrass(frameSlot, constants);
        drawCount += VulkanGrassFieldPass.LodCount;
    }

    partial void RecordGrassShadowPass(int frameSlot, int cascade, in SceneConstants constants, ref int draws) =>
        draws += RecordGrassShadow(frameSlot, cascade, constants);
}
