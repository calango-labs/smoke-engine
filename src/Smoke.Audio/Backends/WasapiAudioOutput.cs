using System.Runtime.InteropServices;

namespace Smoke.Audio.Backends;

/// <summary>
/// Event-driven shared-mode WASAPI stereo float32 output using direct COM vtable pointers (AOT-safe, zero RCW).
/// </summary>
internal sealed unsafe partial class WasapiAudioOutput : IAudioOutput
{
    private const uint ClsctxAll = 0x17;
    private const uint CoinitMultithreaded = 0x0;
    private const int ERender = 0;
    private const int EConsole = 0;
    private const int AudclntSharemodeShared = 0;
    private const uint AudclntStreamFlagsEventCallback = 0x00040000;
    private const uint AudclntStreamFlagsAutoconvertPcm = 0x80000000;
    private const uint AudclntStreamFlagsSrcDefaultQuality = 0x08000000;
    private const int AudclntEUnsupportedFormat = unchecked((int)0x88890008);
    private const int AudclntEDeviceInvalidated = unchecked((int)0x88890004);
    private const int AudclntEEndpointCreateFailed = unchecked((int)0x8889000F);
    private const int AudclntEServiceNotRunning = unchecked((int)0x88890010);
    private const uint WaitObject0 = 0;
    private const uint WaitTimeout = 0x00000102;
    private const uint InfiniteWaitTimeoutMs = 100;

    internal static bool IsRecoverableDeviceError(int hr) =>
        hr is AudclntEDeviceInvalidated or AudclntEServiceNotRunning or AudclntEEndpointCreateFailed;

    private static readonly Guid ClsidMMDeviceEnumerator = new(0xBCDE0395, 0xE52F, 0x467C, 0x8E, 0x3D, 0xC4, 0x57, 0x92, 0x91, 0x69, 0x2E);
    private static readonly Guid IidIMMDeviceEnumerator = new(0xA95664D2, 0x9614, 0x4F35, 0xA7, 0x46, 0xDE, 0x8D, 0xB6, 0x36, 0x17, 0xE6);
    private static readonly Guid IidIAudioClient = new(0x1CB9AD4C, 0xDBFA, 0x4C32, 0xB1, 0x78, 0xC2, 0xF5, 0x68, 0xA7, 0x03, 0xB2);
    private static readonly Guid IidIAudioRenderClient = new(0xF294ACFC, 0x3146, 0x4483, 0xA7, 0xBF, 0xAD, 0xDC, 0xA7, 0xC2, 0x60, 0xE2);
    private static readonly Guid SubTypeIeeeFloat = new(0x00000003, 0x0000, 0x0010, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71);

    private readonly AudioMixer _mixer;
    private readonly Action<string>? _diagnosticHandler;
    private readonly ManualResetEventSlim _startupReady = new(false);
    private readonly Thread _thread;
    private volatile bool _active;
    private bool _disposed;
    private string? _startupFailure;
    private nint _stopEvent;
    private long _underruns;

    private WasapiAudioOutput(AudioMixer mixer, Action<string>? diagnosticHandler)
    {
        _mixer = mixer;
        _diagnosticHandler = diagnosticHandler;
        _thread = new Thread(RunLoop)
        {
            Name = "Smoke.Audio.Wasapi",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
    }

    public string BackendName => "WASAPI";
    public int SampleRate => _mixer.SampleRate;
    public bool IsActive => _active;
    public long UnderrunCount => Volatile.Read(ref _underruns);

    public static bool TryCreate(AudioMixer mixer, Action<string>? diagnosticHandler, out IAudioOutput? output)
    {
        output = null;
        if (!OperatingSystem.IsWindows())
            return false;

        var candidate = new WasapiAudioOutput(mixer, diagnosticHandler);
        try
        {
            candidate._thread.Start();
            if (!candidate._startupReady.Wait(TimeSpan.FromSeconds(3)))
            {
                diagnosticHandler?.Invoke("WASAPI initialization timed out; falling back to NullAudioOutput.");
                candidate.Dispose();
                return false;
            }
            if (!candidate._active)
            {
                if (!string.IsNullOrEmpty(candidate._startupFailure))
                    diagnosticHandler?.Invoke($"{candidate._startupFailure}; falling back to NullAudioOutput.");
                candidate.Dispose();
                return false;
            }

            output = candidate;
            return true;
        }
        catch (Exception ex)
        {
            diagnosticHandler?.Invoke($"WASAPI initialization failed ({ex.Message}); falling back to NullAudioOutput.");
            candidate.Dispose();
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _active = false;

        var stopEvent = Interlocked.CompareExchange(ref _stopEvent, 0, 0);
        if (stopEvent != 0)
            SetEvent(stopEvent);

        if (_thread.IsAlive && Thread.CurrentThread != _thread)
            _thread.Join(TimeSpan.FromSeconds(2));

        _startupReady.Dispose();
    }

    private void RunLoop()
    {
        nint enumerator = 0;
        nint audioEvent = 0;
        nint stopEvent = 0;
        var comInitialized = false;
        var hasStartedOnce = false;
        uint retryDelayMs = 100;

        try
        {
            var hr = CoInitializeEx(0, CoinitMultithreaded);
            // RPC_E_CHANGED_MODE (0x80010106) is safe to continue without CoUninitialize on this thread.
            if (hr >= 0)
                comInitialized = true;
            else if (hr != unchecked((int)0x80010106))
                throw Fail("CoInitializeEx", hr);

            var clsid = ClsidMMDeviceEnumerator;
            var iidEnumerator = IidIMMDeviceEnumerator;
            hr = CoCreateInstance(in clsid, 0, ClsctxAll, in iidEnumerator, out enumerator);
            if (hr < 0 || enumerator == 0)
                throw Fail("CoCreateInstance(MMDeviceEnumerator)", hr);

            audioEvent = CreateEvent(0, manualReset: 0, initialState: 0, 0);
            stopEvent = CreateEvent(0, manualReset: 1, initialState: 0, 0);
            if (audioEvent == 0 || stopEvent == 0)
                throw new InvalidOperationException($"CreateEventW failed with error {Marshal.GetLastPInvokeError()}.");
            Volatile.Write(ref _stopEvent, stopEvent);

            nint* handles = stackalloc nint[2];
            handles[0] = stopEvent;
            handles[1] = audioEvent;

            while (!_disposed)
            {
                nint device = 0;
                nint audioClient = 0;
                nint renderClient = 0;
                var started = false;
                var needsReopen = false;

                try
                {
                    hr = GetDefaultAudioEndpoint(enumerator, ERender, EConsole, out device);
                    if (hr < 0 || device == 0)
                        throw Fail("IMMDeviceEnumerator.GetDefaultAudioEndpoint", hr);

                    var iidClient = IidIAudioClient;
                    hr = Activate(device, ref iidClient, ClsctxAll, 0, out audioClient);
                    if (hr < 0 || audioClient == 0)
                        throw Fail("IMMDevice.Activate(IAudioClient)", hr);

                    var streamFlags = AudclntStreamFlagsEventCallback | AudclntStreamFlagsAutoconvertPcm | AudclntStreamFlagsSrcDefaultQuality;
                    const long bufferDuration100Ns = 300_000; // 30 ms

                    var extensible = CreateWaveFormatExtensible(_mixer.SampleRate);
                    hr = InitializeAudioClient(audioClient, AudclntSharemodeShared, streamFlags, bufferDuration100Ns, 0, &extensible, 0);
                    if (hr == AudclntEUnsupportedFormat)
                    {
                        var waveEx = CreateWaveFormatEx(_mixer.SampleRate);
                        hr = InitializeAudioClient(audioClient, AudclntSharemodeShared, streamFlags, bufferDuration100Ns, 0, &waveEx, 0);
                    }
                    if (hr < 0)
                        throw Fail("IAudioClient.Initialize", hr);

                    uint bufferFrames = 0;
                    hr = GetBufferSize(audioClient, &bufferFrames);
                    if (hr < 0 || bufferFrames == 0)
                        throw Fail("IAudioClient.GetBufferSize", hr);

                    hr = SetEventHandle(audioClient, audioEvent);
                    if (hr < 0)
                        throw Fail("IAudioClient.SetEventHandle", hr);

                    var iidRender = IidIAudioRenderClient;
                    hr = GetService(audioClient, ref iidRender, out renderClient);
                    if (hr < 0 || renderClient == 0)
                        throw Fail("IAudioClient.GetService(IAudioRenderClient)", hr);

                    // Pre-fill the buffer before starting playback so the first event cycle has valid samples.
                    byte* data = null;
                    hr = GetRenderBuffer(renderClient, bufferFrames, &data);
                    if (hr < 0)
                        throw Fail("IAudioRenderClient.GetBuffer(prefill)", hr);
                    _mixer.Render(new Span<float>(data, checked((int)(bufferFrames * 2))));
                    hr = ReleaseRenderBuffer(renderClient, bufferFrames, 0);
                    if (hr < 0)
                        throw Fail("IAudioRenderClient.ReleaseBuffer(prefill)", hr);

                    hr = StartAudioClient(audioClient);
                    if (hr < 0)
                        throw Fail("IAudioClient.Start", hr);
                    started = true;
                    _active = true;
                    retryDelayMs = 100;
                    if (!hasStartedOnce)
                    {
                        hasStartedOnce = true;
                        _startupReady.Set();
                    }
                    else
                    {
                        _diagnosticHandler?.Invoke("WASAPI audio output recovered on default device.");
                    }

                    while (_active && !_disposed)
                    {
                        var waitResult = WaitForMultipleObjects(2, handles, waitAll: 0, InfiniteWaitTimeoutMs);
                        if (waitResult == WaitObject0)
                            break;
                        if (waitResult == WaitTimeout)
                            continue;
                        if (waitResult != WaitObject0 + 1)
                            break;

                        uint padding = 0;
                        hr = GetCurrentPadding(audioClient, &padding);
                        if (IsRecoverableDeviceError(hr))
                        {
                            _diagnosticHandler?.Invoke($"WASAPI audio device invalidated (0x{hr:X8}); attempting recovery.");
                            needsReopen = true;
                            break;
                        }
                        if (hr < 0)
                        {
                            _diagnosticHandler?.Invoke($"WASAPI GetCurrentPadding failed (0x{hr:X8}).");
                            break;
                        }

                        if (padding == 0)
                            Interlocked.Increment(ref _underruns);

                        var available = bufferFrames > padding ? bufferFrames - padding : 0u;
                        if (available == 0)
                            continue;

                        byte* buffer = null;
                        hr = GetRenderBuffer(renderClient, available, &buffer);
                        if (IsRecoverableDeviceError(hr))
                        {
                            _diagnosticHandler?.Invoke($"WASAPI audio device invalidated during GetBuffer (0x{hr:X8}); attempting recovery.");
                            needsReopen = true;
                            break;
                        }
                        if (hr < 0)
                            break;

                        _mixer.Render(new Span<float>(buffer, checked((int)(available * 2))));
                        hr = ReleaseRenderBuffer(renderClient, available, 0);
                        if (IsRecoverableDeviceError(hr))
                        {
                            _diagnosticHandler?.Invoke($"WASAPI audio device invalidated during ReleaseBuffer (0x{hr:X8}); attempting recovery.");
                            needsReopen = true;
                            break;
                        }
                        if (hr < 0)
                            break;
                    }
                }
                catch (Exception ex)
                {
                    if (!hasStartedOnce)
                    {
                        _startupFailure = ex.Message;
                        break;
                    }
                    _diagnosticHandler?.Invoke($"WASAPI recovery attempt failed ({ex.Message}); retrying.");
                    needsReopen = true;
                }
                finally
                {
                    _active = false;
                    if (started && audioClient != 0)
                        StopAudioClient(audioClient);
                    ReleaseCom(ref renderClient);
                    ReleaseCom(ref audioClient);
                    ReleaseCom(ref device);
                }

                if (!needsReopen || _disposed)
                    break;

                if (WaitForSingleObject(stopEvent, retryDelayMs) == WaitObject0)
                    break;
                retryDelayMs = Math.Min(1000u, retryDelayMs * 2);
            }
        }
        catch (Exception ex)
        {
            _startupFailure = ex.Message;
        }
        finally
        {
            _active = false;
            _startupReady.Set();

            ReleaseCom(ref enumerator);

            Volatile.Write(ref _stopEvent, 0);
            if (audioEvent != 0)
                CloseHandle(audioEvent);
            if (stopEvent != 0)
                CloseHandle(stopEvent);
            if (comInitialized)
                CoUninitialize();
        }
    }

    private static WaveFormatEx CreateWaveFormatEx(int sampleRate) => new()
    {
        FormatTag = 3, // WAVE_FORMAT_IEEE_FLOAT
        Channels = 2,
        SamplesPerSec = (uint)sampleRate,
        AvgBytesPerSec = (uint)(sampleRate * 8),
        BlockAlign = 8,
        BitsPerSample = 32,
        ExtraSize = 0
    };

    private static WaveFormatExtensible CreateWaveFormatExtensible(int sampleRate) => new()
    {
        Format = new WaveFormatEx
        {
            FormatTag = 0xFFFE,
            Channels = 2,
            SamplesPerSec = (uint)sampleRate,
            AvgBytesPerSec = (uint)(sampleRate * 8),
            BlockAlign = 8,
            BitsPerSample = 32,
            ExtraSize = 22
        },
        ValidBitsPerSample = 32,
        ChannelMask = 3, // SPEAKER_FRONT_LEFT | SPEAKER_FRONT_RIGHT
        SubFormat = SubTypeIeeeFloat
    };

    private static InvalidOperationException Fail(string call, int hr) =>
        new($"{call} failed with HRESULT 0x{hr:X8}");

    private static nint* VTable(nint comObject) => *(nint**)comObject;

    private static void ReleaseCom(ref nint comObject)
    {
        if (comObject == 0)
            return;
        var fn = (delegate* unmanaged[Stdcall]<nint, uint>)VTable(comObject)[2];
        fn(comObject);
        comObject = 0;
    }

    private static int GetDefaultAudioEndpoint(nint enumerator, int dataFlow, int role, out nint device)
    {
        nint ptr = 0;
        var fn = (delegate* unmanaged[Stdcall]<nint, int, int, nint*, int>)VTable(enumerator)[4];
        var hr = fn(enumerator, dataFlow, role, &ptr);
        device = ptr;
        return hr;
    }

    private static int Activate(nint device, ref Guid iid, uint clsCtx, nint activationParams, out nint result)
    {
        nint ptr = 0;
        fixed (Guid* pIid = &iid)
        {
            var fn = (delegate* unmanaged[Stdcall]<nint, Guid*, uint, nint, nint*, int>)VTable(device)[3];
            var hr = fn(device, pIid, clsCtx, activationParams, &ptr);
            result = ptr;
            return hr;
        }
    }

    private static int InitializeAudioClient(nint client, int shareMode, uint streamFlags, long hnsBufferDuration,
        long hnsPeriodicity, void* format, nint sessionGuid)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, int, uint, long, long, void*, nint, int>)VTable(client)[3];
        return fn(client, shareMode, streamFlags, hnsBufferDuration, hnsPeriodicity, format, sessionGuid);
    }

    private static int GetBufferSize(nint client, uint* numBufferFrames)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, uint*, int>)VTable(client)[4];
        return fn(client, numBufferFrames);
    }

    private static int GetCurrentPadding(nint client, uint* numPaddingFrames)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, uint*, int>)VTable(client)[6];
        return fn(client, numPaddingFrames);
    }

    private static int StartAudioClient(nint client)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, int>)VTable(client)[10];
        return fn(client);
    }

    private static int StopAudioClient(nint client)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, int>)VTable(client)[11];
        return fn(client);
    }

    private static int SetEventHandle(nint client, nint eventHandle)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, nint, int>)VTable(client)[13];
        return fn(client, eventHandle);
    }

    private static int GetService(nint client, ref Guid riid, out nint service)
    {
        nint ptr = 0;
        fixed (Guid* pRiid = &riid)
        {
            var fn = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)VTable(client)[14];
            var hr = fn(client, pRiid, &ptr);
            service = ptr;
            return hr;
        }
    }

    private static int GetRenderBuffer(nint renderClient, uint numFramesRequested, byte** data)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, uint, byte**, int>)VTable(renderClient)[3];
        return fn(renderClient, numFramesRequested, data);
    }

    private static int ReleaseRenderBuffer(nint renderClient, uint numFramesWritten, uint flags)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, uint, uint, int>)VTable(renderClient)[4];
        return fn(renderClient, numFramesWritten, flags);
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, uint coInit);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid rclsid, nint pUnkOuter, uint dwClsContext, in Guid riid, out nint ppv);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateEventW", SetLastError = true)]
    private static partial nint CreateEvent(nint securityAttributes, int manualReset, int initialState, nint name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int SetEvent(nint handle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int CloseHandle(nint handle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint WaitForSingleObject(nint handle, uint milliseconds);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint WaitForMultipleObjects(uint count, nint* handles, int waitAll, uint milliseconds);

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormatEx
    {
        public ushort FormatTag;
        public ushort Channels;
        public uint SamplesPerSec;
        public uint AvgBytesPerSec;
        public ushort BlockAlign;
        public ushort BitsPerSample;
        public ushort ExtraSize;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormatExtensible
    {
        public WaveFormatEx Format;
        public ushort ValidBitsPerSample;
        public uint ChannelMask;
        public Guid SubFormat;
    }
}
