using Smoke.Extensions;
using Smoke.Graphics.Abstractions;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Smoke.Hosting;

public sealed partial class GameScene
{
    // Stays null until BeginStep runs on a drawn scene, so scenes that never interpolate keep no history.
    private SceneMotion? _motion;

    /// <summary>
    /// Marks the start of a fixed step. Changes made until <see cref="EndSteps"/> are drawn as motion across the step by
    /// <see cref="Draw(IViewportRenderer, float)"/>. Smoke.Game calls this for its own scene. Does nothing before the scene has a renderer.
    /// </summary>
    /// <remarks>The first call allocates the history. Later ones do not allocate.</remarks>
    public void BeginStep()
    {
        if (!IsAttachedToRenderer || _positions is null)
            return;
        (_motion ??= new StepMotion(this)).BeginStep();
    }

    /// <summary>Marks the end of the fixed steps of a frame. Later changes, such as a restart, are drawn at once instead of blended.</summary>
    public void EndSteps() => _motion?.EndSteps();

    /// <summary>
    /// Sends changed entities to the renderer, blended between the start and the end of the last fixed step.
    /// An entity that appeared, or whose <see cref="Entity.ResetMotion"/> was called, is drawn at its current pose. Use the renderer thread.
    /// </summary>
    /// <param name="renderer">The renderer this scene is attached to.</param>
    /// <param name="alpha">Progress from the last step to the next, from 0 to 1. 1 draws the current state.</param>
    public void Draw(IViewportRenderer renderer, float alpha)
    {
        ArgumentOutOfRangeException.ThrowIfNotInRange(alpha, 0f, 1f);
        if (_motion is not { } motion)
        {
            Draw(renderer);
            return;
        }
        if (_structureChanged)
            SubmitStructure(renderer);
        motion.Draw(renderer, alpha);
    }

    /// <summary>Only <see cref="BeginStep()"/> creates the implementation, so Native AOT drops it from games that never interpolate.</summary>
    private abstract class SceneMotion
    {
        public abstract void BeginStep();
        public abstract void EndSteps();
        /// <summary>Called when an entity is added, also in the slot of a removed one.</summary>
        public abstract void AddRoot(int root);
        /// <summary>Called after an entity changes.</summary>
        public abstract void Record(int root);
        /// <summary>Called when the scene starts using transforms, before the first one changes.</summary>
        public abstract void AddTransforms(ReadOnlySpan<EntityTransform> transforms);
        public abstract void Forget();
        public abstract void Draw(IViewportRenderer renderer, float alpha);
    }

    /// <summary>The pose of each entity when the last step began. It equals the current one except for entities the step moved.</summary>
    private sealed class StepMotion : SceneMotion
    {
        private readonly GameScene _scene;
        private Vector3[] _startPositions;
        private EntityTransform[]? _startTransforms;
        private bool[] _blending;
        private bool[] _listed;
        private int[] _moved;
        private int _movedCount;
        private bool _inStep;

        public StepMotion(GameScene scene)
        {
            int count = scene._visible.Count;
            _scene = scene;
            _startPositions = new Vector3[count];
            for (int root = 0; root < count; root++)
                _startPositions[root] = scene.GetPosition(root);
            _blending = new bool[count];
            _listed = new bool[count];
            _moved = new int[count];
            if (scene._transforms is { } transforms)
                AddTransforms(CollectionsMarshal.AsSpan(transforms));
        }

        public override void AddTransforms(ReadOnlySpan<EntityTransform> transforms)
        {
            _startTransforms = new EntityTransform[_startPositions.Length];
            transforms.CopyTo(_startTransforms);
        }

        public override void AddRoot(int root)
        {
            if (root >= _startPositions.Length)
            {
                int capacity = Math.Max(16, root * 2);
                Array.Resize(ref _startPositions, capacity);
                if (_startTransforms is not null)
                    Array.Resize(ref _startTransforms, capacity);
                Array.Resize(ref _blending, capacity);
                Array.Resize(ref _listed, capacity);
                Array.Resize(ref _moved, capacity);
            }
            Snap(root);
        }

        public override void BeginStep()
        {
            foreach (int root in _moved.AsSpan(0, _movedCount))
            {
                // The last blend stopped short of the final pose, so that one is still to be drawn.
                _scene.MarkDirty(root);
            }
            Forget();
            _inStep = true;
            if (_scene._skinnedBatches is { } skinned)
            {
                foreach (var batch in skinned)
                    batch.BeginStep();
            }
        }

        public override void EndSteps()
        {
            _inStep = false;
            if (_scene._skinnedBatches is { } skinned)
            {
                foreach (var batch in skinned)
                    batch.EndSteps();
            }
        }

        public override void Record(int root)
        {
            if (!_inStep)
            {
                Snap(root);
                return;
            }
            _blending[root] = true;
            if (_listed[root])
                return;
            _listed[root] = true;
            _moved[_movedCount++] = root;
        }

        public override void Forget()
        {
            foreach (int root in _moved.AsSpan(0, _movedCount))
            {
                Snap(root);
                _listed[root] = false;
            }
            _movedCount = 0;
        }

        public override void Draw(IViewportRenderer renderer, float alpha)
        {
            var scene = _scene;
            var dirty = scene._dirty;
            int kept = 0;
            for (int d = 0; d < dirty.Count; d++)
            {
                int root = dirty[d];
                bool cut = scene._transforms is { } transforms && transforms[root].Cut;
                if (alpha >= 1f || cut || WasHidden(root))
                {
                    Snap(root);
                    if (scene._skinnedBatches is not null && scene.FindSkin(root, out int skin) is { } skinnedBatch)
                        skinnedBatch.Snap(skin);
                }

                bool blending = _blending[root];
                var position = scene.GetPosition(root);
                var transform = CurrentTransform(root);
                if (blending)
                    Blend(root, alpha, ref position, ref transform);

                for (int i = scene._firstPart[root]; i >= 0; i = scene._parts[i].Next)
                {
                    var part = scene._parts[i];
                    var batch = scene._batches[part.BatchIndex];
                    var previous = batch.Instances[part.InstanceIndex];
                    var instance = scene._transforms is null
                        ? scene.Resolve(in part, previous, position)
                        : scene.ResolveTransformed(i, in part, previous, position, transform);
                    batch.Instances[part.InstanceIndex] = instance;
                    // Hiding the old pose first tells the renderer that the new one is not a continuation of its motion.
                    if (cut && previous.Visible && instance.Visible)
                        batch.SetInstance(renderer, part.InstanceIndex, instance with { Visible = false });
                    batch.SetInstance(renderer, part.InstanceIndex, in instance);
                }

                if (cut)
                    CollectionsMarshal.AsSpan(scene._transforms!)[root].Cut = false;
                // A blended entity changes again on the next frame, even without another step.
                if (blending)
                    dirty[kept++] = root;
                else
                    scene._queued![root] = false;
            }
            CollectionsMarshal.SetCount(dirty, kept);

            if (scene._skinnedBatches is { } skinned)
            {
                foreach (var batch in skinned)
                    batch.SubmitPalettes(renderer, alpha);
            }
        }

        // Instances keep what was last submitted.
        private bool WasHidden(int root)
        {
            int first = _scene._firstPart[root];
            return first >= 0 && !_scene._batches[_scene._parts[first].BatchIndex].Instances[_scene._parts[first].InstanceIndex].Visible;
        }

        private EntityTransform CurrentTransform(int root) =>
            _scene._transforms is { } transforms ? transforms[root] : new EntityTransform(Quaternion.Identity, Vector3.One);

        private void Snap(int root)
        {
            _blending[root] = false;
            _startPositions[root] = _scene.GetPosition(root);
            if (_startTransforms is not null)
                _startTransforms[root] = CurrentTransform(root);
        }

        private void Blend(int root, float alpha, ref Vector3 position, ref EntityTransform transform)
        {
            position = Vector3.Lerp(_startPositions[root], position, alpha);
            if (_startTransforms is null)
                return;
            ref readonly var start = ref _startTransforms[root];
            if (start.Orientation != transform.Orientation)
                transform.Orientation = Quaternion.Normalize(Quaternion.Slerp(start.Orientation, transform.Orientation, alpha));
            transform.Scale = Vector3.Lerp(start.Scale, transform.Scale, alpha);
        }
    }

    /// <summary>
    /// The joint palettes of a skinned batch when the last step began. Palettes blend like the entities, so a weapon attached to
    /// a hand stays in it.
    /// </summary>
    private sealed class PaletteHistory(int jointCount, int instanceCount, ReadOnlySpan<Matrix4x4> palettes)
    {
        private Matrix4x4[] _start = palettes.ToArray();
        private Matrix4x4[] _blended = new Matrix4x4[palettes.Length];
        private bool[] _moved = new bool[instanceCount];
        private bool _inStep;
        private bool _edited;

        public bool IsBlending { get; private set; }

        public bool BeginStep(ReadOnlySpan<Matrix4x4> current)
        {
            _inStep = true;
            if (_edited)
                current.CopyTo(_start);
            _edited = false;
            return SnapAll();
        }

        /// <summary>Stops blending. Returns whether any instance was blending.</summary>
        public bool SnapAll()
        {
            bool wasBlending = IsBlending;
            Array.Clear(_moved);
            IsBlending = false;
            return wasBlending;
        }

        public void EndSteps() => _inStep = false;

        public void Edit(int instance)
        {
            _edited = true;
            _moved[instance] = _inStep;
            IsBlending |= _inStep;
        }

        public void Snap(int instance) => _moved[instance] = false;

        /// <summary>Forgets the earlier occupant of a slot, or makes room for a new one.</summary>
        public void Reset(int instance)
        {
            if (instance >= _moved.Length)
            {
                int capacity = Math.Max(4, instance * 2);
                Array.Resize(ref _start, capacity * jointCount);
                Array.Resize(ref _blended, capacity * jointCount);
                Array.Resize(ref _moved, capacity);
            }
            _moved[instance] = false;
            // The next step copies the palettes again, including the one written here.
            _edited = true;
        }

        public ReadOnlySpan<Matrix4x4> Blend(ReadOnlySpan<Matrix4x4> current, float alpha)
        {
            for (int instance = 0; instance * jointCount < current.Length; instance++)
            {
                int first = instance * jointCount;
                var end = current.Slice(first, jointCount);
                var result = _blended.AsSpan(first, jointCount);
                if (!_moved[instance])
                {
                    end.CopyTo(result);
                    continue;
                }
                var start = _start.AsSpan(first, jointCount);
                for (int joint = 0; joint < result.Length; joint++)
                    result[joint] = Matrix4x4.Lerp(start[joint], end[joint], alpha);
            }
            return _blended.AsSpan(0, current.Length);
        }
    }
}
