namespace Smoke.Hosting;

/// <summary>Releases renderer-bound state even when the subsystem is disabled. Must be idempotent.</summary>
public interface IRendererResourceOwner
{
    void ReleaseRendererResources();
}
