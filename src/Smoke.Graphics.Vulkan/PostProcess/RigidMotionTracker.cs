using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.Graphics.Vulkan;

/// <summary>One record per changed rigid slot, independent of draw order and visibility sorting.</summary>
internal sealed class RigidMotionTracker
{
    internal const int Capacity = 255;
    internal const uint SurfaceMask = 0x00ffffff;
    private readonly (ViewportMeshInstance[] Owner, int Index, ViewportMeshInstance Previous)[] _slots = new (ViewportMeshInstance[], int, ViewportMeshInstance)[Capacity];
    private readonly Matrix4x4[] _transforms = new Matrix4x4[Capacity];
    private int _count;

    // Surface levels occupy six nibbles. The renderer owns the remaining byte until submission.
    public void Track(ViewportMeshInstance[] owner, int index, in ViewportMeshInstance previous)
    {
        ref var pose = ref owner[index];
        var id = previous.SurfaceStains >> 24;
        if (id == 0)
        {
            if (_count == Capacity ||
                (previous.Visible == pose.Visible && (previous.Opacity > 0) == (pose.Opacity > 0) && pose.Position == previous.Position &&
                 pose.Orientation == previous.Orientation && pose.Scale == previous.Scale))
                return;
            _slots[_count++] = (owner, index, previous);
            id = (uint)_count;
        }
        pose = pose with { SurfaceStains = pose.SurfaceStains | (id << 24) };
        if (previous.Visible != pose.Visible || previous.Opacity <= 0 || pose.Opacity <= 0)
            _slots[id - 1].Previous = default;
        ref readonly var start = ref _slots[id - 1].Previous;
        // Row vectors: current world -> local -> previous world. Zero w signals a cut.
        _transforms[id - 1] = !start.Visible || start.Opacity <= 0 || !pose.Visible ||
            Vector3.DistanceSquared(start.Position, pose.Position) > 16f ? default :
            Matrix4x4.CreateTranslation(-pose.Position) *
            Matrix4x4.CreateFromQuaternion(Quaternion.Conjugate(pose.Orientation)) *
            Matrix4x4.CreateScale(start.Scale / pose.Scale) *
            Matrix4x4.CreateFromQuaternion(start.Orientation) *
            Matrix4x4.CreateTranslation(start.Position);
    }

    public ReadOnlySpan<Matrix4x4> Transforms => _transforms.AsSpan(0, _count);

    public void EndFrame()
    {
        for (int i = 0; i < _count; i++)
        {
            var (owner, index, _) = _slots[i];
            ref var pose = ref owner[index];
            pose = pose with { SurfaceStains = pose.SurfaceStains & SurfaceMask };
            _slots[i] = default;
        }
        _count = 0;
    }
}
