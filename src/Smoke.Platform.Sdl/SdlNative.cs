using System.Runtime.InteropServices;

namespace Smoke.Platform.Sdl;

/// <summary>Function pointers into the system SDL3 library, resolved once on first use.</summary>
internal static unsafe class SdlNative
{
    public const uint InitVideo = 0x20;
    public const uint InitGamepad = 0x2000;
    public const ulong WindowHidden = 0x8;
    public const ulong WindowResizable = 0x20;
    public const ulong WindowMinimized = 0x40;
    public const ulong WindowHighPixelDensity = 0x2000;
    public const ulong WindowMetal = 0x20000000;

    private static readonly nint Library = Load();

    public static readonly delegate* unmanaged<uint, byte> Init = (delegate* unmanaged<uint, byte>)Export("SDL_Init");
    public static readonly delegate* unmanaged<void> Quit = (delegate* unmanaged<void>)Export("SDL_Quit");
    public static readonly delegate* unmanaged<uint, byte> InitSubSystem =
        (delegate* unmanaged<uint, byte>)OptionalExport("SDL_InitSubSystem");
    public static readonly delegate* unmanaged<uint, void> QuitSubSystem =
        (delegate* unmanaged<uint, void>)OptionalExport("SDL_QuitSubSystem");
    public static readonly delegate* unmanaged<byte*> GetError = (delegate* unmanaged<byte*>)Export("SDL_GetError");
    public static readonly delegate* unmanaged<byte*, int, int, ulong, nint> CreateWindow =
        (delegate* unmanaged<byte*, int, int, ulong, nint>)Export("SDL_CreateWindow");
    public static readonly delegate* unmanaged<nint, void> DestroyWindow = (delegate* unmanaged<nint, void>)Export("SDL_DestroyWindow");
    public static readonly delegate* unmanaged<nint, uint> GetWindowID = (delegate* unmanaged<nint, uint>)Export("SDL_GetWindowID");
    public static readonly delegate* unmanaged<nint, byte> ShowWindow = (delegate* unmanaged<nint, byte>)Export("SDL_ShowWindow");
    public static readonly delegate* unmanaged<nint, byte*, byte> SetWindowTitle =
        (delegate* unmanaged<nint, byte*, byte>)Export("SDL_SetWindowTitle");
    public static readonly delegate* unmanaged<nint, int, int, byte> SetWindowSize =
        (delegate* unmanaged<nint, int, int, byte>)Export("SDL_SetWindowSize");
    public static readonly delegate* unmanaged<nint, byte, byte> SetWindowRelativeMouseMode =
        (delegate* unmanaged<nint, byte, byte>)Export("SDL_SetWindowRelativeMouseMode");
    public static readonly delegate* unmanaged<nint, byte> StartTextInput =
        (delegate* unmanaged<nint, byte>)Export("SDL_StartTextInput");
    public static readonly delegate* unmanaged<nint, byte> StopTextInput =
        (delegate* unmanaged<nint, byte>)Export("SDL_StopTextInput");
    public static readonly delegate* unmanaged<nint, ulong> GetWindowFlags = (delegate* unmanaged<nint, ulong>)Export("SDL_GetWindowFlags");
    public static readonly delegate* unmanaged<nint, int*, int*, byte> GetWindowSizeInPixels =
        (delegate* unmanaged<nint, int*, int*, byte>)Export("SDL_GetWindowSizeInPixels");
    public static readonly delegate* unmanaged<nint, float> GetWindowPixelDensity =
        (delegate* unmanaged<nint, float>)Export("SDL_GetWindowPixelDensity");
    public static readonly delegate* unmanaged<ushort> GetModState = (delegate* unmanaged<ushort>)Export("SDL_GetModState");
    public static readonly delegate* unmanaged<SdlEvent*, byte> PollEvent = (delegate* unmanaged<SdlEvent*, byte>)Export("SDL_PollEvent");
    public static readonly delegate* unmanaged<void> UpdateGamepads =
        (delegate* unmanaged<void>)OptionalExport("SDL_UpdateGamepads");
    public static readonly delegate* unmanaged<int*, uint*> GetGamepads =
        (delegate* unmanaged<int*, uint*>)OptionalExport("SDL_GetGamepads");
    public static readonly delegate* unmanaged<void*, void> Free =
        (delegate* unmanaged<void*, void>)OptionalExport("SDL_free");
    public static readonly delegate* unmanaged<uint, nint> OpenGamepad =
        (delegate* unmanaged<uint, nint>)OptionalExport("SDL_OpenGamepad");
    public static readonly delegate* unmanaged<nint, void> CloseGamepad =
        (delegate* unmanaged<nint, void>)OptionalExport("SDL_CloseGamepad");
    public static readonly delegate* unmanaged<nint, byte> GamepadConnected =
        (delegate* unmanaged<nint, byte>)OptionalExport("SDL_GamepadConnected");
    public static readonly delegate* unmanaged<nint, int, byte> GetGamepadButton =
        (delegate* unmanaged<nint, int, byte>)OptionalExport("SDL_GetGamepadButton");
    public static readonly delegate* unmanaged<nint, int, short> GetGamepadAxis =
        (delegate* unmanaged<nint, int, short>)OptionalExport("SDL_GetGamepadAxis");
    public static readonly delegate* unmanaged<nint, ushort, ushort, uint, byte> RumbleGamepad =
        (delegate* unmanaged<nint, ushort, ushort, uint, byte>)OptionalExport("SDL_RumbleGamepad");
    public static readonly delegate* unmanaged<nint, nint> MetalCreateView = (delegate* unmanaged<nint, nint>)Export("SDL_Metal_CreateView");
    public static readonly delegate* unmanaged<nint, void> MetalDestroyView = (delegate* unmanaged<nint, void>)Export("SDL_Metal_DestroyView");
    public static readonly delegate* unmanaged<nint, nint> MetalGetLayer = (delegate* unmanaged<nint, nint>)Export("SDL_Metal_GetLayer");

    public static string LastError() => Marshal.PtrToStringUTF8((nint)GetError()) ?? "unknown SDL error";

    private static nint Export(string name) => NativeLibrary.GetExport(Library, name);
    private static nint OptionalExport(string name) => NativeLibrary.TryGetExport(Library, name, out var address) ? address : 0;

    private static nint Load()
    {
        string[] candidates = OperatingSystem.IsWindows() ? [Path.Combine(AppContext.BaseDirectory, "SDL3.dll"), "SDL3.dll"]
            : OperatingSystem.IsMacOS() ? [Path.Combine(AppContext.BaseDirectory, "libSDL3.0.dylib"), "libSDL3.0.dylib",
                "/opt/homebrew/lib/libSDL3.0.dylib", "/usr/local/lib/libSDL3.0.dylib"]
            : ["libSDL3.so.0", "libSDL3.so"];
        foreach (var candidate in candidates)
        {
            if (NativeLibrary.TryLoad(candidate, out var library))
                return library;
        }

        throw new DllNotFoundException(OperatingSystem.IsMacOS()
            ? "SDL3 was not found. Install it with 'brew install sdl3'."
            : "The SDL3 library was not found.");
    }
}

/// <summary>The 128-byte SDL_Event union. Field offsets follow the SDL 3 headers.</summary>
[StructLayout(LayoutKind.Explicit, Size = 128)]
internal unsafe struct SdlEvent
{
    public const uint Quit = 0x100;
    public const uint WindowResized = 0x206;
    public const uint WindowMinimized = 0x209;
    public const uint WindowMouseLeave = 0x20D;
    public const uint WindowFocusGained = 0x20E;
    public const uint WindowFocusLost = 0x20F;
    public const uint WindowCloseRequested = 0x210;
    public const uint KeyDown = 0x300;
    public const uint KeyUp = 0x301;
    public const uint TextInput = 0x303;
    public const uint MouseMotion = 0x400;
    public const uint MouseButtonDown = 0x401;
    public const uint MouseButtonUp = 0x402;
    public const uint MouseWheel = 0x403;

    [FieldOffset(0)] public uint Type;
    [FieldOffset(16)] public uint WindowId;

    // SDL_WindowEvent
    [FieldOffset(20)] public int WindowData1;
    [FieldOffset(24)] public int WindowData2;

    // SDL_KeyboardEvent
    [FieldOffset(24)] public int KeyScancode;
    [FieldOffset(32)] public ushort KeyModifiers;
    [FieldOffset(37)] public byte KeyRepeat;

    // SDL_TextInputEvent (windowID at 16, const char* text at 24 on 64-bit)
    [FieldOffset(24)] public byte* TextPointer;

    // SDL_MouseMotionEvent
    [FieldOffset(28)] public float MotionX;
    [FieldOffset(32)] public float MotionY;
    [FieldOffset(36)] public float MotionXRel;
    [FieldOffset(40)] public float MotionYRel;

    // SDL_MouseButtonEvent
    [FieldOffset(24)] public byte Button;
    [FieldOffset(28)] public float ButtonX;
    [FieldOffset(32)] public float ButtonY;

    // SDL_MouseWheelEvent
    [FieldOffset(24)] public float WheelX;
    [FieldOffset(28)] public float WheelY;
    [FieldOffset(32)] public uint WheelDirection;
}
