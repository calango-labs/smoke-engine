using Smoke.Animation;
using Smoke.Assets.Gltf;

namespace Smoke.Assets;

/// <summary>Authoring-time GLB animation import entry points kept out of the runtime <c>Smoke.Assets</c> assembly.</summary>
public static class AnimationPackAuthoring
{
    public static AnimationPack LoadGlb(string path, HumanoidRigProfile? profile = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var scene = GlbMeshImporter.LoadScene(path);
        if (scene.Skins.IsEmpty)
            throw new InvalidDataException($"'{path}' has no skeleton. Export the clips with their armature and skin.");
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
