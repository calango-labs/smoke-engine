using Smoke.Graphics.Abstractions;
using Smoke.Physics;
using System.Numerics;

namespace Smoke.Vehicles;

public readonly record struct VehiclePartVisual(
    VehiclePart Part, MeshBatchHandle Attached, MeshBatchHandle Shattered, Vector3 Pivot, Vector3 ColliderSize,
    MeshBatchHandle Emissive = default);

/// <summary>Updates modular meshes from the damage state and reuses pre-created bodies for physical fragments.</summary>
public sealed class VehiclePartPresentation : IDisposable
{
    private static readonly ViewportMeshInstance Hidden = new(Vector3.Zero, Quaternion.Identity, Vector3.One) { Visible = false };
    private readonly IViewportRenderer _renderer;
    private readonly Entry[] _entries;
    private readonly PooledDebrisController? _debris;

    public VehiclePartPresentation(IViewportRenderer renderer, PhysicsWorld world, ReadOnlySpan<VehiclePartVisual> visuals)
    {
        _renderer = renderer;
        _entries = new Entry[visuals.Length];
        Span<Vector3> sizes = stackalloc Vector3[visuals.Length];
        var count = 0;
        for (var i = 0; i < visuals.Length; i++)
        {
            var visual = visuals[i];
            _entries[i] = new Entry
            {
                Visual = visual,
                Slot = visual.ColliderSize == Vector3.Zero ? -1 : count,
                AttachedPose = Hidden,
                ShatteredPose = Hidden,
                EmissivePose = Hidden
            };
            if (visual.ColliderSize != Vector3.Zero)
                sizes[count++] = visual.ColliderSize;
        }
        if (count != 0)
            _debris = new PooledDebrisController(world, sizes[..count], mass: 8f);
    }

    public void Bind(ref VehicleDamageState state)
    {
        for (var i = 0; i < _entries.Length; i++)
            state.Parts[(int)_entries[i].Visual.Part].VisualNode = i;
    }

    public void ApplyImpact(in VehicleImpactEvent impact, in VehicleState chassis)
    {
        if (_debris is null || impact.Outcome.NewlyDetachedParts == 0)
            return;
        foreach (ref readonly var entry in _entries.AsSpan())
            VehiclePartDebris.TryLaunch(_debris, entry.Slot, entry.Visual.Part, entry.Visual.Pivot, in impact, in chassis);
    }

    /// <summary>Advances debris and retires pieces as their chunk leaves the physical simulation.</summary>
    public void Step(float dt) => _debris?.Step(dt);

    public void RetireOutside<T>(T context, Func<T, Vector3, bool> isResident)
    {
        if (_debris is null)
            return;
        foreach (ref readonly var entry in _entries.AsSpan())
        {
            if (entry.Slot >= 0 && _debris.GetPose(entry.Slot) is { } fragment && !isResident(context, fragment.Position))
                _debris.Retire(entry.Slot);
        }
    }

    public void Submit(in VehicleDamageState state, Vector3 position, Quaternion orientation,
        byte latticeSlot = 0, uint surfaceDust = 0, uint surfaceStains = 0, MeshDent dent = default,
        bool leftHeadlampLit = false, bool rightHeadlampLit = false)
    {
        foreach (ref var entry in _entries.AsSpan())
        {
            var visual = entry.Visual;
            ref readonly var part = ref state.Parts[(int)visual.Part];
            var attached = Hidden;
            var shattered = Hidden;
            var emissive = Hidden;
            if (part.Status == VehiclePartStatus.DetachedOrShattered)
            {
                if (entry.Slot >= 0 && _debris?.GetPose(entry.Slot) is { } fragment)
                {
                    var fadeScale = _debris.GetFadeScale(entry.Slot);
                    attached = PoseAtPivot(fragment.Position, fragment.Orientation, visual.Pivot) with
                    {
                        Scale = new Vector3(fadeScale),
                        DeformationLatticeSlot = 0,
                        Dent = default
                    };
                }
                else if (visual.Shattered.IsValid)
                    shattered = new(position, orientation, Vector3.One)
                    {
                        CastsShadow = false,
                        DeformationLatticeSlot = latticeSlot,
                        Dent = dent
                    };
            }
            else
            {
                attached = new(position, orientation, Vector3.One);
                if (part.Status == VehiclePartStatus.LooseBent && visual.Part != VehiclePart.Windshield)
                {
                    var damage01 = Math.Clamp((0.55f - part.Integrity01) / 0.55f, 0f, 1f);
                    ref readonly var zone = ref state.Zones[(int)part.Zone];
                    var hitX = Math.Clamp(zone.DentPoint.X, -1f, 1f);
                    var sideSign = zone.DentPoint.X >= 0f ? 1f : -1f;
                    if (visual.Part == VehiclePart.Hood)
                    {
                        var rearHinge = visual.Pivot + new Vector3(0f, 0f, 0.50f);
                        var pitch = 0.05f + 0.16f * damage01;
                        var twist = hitX * 0.07f * damage01;
                        var pop = Quaternion.CreateFromYawPitchRoll(0f, pitch, twist);
                        attached = PoseAtPivot(position + Vector3.Transform(rearHinge, orientation),
                            Quaternion.Normalize(orientation * pop), rearHinge);
                    }
                    else if (visual.Part is VehiclePart.FrontBumper or VehiclePart.RearBumper)
                    {
                        var roll = sideSign * (0.04f + 0.13f * damage01);
                        var pitch = (0.02f + 0.07f * damage01) * (visual.Part == VehiclePart.FrontBumper ? 1f : -1f);
                        var yaw = sideSign * 0.04f * damage01;
                        var droop = Quaternion.CreateFromYawPitchRoll(yaw, pitch, roll);
                        var sag = new Vector3(0f, -(0.01f + 0.04f * damage01), 0f);
                        attached = PoseAtPivot(position + Vector3.Transform(visual.Pivot + sag, orientation),
                            Quaternion.Normalize(orientation * droop), visual.Pivot);
                    }
                    else if (visual.Part is VehiclePart.LeftMirror or VehiclePart.RightMirror)
                    {
                        var mountSign = visual.Pivot.X < 0f ? -1f : 1f;
                        var mount = visual.Pivot + new Vector3(-mountSign * 0.12f, -0.05f, 0f);
                        var droop = Quaternion.CreateFromYawPitchRoll(0f, 0.03f + 0.08f * damage01,
                            mountSign * (0.03f + 0.09f * damage01));
                        attached = PoseAtPivot(position + Vector3.Transform(mount, orientation),
                            Quaternion.Normalize(orientation * droop), mount);
                    }
                    else
                    {
                        var bend = Quaternion.CreateFromAxisAngle(Vector3.UnitZ,
                            (visual.Pivot.X < 0f ? -1f : 1f) * (0.04f + 0.12f * damage01));
                        attached = PoseAtPivot(position + Vector3.Transform(visual.Pivot, orientation),
                            Quaternion.Normalize(orientation * bend), visual.Pivot);
                    }
                }
                attached = attached with
                {
                    DeformationLatticeSlot = latticeSlot,
                    Dent = dent
                };
                if (visual.Part == VehiclePart.Windshield)
                {
                    var dirt = Math.Clamp(state.WindshieldBloodDebris01 + (1f - part.Integrity01) * .17f, 0f, 1f);
                    attached = attached with
                    {
                        CastsShadow = false,
                        Tint = Vector3.Lerp(Vector3.One, new Vector3(.48f, .20f, .14f), dirt)
                    };
                }
                else
                {
                    attached = attached with
                    {
                        SurfaceDust = surfaceDust,
                        SurfaceStains = surfaceStains
                    };
                    if (visual.Emissive.IsValid &&
                        ((visual.Part == VehiclePart.LeftHeadlight && leftHeadlampLit) ||
                         (visual.Part == VehiclePart.RightHeadlight && rightHeadlampLit)))
                    {
                        emissive = attached with
                        {
                            CastsShadow = false,
                            Tint = Vector3.One,
                            SurfaceDust = 0,
                            SurfaceStains = 0
                        };
                    }
                }
            }
            Submit(visual.Attached, attached, ref entry.AttachedPose);
            Submit(visual.Shattered, shattered, ref entry.ShatteredPose);
            Submit(visual.Emissive, emissive, ref entry.EmissivePose);
        }
    }

    private static ViewportMeshInstance PoseAtPivot(Vector3 position, Quaternion orientation, Vector3 pivot) =>
        new(position - Vector3.Transform(pivot, orientation), orientation, Vector3.One);

    private void Submit(MeshBatchHandle batch, in ViewportMeshInstance next, ref ViewportMeshInstance previous)
    {
        if (!batch.IsValid || next == previous)
            return;
        _renderer.SetMeshBatchInstance(batch, 0, next);
        previous = next;
    }

    public void Reset() => _debris?.Reset();

    public void Dispose()
    {
        _debris?.Dispose();
        foreach (ref readonly var entry in _entries.AsSpan())
        {
            if (entry.Visual.Attached.IsValid)
                _renderer.RemoveMeshBatch(entry.Visual.Attached);
            if (entry.Visual.Shattered.IsValid)
                _renderer.RemoveMeshBatch(entry.Visual.Shattered);
            if (entry.Visual.Emissive.IsValid)
                _renderer.RemoveMeshBatch(entry.Visual.Emissive);
        }
    }

    private struct Entry
    {
        public VehiclePartVisual Visual;
        public int Slot;
        public ViewportMeshInstance AttachedPose;
        public ViewportMeshInstance ShatteredPose;
        public ViewportMeshInstance EmissivePose;
    }
}
