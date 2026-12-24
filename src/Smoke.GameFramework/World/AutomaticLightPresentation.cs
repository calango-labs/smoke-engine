using Smoke.Extensions;
using Smoke.Graphics.Abstractions;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Smoke.World;

/// <summary>Switches the visible lamp meshes and fills the available local light slots with the nearest active fixtures.</summary>
public sealed class AutomaticLightPresentation
{
    public delegate bool Activation<T>(in T conditions, Vector3 position);

    private readonly List<Lamp> _lamps = [];

    /// <summary>Registers the initially unlit lamp. The lit mesh starts hidden.</summary>
    public void Add(LocalLight light, MeshBatchHandle unlit, MeshBatchHandle lit, int index, ViewportMeshInstance pose)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        _lamps.Add(new Lamp(light, unlit, lit, index, pose));
    }

    public int AppendActive<T>(ISceneRenderQueue renderer, Vector3 observer, Span<LocalLight> available,
        in T conditions, Activation<T> activation)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        ArgumentNullException.ThrowIfNull(activation);
        ArgumentOutOfRangeException.ThrowIfNotFinite(observer);

        var count = 0;
        foreach (ref var lamp in CollectionsMarshal.AsSpan(_lamps))
        {
            var enabled = activation(in conditions, lamp.Light.Position);
            if (enabled != lamp.Enabled)
            {
                renderer.SetMeshBatchInstance(lamp.Unlit, lamp.Index, lamp.Pose with { Visible = !enabled });
                renderer.SetMeshBatchInstance(lamp.Lit, lamp.Index, lamp.Pose with { Visible = enabled });
                lamp.Enabled = enabled;
            }

            var distance = Vector3.DistanceSquared(observer, lamp.Light.Position);
            var reach = lamp.Light.Range * 2f;
            if (!enabled || distance > reach * reach || available.IsEmpty)
                continue;

            var slot = count;
            while (slot > 0 && distance < Vector3.DistanceSquared(observer, available[slot - 1].Position))
                slot--;
            if (slot == available.Length)
                continue;
            var end = Math.Min(count, available.Length - 1);
            available[slot..end].CopyTo(available[(slot + 1)..]);
            available[slot] = lamp.Light;
            count = Math.Min(count + 1, available.Length);
        }
        return count;
    }

    private record struct Lamp(LocalLight Light, MeshBatchHandle Unlit, MeshBatchHandle Lit, int Index,
        ViewportMeshInstance Pose)
    {
        public bool Enabled { get; set; }
    }
}
