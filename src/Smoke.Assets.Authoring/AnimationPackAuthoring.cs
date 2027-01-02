using Smoke.Animation;
using Smoke.Assets.Gltf;

namespace Smoke.Assets;

/// <summary>Authoring-time GLB animation import entry points kept out of the runtime <c>Smoke.Assets</c> assembly.</summary>
public static class AnimationPackAuthoring
{
    /// <summary>Loads the skeleton and the clips of a GLB, with or without a mesh.</summary>
    /// <remarks>
    /// Without a skin the animated nodes become the joints, in the order of the file. Such clips fit a character only when its skin lists
    /// the same joints in that order. Otherwise use <see cref="HumanoidRetargeter"/>.
    /// </remarks>
    /// <exception cref="InvalidDataException">The file has no skeleton or is malformed.</exception>
    public static AnimationPack LoadGlb(string path, HumanoidRigProfile? profile = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var scene = GlbMeshImporter.LoadAnimationScene(path);
        if (scene.Skins.IsEmpty)
            throw new InvalidDataException($"'{path}' has no skeleton. Export the clips with their armature.");
        var pack = AnimationPack.FromScene(scene, profile: profile);
        var directionPath = Path.ChangeExtension(path, ".direction-only.txt");
        if (File.Exists(directionPath))
            pack._directionOnlyJoints = File.ReadAllLines(directionPath);
        var motionSidecar = Path.ChangeExtension(path, ".motion.json");
        if (File.Exists(motionSidecar))
            pack = AnimationPack.ApplyMotionSidecar(pack, path, motionSidecar);
        return pack;
    }
}
