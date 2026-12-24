using Silk.NET.Vulkan;

namespace Smoke.Graphics.Vulkan;

/// <summary>Elapsed GPU time for a successful present.</summary>
/// <param name="Milliseconds">From the start of the command buffer to the end of the color render pass, shadow pass included.</param>
/// <param name="ShadowMilliseconds">From the start of the command buffer to the end of the shadow pass; near zero without shadows.</param>
/// <param name="SceneMilliseconds">The scene render pass: opaque and alpha-tested geometry, sky and translucent geometry.</param>
/// <remarks>The rest of <see cref="Milliseconds"/> is post-processing (ambient occlusion, TAA, bloom, light shafts, tone mapping) and UI.</remarks>
public readonly record struct VulkanGpuFrameTiming(ulong Present, double Milliseconds, double ShadowMilliseconds, double SceneMilliseconds = 0)
{
    public double PostMilliseconds => Math.Max(0, Milliseconds - ShadowMilliseconds - SceneMilliseconds);
}

/// <summary>
/// Owns the Vulkan timestamp <see cref="QueryPool"/> and per-slot present tracking for GPU frame timing.
/// </summary>
internal sealed unsafe class VulkanGpuTimer(int maxFramesInFlight)
{
    // Start of the frame, end of the shadow pass, end of the scene pass, end of the frame, per in-flight frame slot.
    private const uint TimestampsPerFrame = 4;

    private QueryPool _pool;
    private uint _timestampValidBits;
    private double _timestampPeriodNanoseconds;
    private readonly ulong[] _pendingPresentBySlot = new ulong[maxFramesInFlight];

    public bool Enabled { get; set; }
    public bool IsSupported => _timestampValidBits != 0 && _timestampPeriodNanoseconds > 0;
    public VulkanGpuFrameTiming? LastCompletedTiming { get; private set; }

    public bool HasPendingWork
    {
        get
        {
            for (var i = 0; i < _pendingPresentBySlot.Length; i++)
            {
                if (_pendingPresentBySlot[i] != 0)
                    return true;
            }
            return false;
        }
    }

    public void Configure(uint timestampValidBits, double timestampPeriodNanoseconds)
    {
        _timestampValidBits = timestampValidBits;
        _timestampPeriodNanoseconds = timestampPeriodNanoseconds;
    }

    public void EnsurePoolCreated(Vk vk, Device device)
    {
        if (_pool.Handle != 0)
            return;

        if (_timestampValidBits == 0 || _timestampPeriodNanoseconds <= 0)
            throw new NotSupportedException("The Vulkan graphics queue does not support timestamp queries.");

        var createInfo = new QueryPoolCreateInfo
        {
            SType = StructureType.QueryPoolCreateInfo,
            QueryType = QueryType.Timestamp,
            QueryCount = TimestampsPerFrame * (uint)_pendingPresentBySlot.Length
        };
        VulkanResult.EnsureSuccess(vk.CreateQueryPool(device, &createInfo, null, out _pool), "vkCreateQueryPool(timestamps)");
    }

    public void BeginFrame(Vk vk, CommandBuffer commandBuffer, int frameSlot)
    {
        var queryBase = (uint)(frameSlot * TimestampsPerFrame);
        vk.CmdResetQueryPool(commandBuffer, _pool, queryBase, TimestampsPerFrame);
        vk.CmdWriteTimestamp(commandBuffer, PipelineStageFlags.TopOfPipeBit, _pool, queryBase);
    }

    public void MarkShadowEnd(Vk vk, CommandBuffer commandBuffer, int frameSlot)
    {
        var queryBase = (uint)(frameSlot * TimestampsPerFrame);
        vk.CmdWriteTimestamp(commandBuffer, PipelineStageFlags.BottomOfPipeBit, _pool, queryBase + 1);
    }

    public void MarkSceneEnd(Vk vk, CommandBuffer commandBuffer, int frameSlot)
    {
        var queryBase = (uint)(frameSlot * TimestampsPerFrame);
        vk.CmdWriteTimestamp(commandBuffer, PipelineStageFlags.BottomOfPipeBit, _pool, queryBase + 2);
    }

    public void MarkFrameEnd(Vk vk, CommandBuffer commandBuffer, int frameSlot)
    {
        var queryBase = (uint)(frameSlot * TimestampsPerFrame);
        vk.CmdWriteTimestamp(commandBuffer, PipelineStageFlags.BottomOfPipeBit, _pool, queryBase + 3);
    }

    public void RecordSubmittedPresent(int frameSlot, ulong presentedFrameCount) =>
        _pendingPresentBySlot[frameSlot] = presentedFrameCount;

    public void CollectSlot(Vk vk, Device device, int frameSlot)
    {
        var pendingPresent = _pendingPresentBySlot[frameSlot];
        if (pendingPresent == 0)
            return;

        var timestamps = stackalloc ulong[(int)TimestampsPerFrame];
        var firstQuery = (uint)(frameSlot * TimestampsPerFrame);
        VulkanResult.EnsureSuccess(
            vk.GetQueryPoolResults(device, _pool, firstQuery, TimestampsPerFrame,
                TimestampsPerFrame * sizeof(ulong), timestamps, sizeof(ulong), QueryResultFlags.Result64Bit),
            "vkGetQueryPoolResults(timestamps)");

        LastCompletedTiming = new VulkanGpuFrameTiming(
            pendingPresent,
            ElapsedMilliseconds(timestamps[0], timestamps[3]),
            ElapsedMilliseconds(timestamps[0], timestamps[1]),
            ElapsedMilliseconds(timestamps[1], timestamps[2]));
        _pendingPresentBySlot[frameSlot] = 0;
    }

    public void Dispose(Vk vk, Device device)
    {
        if (_pool.Handle != 0)
        {
            vk.DestroyQueryPool(device, _pool, null);
            _pool = default;
        }
    }

    private double ElapsedMilliseconds(ulong start, ulong end)
    {
        var elapsed = unchecked(end - start);
        if (_timestampValidBits < 64)
            elapsed &= (1UL << (int)_timestampValidBits) - 1;
        return elapsed * _timestampPeriodNanoseconds / 1_000_000;
    }
}
