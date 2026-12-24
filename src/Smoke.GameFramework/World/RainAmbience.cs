using Smoke.Physics;
using System.Numerics;

namespace Smoke.World;

/// <summary>Blends rain gain and occlusion as a listener moves between open air and cover.</summary>
public struct RainAmbience
{
    private float _volume;
    private float _occlusion;

    /// <summary>Returns parameters for a looping rain voice. A zero volume permits the caller to release the voice.</summary>
    public (float Volume, float Occlusion) Step(float dt, float targetVolume, Vector3 listener, bool covered,
        IRaycastSource? physics = null)
    {
        var blend = 1f - MathF.Exp(-Math.Clamp(dt, 0f, 0.25f) * 2.5f);
        _volume = float.Lerp(_volume, Math.Clamp(targetVolume, 0f, 1f), blend);
        if (_volume <= 0.001f)
            return default;

        covered = covered || physics is not null &&
            physics.Raycast(listener, Vector3.UnitY, 12f, CollisionLayer.WorldStatic, out _);
        _occlusion = float.Lerp(_occlusion, covered ? 0.78f : 0f, blend);
        return (_volume * float.Lerp(1f, 0.52f, _occlusion), _occlusion);
    }
}
