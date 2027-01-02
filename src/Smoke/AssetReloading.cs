using Smoke.Assets;
using Smoke.Characters;
using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.Mathematics;

namespace Smoke;

/// <summary>Connects cooked models and characters to an <see cref="AssetReloader"/>.</summary>
public static class AssetReloading
{
    /// <summary>Shows a cooked <c>.smasset</c> model in <paramref name="scene"/> again whenever its file changes, with its textures and levels of detail.</summary>
    /// <remarks>
    /// The new visual comes from <see cref="StaticModelVisuals.ToVisual"/>. For other levels of detail, use
    /// <see cref="AssetReloader.Watch{T}(string, T, Func{string, T}, Action{AssetReload{T}})"/> with <see cref="GameScene.ReplaceVisual"/>.
    /// Colliders and sockets are not applied to the running game. The report has a warning when they changed.
    /// </remarks>
    /// <param name="reloader">The reloader of the game.</param>
    /// <param name="path">The cooked file.</param>
    /// <param name="model">The model in use, loaded from the file.</param>
    /// <param name="visual">The visual that the entities were added with.</param>
    /// <param name="scene">The scene that draws them.</param>
    /// <param name="replaced">Receives the new model and visual, for games that keep them to add entities later.</param>
    public static void WatchModel(this AssetReloader reloader, string path, StaticModelAsset model, MeshVisual visual, GameScene scene,
        Action<StaticModelAsset, MeshVisual>? replaced = null)
    {
        ArgumentNullException.ThrowIfNull(reloader);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(scene);
        // Kept here, so that the next reload finds the entities even if the callback fails.
        var shown = visual;
        reloader.Watch(path, model, StaticModelAsset.LoadCooked, reload =>
        {
            var (previous, current) = (reload.Previous, reload.Current);
            var next = current.ToVisual();
            bool isUsed = scene.ReplaceVisual(shown, next) > 0;
            shown = next;
            bool colliders = !previous.Colliders.Span.SequenceEqual(current.Colliders.Span);
            bool sockets = !previous.Sockets.Span.SequenceEqual(current.Sockets.Span);
            if (colliders || sockets)
                reload.Warning = $"Its {(colliders && sockets ? "colliders and sockets" : colliders ? "colliders" : "sockets")} changed. Restart to use them.";
            else if (!isUsed)
                reload.Warning = "Nothing in the scene uses its visual.";
            replaced?.Invoke(current, next);
        });
    }

    /// <summary>
    /// Builds an animation set again whenever one of its files changes, and gives it to the characters that use the old one.
    /// </summary>
    /// <remarks>
    /// <see cref="AnimatedCharacter.ReplaceAnimationSet"/> describes what a character keeps. Attached entities follow changed sockets, but
    /// ragdolls and bindings kept by the game do not. The report has a warning when sockets or joints moved.
    /// </remarks>
    /// <param name="reloader">The reloader of the game.</param>
    /// <param name="paths">The cooked model and the animation packs that <paramref name="load"/> reads.</param>
    /// <param name="set">The set in use.</param>
    /// <param name="load">Loads the files and builds the set on a worker thread.</param>
    /// <param name="characters">Every character of the game. Those with another set are left alone. The list is read at each reload.</param>
    /// <param name="replaced">Receives the new set, for games that keep it or its clips.</param>
    public static void WatchAnimationSet(this AssetReloader reloader, ReadOnlySpan<string> paths, CharacterAnimationSet set,
        Func<CharacterAnimationSet> load, IReadOnlyList<AnimatedCharacter> characters, Action<CharacterAnimationSet>? replaced = null)
    {
        ArgumentNullException.ThrowIfNull(reloader);
        ArgumentNullException.ThrowIfNull(set);
        ArgumentNullException.ThrowIfNull(characters);
        // Also holds a set that reached only some characters because a renderer refused it, so that the next reload finds all of them.
        List<CharacterAnimationSet> inUse = [set];
        reloader.Watch(paths, set, load, reload =>
        {
            // Characters share the mesh, so none changes unless all can.
            foreach (var character in characters)
            {
                if (inUse.Contains(character.AnimationSet))
                    character.RequireReplaceable(reload.Current);
            }
            inUse.Add(reload.Current);
            foreach (var character in characters)
            {
                if (inUse.Contains(character.AnimationSet))
                    character.ReplaceAnimationSet(reload.Current);
            }
            inUse.Clear();
            inUse.Add(reload.Current);
            if (!reload.Previous.Model.Sockets.SequenceEqual(reload.Current.Model.Sockets))
                reload.Warning = "Its sockets or joints moved. Restart to use them in ragdolls and in bindings kept by the game.";
            replaced?.Invoke(reload.Current);
        });
    }
}
