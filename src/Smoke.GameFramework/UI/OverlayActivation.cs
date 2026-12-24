namespace Smoke.UI;

/// <summary>Provides the activation rules of an overlay for a semantic command frame.</summary>
public interface IOverlayActivation<TCommands>
{
    bool CapturesGlobalCommands => false;
    bool WantsOpen(in TCommands commands);
    bool WantsClose(in TCommands commands);
}

public static class OverlayActivation
{
    public static TOverlay? Find<TOverlay, TCommands>(ReadOnlySpan<TOverlay> overlays, in TCommands commands, bool capturesGlobalCommands)
        where TOverlay : class, IOverlayActivation<TCommands>
    {
        foreach (var overlay in overlays)
            if (overlay.CapturesGlobalCommands == capturesGlobalCommands && overlay.WantsOpen(in commands))
                return overlay;

        return null;
    }
}
