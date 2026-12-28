using Silk.NET.Vulkan;
using Smoke.Graphics.Abstractions;
using System.Runtime.InteropServices;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Optional bind-space morph target state for a mesh or skinned batch. Allocated only when a mesh supplies
/// <see cref="MeshData.MorphTargets"/>; GPU per-frame vertex buffers are allocated lazily on the first non-zero weight.
/// </summary>
internal sealed class VulkanMorphBatchState : IDisposable
{
    private readonly VulkanViewportRenderer _owner;
    private readonly MeshVertex[] _baseVertices;
    private readonly MorphTargetSet _morphTargets;
    private readonly float[] _weights;
    private readonly ulong[] _uploadedGeneration;
    private readonly GpuBuffer[] _frameBuffers;
    private MeshVertex[]? _scratchVertices;
    private CompressedMeshVertex[]? _packedVertices;
    private ulong _generation;
    private bool _hasNonZeroWeight;
    private bool _disposed;

    public VulkanMorphBatchState(VulkanViewportRenderer owner, MeshData mesh, MorphTargetSet morphTargets, int maxFramesInFlight)
    {
        _owner = owner;
        _baseVertices = mesh.Vertices.ToArray();
        _morphTargets = morphTargets;
        _weights = new float[morphTargets.TargetCount];
        _uploadedGeneration = new ulong[maxFramesInFlight];
        _frameBuffers = new GpuBuffer[maxFramesInFlight];

        var defaults = morphTargets.DefaultWeights.Span;
        for (var i = 0; i < defaults.Length && i < _weights.Length; i++)
        {
            _weights[i] = defaults[i];
            if (MathF.Abs(defaults[i]) > 1e-6f)
                _hasNonZeroWeight = true;
        }

        if (_hasNonZeroWeight)
            _generation = 1;
    }

    public int TargetCount => _morphTargets.TargetCount;

    public bool SetWeights(ReadOnlySpan<float> weights)
    {
        if (weights.Length > _weights.Length)
            throw new ArgumentException($"Expected at most {_weights.Length} morph weights, got {weights.Length}.", nameof(weights));

        var changed = false;
        var anyNonZero = false;
        for (var i = 0; i < _weights.Length; i++)
        {
            var next = i < weights.Length ? weights[i] : 0f;
            if (!float.IsFinite(next))
                throw new ArgumentException($"Morph weight {i} must be finite.", nameof(weights));
            if (MathF.Abs(next) > 1e-6f)
                anyNonZero = true;
            if (next != _weights[i])
            {
                _weights[i] = next;
                changed = true;
            }
        }

        if (changed)
        {
            _hasNonZeroWeight = anyNonZero;
            _generation++;
        }
        return changed;
    }

    /// <summary>Updates the given frame slot's vertex buffer when dirty and returns the buffer handle to bind (or default to use the base mesh buffer).</summary>
    public Silk.NET.Vulkan.Buffer UpdateForFrame(int frameSlot)
    {
        if (_disposed)
            return default;

        if (!_hasNonZeroWeight)
        {
            _uploadedGeneration[frameSlot] = _generation;
            return default;
        }

        if (_uploadedGeneration[frameSlot] == _generation && _frameBuffers[frameSlot].Handle.Handle != 0)
            return _frameBuffers[frameSlot].Handle;

        var vertexCount = _baseVertices.Length;
        _scratchVertices ??= new MeshVertex[vertexCount];
        _packedVertices ??= new CompressedMeshVertex[vertexCount];
        _morphTargets.Evaluate(_baseVertices, _weights, _scratchVertices);
        CompressedMeshVertex.Pack(_scratchVertices, _packedVertices);

        var bytes = MemoryMarshal.AsBytes(_packedVertices.AsSpan());
        ref var frameBuffer = ref _frameBuffers[frameSlot];
        if (frameBuffer.Handle.Handle == 0)
        {
            var memory = _owner.HasMorphDirectMemory()
                ? MemoryPropertyFlags.DeviceLocalBit | MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit
                : MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit;
            _owner.CreateMorphVertexBuffer((ulong)bytes.Length, memory, ref frameBuffer);
        }
        _owner.WriteMorphVertexBuffer(in frameBuffer, bytes);
        _uploadedGeneration[frameSlot] = _generation;
        return frameBuffer.Handle;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        for (var i = 0; i < _frameBuffers.Length; i++)
        {
            _owner.DestroyMorphVertexBuffer(in _frameBuffers[i]);
            _frameBuffers[i] = default;
        }
    }
}
