using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Smoke.Platform.Windows;

/// <summary>
/// Allocation-free Windows XInput gamepad backend loaded dynamically from <c>xinput1_4.dll</c> (with fallback to
/// <c>xinput9_1_0.dll</c>) via unmanaged function pointers.
/// </summary>
public sealed unsafe class WindowsXInputGamepad : IGamepadBackend
{
    private const uint ErrorSuccess = 0;
    private const int MaxUsers = 4;
    private const long ScanIntervalMilliseconds = 500;

    private nint _library;
    private readonly delegate* unmanaged[Stdcall]<uint, XInputState*, uint> _getState;
    private readonly delegate* unmanaged[Stdcall]<uint, XInputVibration*, uint> _setState;
    private int _activeUserIndex = -1;
    private long _nextScanTimestamp;
    private bool _disposed;

    public WindowsXInputGamepad()
    {
        if (!OperatingSystem.IsWindows())
            return;

        if (!TryLoadXInput(out _library))
            return;

        if (NativeLibrary.TryGetExport(_library, "XInputGetState", out var getStatePtr))
            _getState = (delegate* unmanaged[Stdcall]<uint, XInputState*, uint>)getStatePtr;

        if (NativeLibrary.TryGetExport(_library, "XInputSetState", out var setStatePtr))
            _setState = (delegate* unmanaged[Stdcall]<uint, XInputVibration*, uint>)setStatePtr;

        if (_getState is null)
        {
            NativeLibrary.Free(_library);
            _library = 0;
        }
    }

    public bool IsBackendAvailable => _getState is not null && !_disposed;

    public GamepadRawSnapshot Poll()
    {
        if (_disposed || _getState is null)
            return GamepadRawSnapshot.Disconnected;

        XInputState state;
        if (_activeUserIndex >= 0)
        {
            if (_getState((uint)_activeUserIndex, &state) == ErrorSuccess)
            {
                if (!HasActiveInput(in state.Gamepad))
                {
                    var now = Stopwatch.GetTimestamp();
                    if (now >= _nextScanTimestamp)
                    {
                        for (var user = 0; user < MaxUsers; user++)
                        {
                            if (user == _activeUserIndex)
                                continue;

                            XInputState candidate;
                            if (_getState((uint)user, &candidate) == ErrorSuccess &&
                                HasActiveInput(in candidate.Gamepad))
                            {
                                _activeUserIndex = user;
                                _nextScanTimestamp = now + MillisecondsToTicks(ScanIntervalMilliseconds);
                                return FromNativeState(in candidate.Gamepad);
                            }
                        }

                        _nextScanTimestamp = now + MillisecondsToTicks(ScanIntervalMilliseconds);
                    }
                }

                return FromNativeState(in state.Gamepad);
            }

            _activeUserIndex = -1;
            _nextScanTimestamp = Stopwatch.GetTimestamp() + MillisecondsToTicks(ScanIntervalMilliseconds);
            return GamepadRawSnapshot.Disconnected;
        }

        var scanNow = Stopwatch.GetTimestamp();
        if (_nextScanTimestamp != 0 && scanNow < _nextScanTimestamp)
            return GamepadRawSnapshot.Disconnected;

        var firstConnectedUser = -1;
        XInputState firstConnectedState = default;
        for (var user = 0; user < MaxUsers; user++)
        {
            if (_getState((uint)user, &state) == ErrorSuccess)
            {
                if (HasActiveInput(in state.Gamepad))
                {
                    _activeUserIndex = user;
                    _nextScanTimestamp = scanNow + MillisecondsToTicks(ScanIntervalMilliseconds);
                    return FromNativeState(in state.Gamepad);
                }

                if (firstConnectedUser < 0)
                {
                    firstConnectedUser = user;
                    firstConnectedState = state;
                }
            }
        }

        if (firstConnectedUser >= 0)
        {
            _activeUserIndex = firstConnectedUser;
            _nextScanTimestamp = scanNow + MillisecondsToTicks(ScanIntervalMilliseconds);
            return FromNativeState(in firstConnectedState.Gamepad);
        }

        _nextScanTimestamp = scanNow + MillisecondsToTicks(ScanIntervalMilliseconds);
        return GamepadRawSnapshot.Disconnected;
    }

    public void SetVibration(float leftMotor, float rightMotor)
    {
        if (_disposed || _setState is null || _activeUserIndex < 0)
            return;

        var left = float.IsFinite(leftMotor) ? Math.Clamp(leftMotor, 0f, 1f) : 0f;
        var right = float.IsFinite(rightMotor) ? Math.Clamp(rightMotor, 0f, 1f) : 0f;
        var vibration = new XInputVibration
        {
            LeftMotorSpeed = (ushort)MathF.Round(left * ushort.MaxValue),
            RightMotorSpeed = (ushort)MathF.Round(right * ushort.MaxValue)
        };
        _setState((uint)_activeUserIndex, &vibration);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        if (_setState is not null && _activeUserIndex >= 0)
        {
            var zero = default(XInputVibration);
            _setState((uint)_activeUserIndex, &zero);
        }

        _disposed = true;
        _activeUserIndex = -1;
        if (_library != 0)
        {
            NativeLibrary.Free(_library);
            _library = 0;
        }
    }

    /// <summary>Converts raw XInput gamepad fields to the normalized Smoke gamepad snapshot.</summary>
    public static GamepadRawSnapshot NormalizeXInput(
        ushort buttons,
        byte leftTrigger,
        byte rightTrigger,
        short thumbLX,
        short thumbLY,
        short thumbRX,
        short thumbRY)
    {
        uint mask = 0;
        if ((buttons & 0x1000) != 0) mask |= 1u << (int)GamepadButton.A;
        if ((buttons & 0x2000) != 0) mask |= 1u << (int)GamepadButton.B;
        if ((buttons & 0x4000) != 0) mask |= 1u << (int)GamepadButton.X;
        if ((buttons & 0x8000) != 0) mask |= 1u << (int)GamepadButton.Y;
        if ((buttons & 0x0001) != 0) mask |= 1u << (int)GamepadButton.DPadUp;
        if ((buttons & 0x0002) != 0) mask |= 1u << (int)GamepadButton.DPadDown;
        if ((buttons & 0x0004) != 0) mask |= 1u << (int)GamepadButton.DPadLeft;
        if ((buttons & 0x0008) != 0) mask |= 1u << (int)GamepadButton.DPadRight;
        if ((buttons & 0x0100) != 0) mask |= 1u << (int)GamepadButton.LeftShoulder;
        if ((buttons & 0x0200) != 0) mask |= 1u << (int)GamepadButton.RightShoulder;
        if ((buttons & 0x0040) != 0) mask |= 1u << (int)GamepadButton.LeftThumb;
        if ((buttons & 0x0080) != 0) mask |= 1u << (int)GamepadButton.RightThumb;
        if ((buttons & 0x0010) != 0) mask |= 1u << (int)GamepadButton.Start;
        if ((buttons & 0x0020) != 0) mask |= 1u << (int)GamepadButton.Back;

        return new GamepadRawSnapshot(
            IsConnected: true,
            ButtonMask: mask,
            LeftX: NormalizeSignedShort(thumbLX),
            LeftY: NormalizeSignedShort(thumbLY),
            RightX: NormalizeSignedShort(thumbRX),
            RightY: NormalizeSignedShort(thumbRY),
            LeftTrigger: leftTrigger / 255f,
            RightTrigger: rightTrigger / 255f);
    }

    private static GamepadRawSnapshot FromNativeState(in XInputGamepadNative gamepad) =>
        NormalizeXInput(
            gamepad.Buttons,
            gamepad.LeftTrigger,
            gamepad.RightTrigger,
            gamepad.ThumbLX,
            gamepad.ThumbLY,
            gamepad.ThumbRX,
            gamepad.ThumbRY);

    /// <summary>Returns whether any button, trigger, or stick input exceeds deadzone noise on an XInput slot.</summary>
    public static bool HasActiveXInput(
        ushort buttons,
        byte leftTrigger,
        byte rightTrigger,
        short thumbLX,
        short thumbLY,
        short thumbRX,
        short thumbRY) =>
        buttons != 0 ||
        leftTrigger > 30 ||
        rightTrigger > 30 ||
        Math.Abs((int)thumbLX) > 7800 ||
        Math.Abs((int)thumbLY) > 7800 ||
        Math.Abs((int)thumbRX) > 7800 ||
        Math.Abs((int)thumbRY) > 7800;

    private static bool HasActiveInput(in XInputGamepadNative pad) =>
        HasActiveXInput(pad.Buttons, pad.LeftTrigger, pad.RightTrigger, pad.ThumbLX, pad.ThumbLY, pad.ThumbRX, pad.ThumbRY);

    private static float NormalizeSignedShort(short value) =>
        value < 0 ? value / 32768f : value / 32767f;

    private static bool TryLoadXInput(out nint library)
    {
        if (NativeLibrary.TryLoad("xinput1_4.dll", out library))
            return true;
        if (NativeLibrary.TryLoad("xinput1_3.dll", out library))
            return true;
        return NativeLibrary.TryLoad("xinput9_1_0.dll", out library);
    }

    private static long MillisecondsToTicks(long milliseconds) =>
        milliseconds * Stopwatch.Frequency / 1000;

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputGamepadNative
    {
        public ushort Buttons;
        public byte LeftTrigger;
        public byte RightTrigger;
        public short ThumbLX;
        public short ThumbLY;
        public short ThumbRX;
        public short ThumbRY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputState
    {
        public uint PacketNumber;
        public XInputGamepadNative Gamepad;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputVibration
    {
        public ushort LeftMotorSpeed;
        public ushort RightMotorSpeed;
    }
}
