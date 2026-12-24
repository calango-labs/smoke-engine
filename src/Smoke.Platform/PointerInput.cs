namespace Smoke.Platform;

public enum PointerInputKind { Position, SecondaryButton, Wheel, FocusLost }

public readonly record struct PointerInput(
    PointerInputKind Kind,
    float X = 0,
    float Y = 0,
    bool IsDown = false);
