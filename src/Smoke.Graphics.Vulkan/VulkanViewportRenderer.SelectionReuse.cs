using Smoke.Graphics.Abstractions;
using Smoke.Mathematics;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Smoke.Graphics.Vulkan;

public sealed unsafe partial class VulkanViewportRenderer
{
    private long _reusedBatchSelections;

    /// <summary>How many color and cascade selections of rigid batches were kept from an earlier frame.</summary>
    internal long ReusedBatchSelections => _reusedBatchSelections;

    /// <summary>Everything besides the poses of a batch that decides its color selection and its shadow candidates.</summary>
    private readonly record struct SelectionInputs(
        Matrix4x4 WorldToClip,
        Vector3 Eye,
        bool FrustumCulled,
        bool ShadowCandidates,
        bool FrontToBack,
        MeshDistanceRange? GrassCardCullRange,
        InstanceOpacityContext Opacity);

    /// <summary>
    /// Tells whether the selections in the buffers of a <see cref="MeshBatch"/> still hold. A batch whose poses, camera and
    /// light volumes did not change since the last frame keeps them instead of testing and sorting every pose again.
    /// </summary>
    private sealed class SelectionReuse
    {
        private SelectionInputs _inputs;
        private bool _valid;
        private CascadeVolumes _volumes;
        private CascadeCounts _casterCounts;
        private uint _validCascades;

        public int Candidates;
        public float NearestDistanceSquared;

        /// <summary>Call after any pose, its bounds or the size of the batch changes.</summary>
        public void Invalidate() => _valid = false;

        /// <summary>Returns false when the caller must select again. The stored inputs then describe that new selection.</summary>
        public bool TryReuse(in SelectionInputs inputs, bool canReuse)
        {
            if (_valid && canReuse && _inputs == inputs)
                return true;
            _inputs = inputs;
            _valid = canReuse;
            // The cascades choose among the shadow candidates of this selection.
            _validCascades = 0u;
            return false;
        }

        public bool TryReuseCasters(int cascade, in ViewFrustum volume, out int count)
        {
            count = _casterCounts[cascade];
            return (_validCascades & (1u << cascade)) != 0u && _volumes[cascade] == volume;
        }

        public void StoreCasters(int cascade, in ViewFrustum volume, int count)
        {
            _volumes[cascade] = volume;
            _casterCounts[cascade] = count;
            _validCascades |= 1u << cascade;
        }

        [InlineArray(MaxShadowCascades)]
        private struct CascadeVolumes
        {
            private ViewFrustum _first;
        }

        [InlineArray(MaxShadowCascades)]
        private struct CascadeCounts
        {
            private int _first;
        }
    }
}