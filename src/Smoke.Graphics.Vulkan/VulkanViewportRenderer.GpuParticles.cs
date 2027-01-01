using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;

namespace Smoke.Graphics.Vulkan;

public sealed unsafe partial class VulkanViewportRenderer
{
    private VulkanGpuParticlePass? _gpuParticlePass;


    partial void CheckGpuParticlesActive(ref bool active, ref bool needsOpaqueDepth)
    {
        active = _gpuParticlePass?.IsActive == true;
        needsOpaqueDepth = _gpuParticlePass?.NeedsOpaqueDepth == true;
    }

    partial void DestroyGpuParticlePipelines() => _gpuParticlePass?.DestroyPipelines();

    partial void DestroyGpuParticles() => _gpuParticlePass?.Destroy();

    partial void PrepareAndRecordGpuParticleSimulation(int frameSlot)
    {
        _gpuParticlePass!.Prepare(_hdrFormat, _depthFormat, _msaaSamples, _shadowSetLayout, (uint)sizeof(SceneConstants));
        _gpuParticlePass.RecordSimulation(_commandBuffer, frameSlot);
    }

    partial void RecordGpuParticlesPass(int frameSlot, in SceneConstants constants, ref int drawCount)
    {
        _gpuParticlePass!.BindGraphics(_commandBuffer);
        var layout = _gpuParticlePass.GraphicsLayout;
        var particleSet = _gpuParticlePass.GetGraphicsDescriptorSet(frameSlot);
        var scene = _shadowSet;
        _vk!.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Graphics, layout, 0, 1, &particleSet, 0, null);
        _vk.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Graphics, layout, 1, 1, &scene, 0, null);
        var push = constants;
        _vk.CmdPushConstants(_commandBuffer, layout, ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit, 0,
            (uint)sizeof(SceneConstants), &push);
        _gpuParticlePass.RecordDraw(_commandBuffer);
        _vk.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Graphics, _pipelineLayout, 1, 1, &scene, 0, null);
        drawCount++;
    }

    public bool SetGpuParticleSystem(GpuParticleSystemDescription? description)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        description?.Validate();
        if (_gpuParticlePass is { } previous)
        {
            // Submitted frames may still draw the old system, so a new pass takes over.
            _gpuParticlePass = null;
            RetirePass(previous);
        }
        if (description is not null)
        {
            _gpuParticlePass = new VulkanGpuParticlePass(this, MaxFramesInFlight);
            _gpuParticlePass.SetSystem(description);
        }
        return true;
    }

    public void EmitGpuParticleBurst(in GpuParticleBurst burst)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _gpuParticlePass?.QueueBurst(in burst);
    }

    public void StepGpuParticles(float deltaSeconds)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _gpuParticlePass?.AccumulateStep(deltaSeconds);
    }
}
