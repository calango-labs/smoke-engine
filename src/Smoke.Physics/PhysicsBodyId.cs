namespace Smoke.Physics;

/// <summary>Identifies a dynamic body for its lifetime in the world that created it.</summary>
public readonly record struct PhysicsBodyId
{
    internal PhysicsBodyId(int handle, long generation)
    {
        Handle = handle;
        Generation = generation;
    }

    internal int Handle { get; }
    private long Generation { get; }
    public bool IsValid => Generation != 0;
}
