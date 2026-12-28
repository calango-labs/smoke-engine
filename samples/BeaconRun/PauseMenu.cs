using Smoke;
using Smoke.Platform;
using Smoke.Runtime;
using Smoke.UI;
using System.Numerics;

internal sealed class PauseMenu(Action resume, Action restart, Action exit) : UIScreen
{
    protected override UIElement Build() =>
        Panel(
            Column(
                Heading("FLIGHT PAUSED"),
                Button("RESUME").DefaultFocus().OnActivate(resume),
                Button("RESTART").OnActivate(restart),
                Button("EXIT").OnActivate(exit)
            ).Spacing(12)
        ).Width(360).Padding(24).Anchor(UIAnchor.Center);

    private float Arrange(ApplicationWindow window)
    {
        float scale = Math.Clamp(Math.Min(window.FramebufferWidth / 400f, window.FramebufferHeight / 300f), 0.001f, 1f);
        Layout(new(0, 0, window.FramebufferWidth / scale, window.FramebufferHeight / scale));
        return scale;
    }

    internal void Open(ApplicationWindow window)
    {
        Arrange(window);
        ResetFocus();
    }

    internal void Handle(ApplicationWindow window, in InputEvent input)
    {
        if (input.Kind == InputEventKind.Focus && !input.IsDown) CancelPointer();
        if (RuntimeMenuBindings.IsPointerPrimaryButton(in input))
        {
            float scale = Arrange(window);
            var point = new Vector2(input.X * window.FramebufferWidth / window.Width,
                input.Y * window.FramebufferHeight / window.Height) / scale;
            if (input.IsDown) PointerDown(point);
            else PointerUp(point);
        }
        if (!RuntimeMenuBindings.TryResolveAction(in input, out var action)) return;
        switch (action)
        {
            case RuntimeMenuInputAction.NavigateUp: MoveFocus(-1); break;
            case RuntimeMenuInputAction.NavigateDown: MoveFocus(1); break;
            case RuntimeMenuInputAction.Confirm: Activate(); break;
            case RuntimeMenuInputAction.Cancel: resume(); break;
        }
    }

    internal void Render(ApplicationWindow window, UICanvas canvas)
    {
        float scale = Arrange(window);
        Draw(canvas);
        if (scale < 1) canvas.DrawList.ScaleSince(0, 0, scale);
    }
}
