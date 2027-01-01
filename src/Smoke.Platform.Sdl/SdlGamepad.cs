using System.Diagnostics;

namespace Smoke.Platform.Sdl;

/// <summary>
/// Allocation-free SDL3 gamepad backend using the bundled <c>libSDL3</c> gamepad subsystem.
/// </summary>
public sealed unsafe class SdlGamepad : IGamepadBackend
{
    private const long ScanIntervalMilliseconds = 500;
    private const uint RumbleDurationMilliseconds = 60_000u;
    private const long RumbleRefreshIntervalMilliseconds = 30_000;
    private const int SdlButtonMax = 15;
    private const int SdlAxisLeftX = 0;
    private const int SdlAxisLeftY = 1;
    private const int SdlAxisRightX = 2;
    private const int SdlAxisRightY = 3;
    private const int SdlAxisLeftTrigger = 4;
    private const int SdlAxisRightTrigger = 5;

    private readonly bool _subSystemInitialized;
    private nint _gamepad;
    private long _nextScanTimestamp;
    private ushort _vibrationLow;
    private ushort _vibrationHigh;
    private long _nextRumbleRefreshTimestamp;
    private bool _disposed;

    public SdlGamepad()
    {
        if (SdlNative.InitSubSystem is not null &&
            SdlNative.GetGamepads is not null &&
            SdlNative.OpenGamepad is not null &&
            SdlNative.CloseGamepad is not null &&
            SdlNative.GetGamepadButton is not null &&
            SdlNative.GetGamepadAxis is not null)
        {
            _subSystemInitialized = SdlNative.InitSubSystem(SdlNative.InitGamepad) != 0;
        }
    }

    public GamepadRawSnapshot Poll()
    {
        if (_disposed || !_subSystemInitialized)
            return GamepadRawSnapshot.Disconnected;

        if (SdlNative.UpdateGamepads is not null)
            SdlNative.UpdateGamepads();

        if (_gamepad != 0)
        {
            if (SdlNative.GamepadConnected is not null && SdlNative.GamepadConnected(_gamepad) == 0)
            {
                CloseCurrentGamepad();
                _nextScanTimestamp = Stopwatch.GetTimestamp() + MillisecondsToTicks(ScanIntervalMilliseconds);
                return GamepadRawSnapshot.Disconnected;
            }
            if ((_vibrationLow != 0 || _vibrationHigh != 0) &&
                SdlNative.RumbleGamepad is not null &&
                Stopwatch.GetTimestamp() >= _nextRumbleRefreshTimestamp)
            {
                SdlNative.RumbleGamepad(_gamepad, _vibrationLow, _vibrationHigh, RumbleDurationMilliseconds);
                _nextRumbleRefreshTimestamp = Stopwatch.GetTimestamp() + MillisecondsToTicks(RumbleRefreshIntervalMilliseconds);
            }
            return ReadCurrentGamepad();
        }

        var now = Stopwatch.GetTimestamp();
        if (_nextScanTimestamp != 0 && now < _nextScanTimestamp)
            return GamepadRawSnapshot.Disconnected;

        int count = 0;
        var ids = SdlNative.GetGamepads(&count);
        try
        {
            if (ids is not null && count > 0)
            {
                for (var i = 0; i < count; i++)
                {
                    var handle = SdlNative.OpenGamepad(ids[i]);
                    if (handle != 0)
                    {
                        _gamepad = handle;
                        _nextScanTimestamp = 0;
                        return ReadCurrentGamepad();
                    }
                }
            }
        }
        finally
        {
            if (ids is not null && SdlNative.Free is not null)
                SdlNative.Free(ids);
        }

        _nextScanTimestamp = now + MillisecondsToTicks(ScanIntervalMilliseconds);
        return GamepadRawSnapshot.Disconnected;
    }

    public void SetVibration(float leftMotor, float rightMotor)
    {
        if (_disposed || _gamepad == 0 || SdlNative.RumbleGamepad is null)
            return;

        var left = float.IsFinite(leftMotor) ? Math.Clamp(leftMotor, 0f, 1f) : 0f;
        var right = float.IsFinite(rightMotor) ? Math.Clamp(rightMotor, 0f, 1f) : 0f;
        var low = (ushort)MathF.Round(left * ushort.MaxValue);
        var high = (ushort)MathF.Round(right * ushort.MaxValue);
        _vibrationLow = low;
        _vibrationHigh = high;
        var durationMs = ComputeRumbleDurationMs(low, high);
        _nextRumbleRefreshTimestamp = durationMs == 0u ? 0 : Stopwatch.GetTimestamp() + MillisecondsToTicks(RumbleRefreshIntervalMilliseconds);
        SdlNative.RumbleGamepad(_gamepad, low, high, durationMs);
    }

    internal static uint ComputeRumbleDurationMs(ushort low, ushort high) =>
        (low == 0 && high == 0) ? 0u : RumbleDurationMilliseconds;

    public void Dispose()
    {
        if (_disposed)
            return;

        SetVibration(0f, 0f);
        _disposed = true;
        CloseCurrentGamepad();
        if (_subSystemInitialized && SdlNative.QuitSubSystem is not null)
            SdlNative.QuitSubSystem(SdlNative.InitGamepad);
    }

    /// <summary>Maps an <c>SDL_GamepadButton</c> index to <see cref="GamepadButton"/>.</summary>
    public static bool TryMapSdlButton(int sdlButton, out GamepadButton button)
    {
        switch (sdlButton)
        {
            case 0: button = GamepadButton.A; return true;              // SDL_GAMEPAD_BUTTON_SOUTH
            case 1: button = GamepadButton.B; return true;              // SDL_GAMEPAD_BUTTON_EAST
            case 2: button = GamepadButton.X; return true;              // SDL_GAMEPAD_BUTTON_WEST
            case 3: button = GamepadButton.Y; return true;              // SDL_GAMEPAD_BUTTON_NORTH
            case 4: button = GamepadButton.Back; return true;           // SDL_GAMEPAD_BUTTON_BACK
            case 6: button = GamepadButton.Start; return true;          // SDL_GAMEPAD_BUTTON_START
            case 7: button = GamepadButton.LeftThumb; return true;      // SDL_GAMEPAD_BUTTON_LEFT_STICK
            case 8: button = GamepadButton.RightThumb; return true;     // SDL_GAMEPAD_BUTTON_RIGHT_STICK
            case 9: button = GamepadButton.LeftShoulder; return true;   // SDL_GAMEPAD_BUTTON_LEFT_SHOULDER
            case 10: button = GamepadButton.RightShoulder; return true; // SDL_GAMEPAD_BUTTON_RIGHT_SHOULDER
            case 11: button = GamepadButton.DPadUp; return true;        // SDL_GAMEPAD_BUTTON_DPAD_UP
            case 12: button = GamepadButton.DPadDown; return true;      // SDL_GAMEPAD_BUTTON_DPAD_DOWN
            case 13: button = GamepadButton.DPadLeft; return true;      // SDL_GAMEPAD_BUTTON_DPAD_LEFT
            case 14: button = GamepadButton.DPadRight; return true;     // SDL_GAMEPAD_BUTTON_DPAD_RIGHT
            default: button = default; return false;
        }
    }

    /// <summary>
    /// Converts SDL3 raw gamepad button bitmask and axes to Smoke's Y-up normalized <see cref="GamepadRawSnapshot"/>.
    /// </summary>
    public static GamepadRawSnapshot NormalizeSdl(
        uint sdlButtonBits,
        short leftX,
        short leftY,
        short rightX,
        short rightY,
        short leftTrigger,
        short rightTrigger)
    {
        uint mask = 0;
        for (var sdlButton = 0; sdlButton < SdlButtonMax; sdlButton++)
        {
            if ((sdlButtonBits & (1u << sdlButton)) != 0 && TryMapSdlButton(sdlButton, out var mapped))
                mask |= 1u << (int)mapped;
        }

        // SDL3 reports stick Y as negative-up / positive-down; negate after float normalization for Cartesian Y-up.
        return new GamepadRawSnapshot(
            IsConnected: true,
            ButtonMask: mask,
            LeftX: NormalizeSignedShort(leftX),
            LeftY: -NormalizeSignedShort(leftY),
            RightX: NormalizeSignedShort(rightX),
            RightY: -NormalizeSignedShort(rightY),
            LeftTrigger: Math.Clamp(leftTrigger / 32767f, 0f, 1f),
            RightTrigger: Math.Clamp(rightTrigger / 32767f, 0f, 1f));
    }

    private GamepadRawSnapshot ReadCurrentGamepad()
    {
        uint sdlBits = 0;
        for (var sdlButton = 0; sdlButton < SdlButtonMax; sdlButton++)
        {
            if (SdlNative.GetGamepadButton(_gamepad, sdlButton) != 0)
                sdlBits |= 1u << sdlButton;
        }

        var leftX = SdlNative.GetGamepadAxis(_gamepad, SdlAxisLeftX);
        var leftY = SdlNative.GetGamepadAxis(_gamepad, SdlAxisLeftY);
        var rightX = SdlNative.GetGamepadAxis(_gamepad, SdlAxisRightX);
        var rightY = SdlNative.GetGamepadAxis(_gamepad, SdlAxisRightY);
        var leftTrigger = SdlNative.GetGamepadAxis(_gamepad, SdlAxisLeftTrigger);
        var rightTrigger = SdlNative.GetGamepadAxis(_gamepad, SdlAxisRightTrigger);
        return NormalizeSdl(sdlBits, leftX, leftY, rightX, rightY, leftTrigger, rightTrigger);
    }

    private void CloseCurrentGamepad()
    {
        if (_gamepad != 0 && SdlNative.CloseGamepad is not null)
            SdlNative.CloseGamepad(_gamepad);
        _gamepad = 0;
        _vibrationLow = 0;
        _vibrationHigh = 0;
        _nextRumbleRefreshTimestamp = 0;
    }

    private static float NormalizeSignedShort(short value) =>
        value < 0 ? value / 32768f : value / 32767f;

    private static long MillisecondsToTicks(long milliseconds) =>
        milliseconds * Stopwatch.Frequency / 1000;
}
