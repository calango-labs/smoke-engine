using Smoke.Animation;
using Smoke.Assets.Gltf;

namespace Smoke.Assets;

/// <summary>Authoring-time GLB animation import entry points kept out of the runtime <c>Smoke.Assets</c> assembly.</summary>
public static class AnimationPackAuthoring
{
    public static AnimationPack LoadGlb(string path, HumanoidRigProfile? profile = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var pack = AnimationPack.FromScene(GlbMeshImporter.LoadScene(path), profile: profile);
        var directionPath = Path.ChangeExtension(path, ".direction-only.txt");
        if (File.Exists(directionPath))
            pack._directionOnlyJoints = File.ReadAllLines(directionPath);
        var motionSidecar = Path.ChangeExtension(path, ".motion.json");
        if (File.Exists(motionSidecar))
            pack = AnimationPack.ApplyMotionSidecar(pack, path, motionSidecar);
        return pack;
    }
}
