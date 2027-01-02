using Smoke.Graphics.Abstractions;
using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.Graphics.Vulkan;

public sealed unsafe partial class VulkanViewportRenderer
{
    /// <summary>The level of detail of each instance of a skinned batch. Only batches whose mesh has levels create it.</summary>
    private sealed class SkinnedLods
    {
        // An instance returns to a finer level only when clearly larger, so it does not alternate at the limit.
        private const float FinerLevelMargin = 1.1f;

        private readonly float[] _screenSizes;
        private readonly MeshPrimitive[][] _primitives;
        private byte[] _levels;
        private int[] _scratch;
        private readonly int[] _visibleCounts;
        private readonly int[] _cascadeCounts;
        private readonly int[] _localCounts;

        public SkinnedLods(SkinnedMeshData mesh, int instanceCount)
        {
            var lods = mesh.Lods.Span;
            _screenSizes = new float[lods.Length];
            _primitives = new MeshPrimitive[lods.Length][];
            var firstIndex = (uint)mesh.Mesh.Indices.Length;
            for (var i = 0; i < lods.Length; i++)
            {
                _screenSizes[i] = lods[i].ScreenSize;
                _primitives[i] = lods[i].Primitives.ToArray();
                foreach (ref var primitive in _primitives[i].AsSpan())
                    primitive = primitive with { FirstIndex = primitive.FirstIndex + firstIndex };
                firstIndex += (uint)lods[i].Indices.Length;
            }
            _levels = new byte[instanceCount];
            _scratch = new int[instanceCount];
            _visibleCounts = new int[LevelCount];
            _cascadeCounts = new int[LevelCount * MaxShadowCascades];
            _localCounts = new int[LevelCount * LocalShadowAtlasLayout.MaxShadowLights];
        }

        /// <summary>Follows the instance count of the batch. Instances that stay keep their level.</summary>
        public void Resize(int instanceCount)
        {
            Array.Resize(ref _levels, instanceCount);
            _scratch = new int[instanceCount];
        }

        public int LevelCount => _screenSizes.Length + 1;
        public ReadOnlySpan<MeshPrimitive> GetPrimitives(int level) => _primitives[level - 1];
        public Span<int> VisibleCounts => _visibleCounts;
        public Span<int> GetCascadeCounts(int cascade) => _cascadeCounts.AsSpan(cascade * LevelCount, LevelCount);
        public Span<int> GetLocalCounts(int slot) => _localCounts.AsSpan(slot * LevelCount, LevelCount);

        /// <summary>The indices of the full mesh followed by those of each level, as the primitives expect them.</summary>
        public static uint[] JoinIndices(SkinnedMeshData mesh)
        {
            var joined = new List<uint>();
            joined.AddRange(mesh.Mesh.Indices.Span);
            foreach (var lod in mesh.Lods.Span)
                joined.AddRange(lod.Indices.Span);
            return [.. joined];
        }

        /// <summary>Chooses the level of every instance, also of those that only cast a shadow into view.</summary>
        public void Update(ReadOnlySpan<ViewFrustum.TransformedBox> bounds, Vector3 eye, float focalLength)
        {
            for (var i = 0; i < _levels.Length; i++)
            {
                bounds[i].GetAxisAlignedBounds(out var center, out var extent);
                var size = ScreenSizeVisibility.ComputeProjectedPixelDiameter(center, extent.Length(), eye, focalLength, 1f);
                int level = _levels[i];
                while (level < _screenSizes.Length && size < _screenSizes[level])
                    level++;
                while (level > 0 && size > _screenSizes[level - 1] * FinerLevelMargin)
                    level--;
                _levels[i] = (byte)level;
            }
        }

        /// <summary>Groups selected instances by level, keeping their order inside each one, and counts them.</summary>
        public void Group(Span<int> selection, Span<int> counts)
        {
            counts.Clear();
            foreach (var index in selection)
                counts[_levels[index]]++;
            if (selection.IsEmpty || counts[_levels[selection[0]]] == selection.Length)
                return;
            selection.CopyTo(_scratch);
            var source = _scratch.AsSpan(0, selection.Length);
            var write = 0;
            for (var level = 0; level < counts.Length; level++)
            {
                foreach (var index in source)
                {
                    if (_levels[index] == level)
                        selection[write++] = index;
                }
            }
        }
    }
}
