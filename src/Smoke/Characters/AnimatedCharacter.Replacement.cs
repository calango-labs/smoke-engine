using Smoke.Animation;
using Smoke.Assets;
using Smoke.Graphics.Abstractions;
using Smoke.Hosting;

namespace Smoke.Characters;

public sealed partial class AnimatedCharacter
{
    /// <summary>The markers of an action whose clips changed while it ran. Null until that happens.</summary>
    private sealed class ContinuedAction
    {
        /// <summary>Every marker reported since the action started, also by earlier sets.</summary>
        public List<int> Reported { get; } = [];
        /// <summary>The markers of the current set that are still to be reported.</summary>
        public AnimationMarker<int>[] Markers { get; set; } = [];
    }

    private ContinuedAction? _continuedAction;

    /// <summary>
    /// Changes the model and clips while the character lives, for example after its file was edited. Call it between steps, on the
    /// renderer thread. It also works after the scene is sealed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The entity, place, locomotion, animator parameters and attached entities stay. The pose also stays until the next <see cref="Advance"/>.
    /// </para>
    /// <para>
    /// The action keeps its index and its time in seconds, up to the duration of the new clip. A marker that was already reported is not
    /// reported again, even if it moved. Markers are told apart by their identifiers, and one that now lies before the current time is
    /// reported by the next <see cref="Advance"/>. An action that <paramref name="set"/> does not have is canceled.
    /// </para>
    /// <para>
    /// Each <see cref="CharacterLayer"/> continues with the clip of the same name, at the same time and weight, and stops at once if
    /// there is none. Sockets are found again by name. The game must get clips again before it passes them to a layer.
    /// </para>
    /// <para>
    /// A new mesh reaches every entity that shares the old one, so replace the set of each of them in the same step. They are still drawn as instances.
    /// A <see cref="CharacterRagdoll"/> keeps the proportions of the model it was made from.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// The model has joints with other names, order or parents, or lacks the socket of an attached entity. The character keeps its current set,
    /// as it does when the renderer refuses the new mesh.
    /// </exception>
    public void ReplaceAnimationSet(CharacterAnimationSet set)
    {
        ArgumentNullException.ThrowIfNull(set);
        if (ReferenceEquals(set, _set))
            return;
        var (model, previous) = (set.Model, _set.Model);
        var attachments = PrepareReplacement(set);
        _scene.ReplaceSkinnedVisual(Visual(previous), Visual(model));

        // Nothing below can fail.
        ContinueAction(set);
        foreach (var layer in _layers)
            layer.ReplaceSet(set);
        if (set.Airborne is null)
            _airborneTime = _airborneWeight = 0f;
        if (_events.Length < set.MaximumMarkers)
            Array.Resize(ref _events, set.MaximumMarkers);
        _workspace = set.Locomotion.CreateWorkspace();
        _attachments = attachments;
        _set = set;
        // New clips alone leave what is drawn as it is, including its blend across the step.
        if (!ReferenceEquals(model.Skeleton, previous.Skeleton))
            Commit();
    }

    /// <summary>Throws if <see cref="ReplaceAnimationSet"/> would refuse the set. Changes nothing.</summary>
    internal void RequireReplaceable(CharacterAnimationSet set) => PrepareReplacement(set);

    private Attachment[] PrepareReplacement(CharacterAnimationSet set)
    {
        RequireSameJoints(_set.Model, set.Model);
        var attachments = BindAttachments(_set.Model, set.Model);
        if (attachments.Length > 0)
            RequireUniformScale();
        return attachments;
    }

    private static SkinnedVisual Visual(SkinnedModelAsset model) =>
        new(model.Mesh, model.AnimatedBounds.Min, model.AnimatedBounds.Max, model.Images, model.Textures);

    private static void RequireSameJoints(SkinnedModelAsset previous, SkinnedModelAsset model)
    {
        Skeleton before = previous.Skeleton, after = model.Skeleton;
        if (before.Layout == after.Layout)
            return;
        var difference = $"it has {after.JointCount} joints instead of {before.JointCount}";
        if (before.JointCount == after.JointCount)
        {
            for (var joint = 0; joint < before.JointCount; joint++)
            {
                if (before.Names[joint] == after.Names[joint] && before.Parents[joint] == after.Parents[joint])
                    continue;
                difference = before.Names[joint] == after.Names[joint]
                    ? $"joint '{before.Names[joint]}' has another parent"
                    : $"joint {joint} is '{after.Names[joint]}' instead of '{before.Names[joint]}'";
                break;
            }
        }
        throw new ArgumentException(
            $"Model '{model.Mesh.Mesh.Name}' has another skeleton than the character: {difference}. Restart the game to use it.", nameof(model));
    }

    private Attachment[] BindAttachments(SkinnedModelAsset previous, SkinnedModelAsset model)
    {
        var attachments = _attachments.AsSpan().ToArray();
        foreach (ref var attachment in attachments.AsSpan())
        {
            // A binding that the game made itself does not come from the file.
            if (previous.Sockets.Contains(attachment.Socket))
                attachment = attachment with { Socket = model.GetSocket(attachment.Socket.Name) };
        }
        return attachments;
    }

    private void ContinueAction(CharacterAnimationSet set)
    {
        var action = Animator.ActionClip;
        if (action < 0)
            return;
        if (action >= set.Actions.Length)
        {
            Animator.CancelAction();
            return;
        }

        ref var playback = ref Animator.ActionPlayback;
        var continued = _continuedAction ??= new();
        var markers = continued.Markers.AsSpan();
        if (!playback.IsContinued)
        {
            continued.Reported.Clear();
            markers = action < _set.Actions.Length ? _set.Actions[action].Markers.ToArray() : [];
        }
        foreach (ref readonly var marker in markers)
        {
            if (marker.NormalizedTime <= playback.ReportedTime)
                continued.Reported.Add(marker.Id);
        }

        // The same identifier can appear more than once in a clip, so each report hides one marker.
        var reported = new List<int>(continued.Reported);
        var remaining = new List<AnimationMarker<int>>();
        foreach (ref readonly var marker in set.Actions[action].Markers.Span)
        {
            if (!reported.Remove(marker.Id))
                remaining.Add(marker);
        }
        continued.Markers = [.. remaining];
        playback.Continue(set.Actions[action].Clip.Duration);
    }
}
