using Smoke.Platform;

namespace Smoke.Runtime;

/// <summary>Semantic navigation actions consumed by <see cref="RuntimeMenu{TAction}"/> and <see cref="RuntimeMenuPage{TAction}"/>.</summary>
public enum RuntimeMenuInputAction : byte
{
    NavigateUp = 0,
    NavigateDown = 1,
    Confirm = 2,
    Cancel = 3
}

/// <summary>
/// Single declarative binding table mapping physical keyboard, pointer, and gamepad events to
/// <see cref="RuntimeMenuInputAction"/> for runtime modal menus.
/// </summary>
public static class RuntimeMenuBindings
{
    public static bool IsPointerPrimaryButton(in InputEvent input) =>
        input.Kind == InputEventKind.MouseButton && input.Code == (int)MouseButton.Left;

    public static bool TryResolveAction(in InputEvent input, out RuntimeMenuInputAction action)
    {
        switch (input.Kind)
        {
            case InputEventKind.Key when input.IsDown:
                switch (input.Key)
                {
                    case KeyCode.Up:
                    case KeyCode.Tab when input.Modifiers.HasFlag(ModifierKeys.Shift):
                        action = RuntimeMenuInputAction.NavigateUp;
                        return true;
                    case KeyCode.Down:
                    case KeyCode.Tab:
                        action = RuntimeMenuInputAction.NavigateDown;
                        return true;
                    case KeyCode.Enter or KeyCode.Space when !input.IsRepeat:
                        action = RuntimeMenuInputAction.Confirm;
                        return true;
                    case KeyCode.Escape when !input.IsRepeat:
                        action = RuntimeMenuInputAction.Cancel;
                        return true;
                }
                break;

            case InputEventKind.GamepadButton when input.IsDown && !input.IsRepeat:
                switch (input.GamepadButton)
                {
                    case GamepadButton.DPadUp:
                        action = RuntimeMenuInputAction.NavigateUp;
                        return true;
                    case GamepadButton.DPadDown:
                        action = RuntimeMenuInputAction.NavigateDown;
                        return true;
                    case GamepadButton.A:
                        action = RuntimeMenuInputAction.Confirm;
                        return true;
                    case GamepadButton.B:
                        action = RuntimeMenuInputAction.Cancel;
                        return true;
                }
                break;
        }

        action = default;
        return false;
    }
}
