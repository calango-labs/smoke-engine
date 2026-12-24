using Smoke.Graphics.Abstractions;
using Smoke.Platform;

namespace Smoke.Runtime;

/// <summary>Hosts one stack of modal menu pages on the runtime thread.</summary>
public sealed class RuntimeMenu<TAction> where TAction : struct, Enum
{
    private readonly List<RuntimeMenuPage<TAction>> _pages = [];
    private bool _overlaySubmitted;

    public RuntimeMenuPage<TAction>? ActivePage => _pages.Count == 0 ? null : _pages[^1];
    public bool IsOpen => _pages.Count != 0;

    /// <summary>Opens a root page with its first item selected.</summary>
    public void Open(RuntimeMenuPage<TAction> page)
    {
        ArgumentNullException.ThrowIfNull(page);
        _pages.Clear();
        _pages.Add(page);
        page.Activate(resetSelection: true);
    }

    /// <summary>Opens a child page and preserves the current page's selection.</summary>
    public void Push(RuntimeMenuPage<TAction> page)
    {
        ArgumentNullException.ThrowIfNull(page);
        if (!IsOpen || _pages.Contains(page))
            throw new InvalidOperationException("A child page needs an open menu and must be new to the stack.");
        _pages.Add(page);
        page.Activate(resetSelection: true);
    }

    /// <summary>Returns to the previous page and restores its selection, if there is one.</summary>
    public bool GoBack()
    {
        if (_pages.Count < 2)
            return false;
        _pages.RemoveAt(_pages.Count - 1);
        _pages[^1].Activate(resetSelection: false);
        return true;
    }

    /// <summary>Closes all pages. The next <see cref="Draw"/> clears the overlay.</summary>
    public void Close() => _pages.Clear();

    /// <summary>Consumes input while the menu is open. Cancel pops a child page or emits the root's escape action.</summary>
    public bool ProcessInput(in InputEvent input, out TAction? action)
    {
        action = null;
        if (ActivePage is not { } page)
            return false;

        if (RuntimeMenuBindings.TryResolveAction(in input, out var menuAction))
        {
            if (menuAction == RuntimeMenuInputAction.Cancel)
            {
                if (!GoBack())
                    action = page.EscapeAction;
            }
            else
            {
                action = page.ProcessNavigationAction(menuAction);
            }
            return true;
        }

        action = page.ProcessPointerOrFocusInput(in input);
        return true;
    }

    /// <summary>Submits the active page or clears a previously submitted overlay.</summary>
    public void Draw(IViewportRenderer renderer, uint width, uint height)
    {
        if (ActivePage is { } page)
        {
            page.Draw(renderer, width, height);
            _overlaySubmitted |= width != 0 && height != 0;
        }
        else if (_overlaySubmitted)
        {
            renderer.SetOverlayRectangles(default);
            _overlaySubmitted = false;
        }
    }
}
