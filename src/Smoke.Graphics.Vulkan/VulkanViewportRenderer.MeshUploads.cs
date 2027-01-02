using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;

namespace Smoke.Graphics.Vulkan;

public sealed unsafe partial class VulkanViewportRenderer : IMeshUploadBatch
{
    // Keep one submission in flight while the CPU prepares the next group on the renderer thread.
    // Each group owns its staging buffers until its fence signals. Direct writes bypass this path.
    private sealed class MeshUploadGroup
    {
        public readonly CommandBuffer[] Commands = new CommandBuffer[8];
        public readonly List<GpuBuffer> Staging = new(48);
        public int Count;
        public ulong Bytes;
    }

    private MeshUploadGroup _recordingUploads = new();
    private MeshUploadGroup _submittedUploads = new();
    private Fence _meshGroupFence;
    private ulong _stagingInFlight;
    // No frame fence covers these uploads yet.
    private bool _uploadedSinceLastFrame;
    private bool _groupUploads;

    void IMeshUploadBatch.BeginMeshUploads()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_groupUploads)
            throw new InvalidOperationException("Mesh upload groups cannot nest.");
        _groupUploads = true;
    }

    void IMeshUploadBatch.EndMeshUploads()
    {
        if (!_groupUploads)
            throw new InvalidOperationException("No active mesh upload group.");
        _groupUploads = false;
        try
        {
            SubmitRecordedUploads();
            CompleteSubmittedUploads();
        }
        finally
        {
            ReleaseMeshUploadGroup(_recordingUploads);
            TrimStagingPool(0UL);
        }
    }

    private const ulong StagingTarget = 16UL * 1024 * 1024;

    // Check before allocating. A mesh larger than the target runs alone.
    private void ReserveMeshStaging(ulong bytes)
    {
        var group = _recordingUploads;
        if (group.Count == group.Commands.Length || group.Bytes + bytes > StagingTarget)
            SubmitRecordedUploads();
        if (_submittedUploads.Bytes + _recordingUploads.Bytes + bytes > StagingTarget)
            CompleteSubmittedUploads();
    }

    private void QueueMeshUpload(CommandBuffer command, List<GpuBuffer> staging)
    {
        ulong bytes = 0;
        foreach (var buffer in staging)
            bytes += buffer.AllocatedBytes;
        // Include actual Vulkan alignment padding once requirements are known.
        ReserveMeshStaging(bytes);
        var group = _recordingUploads;
#if SMOKE_UPLOAD_DIAGNOSTICS
        if (_measureUploads)
            _peakStaging = Math.Max(_peakStaging, _submittedUploads.Bytes + group.Bytes + bytes);
#endif
        group.Staging.AddRange(staging);
        group.Bytes += bytes;
        group.Commands[group.Count++] = command;
    }

    private void SubmitRecordedUploads()
    {
        if (_recordingUploads.Count == 0)
            return;
        CompleteSubmittedUploads();
        fixed (CommandBuffer* commands = _recordingUploads.Commands)
            SubmitMeshUploads(commands, (uint)_recordingUploads.Count, ref _meshGroupFence);
        (_submittedUploads, _recordingUploads) = (_recordingUploads, _submittedUploads);
    }

    private void CompleteSubmittedUploads()
    {
        if (_submittedUploads.Count == 0)
            return;
        WaitForMeshUploads(ref _meshGroupFence);
        ReleaseMeshUploadGroup(_submittedUploads);
    }

    private void ReleaseMeshUploadGroup(MeshUploadGroup group)
    {
        if (group.Count == 0 && group.Staging.Count == 0)
            return;
        if (group.Count > 0)
        {
            fixed (CommandBuffer* commands = group.Commands)
                _vk!.FreeCommandBuffers(_device, _commandPool, (uint)group.Count, commands);
        }
        ReturnOrDestroyStagingBuffers(group.Staging);
        group.Staging.Clear();
        group.Count = 0;
        group.Bytes = 0;
    }

    private void ReturnOrDestroyStagingBuffers(List<GpuBuffer> staging)
    {
        for (var i = 0; i < staging.Count; i++)
        {
            var buffer = staging[i];
            var usable = buffer.RequestedBytes > 0 ? buffer.RequestedBytes : buffer.AllocatedBytes;
            if (!_groupUploads || !_stagingPool.TryReturn(in buffer, usable))
                DestroyBuffer(buffer);
        }
    }

    private void TrimStagingPool(ulong targetBytes)
    {
        _stagingEvictScratch.Clear();
        _stagingPool.TrimToBudget(targetBytes, _stagingEvictScratch);
        for (var i = 0; i < _stagingEvictScratch.Count; i++)
            DestroyBuffer(_stagingEvictScratch[i]);
        _stagingEvictScratch.Clear();
        _memoryBlocks?.TrimEmptyBlocks();
    }

    private void DrainStagingPool()
    {
        _stagingEvictScratch.Clear();
        _stagingPool.DrainAll(_stagingEvictScratch);
        for (var i = 0; i < _stagingEvictScratch.Count; i++)
            DestroyBuffer(_stagingEvictScratch[i]);
        _stagingEvictScratch.Clear();
    }

    /// <summary>
    /// Submits an upload outside a group without stopping the frame for it. Commands run in submission order and the upload ends with
    /// barriers, so the next frame already reads the finished mesh. The staging memory lives until that frame has completed.
    /// </summary>
    /// <returns>False when too much staging memory is in flight. The caller then waits, as many uploads can come before one frame.</returns>
    private bool TrySubmitWithoutWaiting(CommandBuffer command, List<GpuBuffer> staging)
    {
        ulong bytes = 0;
        foreach (var buffer in staging)
            bytes += buffer.AllocatedBytes;
        if (_stagingInFlight != 0 && _stagingInFlight + bytes > StagingTarget)
            return false;
        SubmitMeshUploads(&command, 1, default(Fence));
        _uploadedSinceLastFrame = true;
        _stagingInFlight += bytes;
        RetireAfterFramesInFlight(new SubmittedUpload(this, command, staging, bytes));
        return true;
    }

    private sealed class SubmittedUpload(VulkanViewportRenderer renderer, CommandBuffer command, List<GpuBuffer> staging, ulong bytes) : IDisposable
    {
        public void Dispose()
        {
            var commands = command;
            renderer._vk!.FreeCommandBuffers(renderer._device, renderer._commandPool, 1, &commands);
            renderer.ReturnOrDestroyStagingBuffers(staging);
            renderer._stagingInFlight -= bytes;
        }
    }

    private void WaitForUploadsSinceLastFrame()
    {
        if (!_uploadedSinceLastFrame)
            return;
        EnsureSuccess(_vk!.QueueWaitIdle(_graphicsQueue), "vkQueueWaitIdle(scene upload)");
        _uploadedSinceLastFrame = false;
    }

    private void SubmitMeshUploads(CommandBuffer* commands, uint count, ref Fence fence)
    {
        if (fence.Handle == 0)
        {
            var info = new FenceCreateInfo { SType = StructureType.FenceCreateInfo };
            EnsureSuccess(_vk!.CreateFence(_device, &info, null, out fence), "vkCreateFence(scene upload)");
        }
        EnsureSuccess(_vk!.ResetFences(_device, 1, ref fence), "vkResetFences(scene upload)");
        SubmitMeshUploads(commands, count, fence);
    }

    private void SubmitMeshUploads(CommandBuffer* commands, uint count, Fence fence)
    {
#if SMOKE_UPLOAD_DIAGNOSTICS
        var start = StartUploadMeasurement();
#endif
        var submit = new SubmitInfo
        {
            SType = StructureType.SubmitInfo,
            CommandBufferCount = count,
            PCommandBuffers = commands
        };
        EnsureSuccess(_vk!.QueueSubmit(_graphicsQueue, 1, &submit, fence), "vkQueueSubmit(scene upload)");
#if SMOKE_UPLOAD_DIAGNOSTICS
        if (_measureUploads)
        {
            _uploadCommands += (int)count;
            _uploadSubmissions++;
            FinishUploadMeasurement(start, ref _submitTime);
        }
#endif
    }

    private void WaitForMeshUploads(ref Fence fence)
    {
#if SMOKE_UPLOAD_DIAGNOSTICS
        var start = StartUploadMeasurement();
#endif
        EnsureSuccess(_vk!.WaitForFences(_device, 1, ref fence, true, ulong.MaxValue), "vkWaitForFences(scene upload)");
#if SMOKE_UPLOAD_DIAGNOSTICS
        if (_measureUploads)
        {
            _uploadWaits++;
            FinishUploadMeasurement(start, ref _waitTime);
        }
#endif
    }
}
