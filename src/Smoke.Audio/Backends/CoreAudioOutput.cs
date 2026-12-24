using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Smoke.Audio.Backends;

/// <summary>CoreAudio AudioQueue stereo float32 output for macOS (dynamically loaded AudioToolbox framework).</summary>
internal sealed unsafe class CoreAudioOutput : IAudioOutput
{
    private const string AudioToolboxPath = "/System/Library/Frameworks/AudioToolbox.framework/AudioToolbox";
    private const uint AudioFormatLinearPcm = 0x6C70636D; // 'lpcm'
    private const uint AudioFormatFlagIsFloat = 1u;
    private const uint AudioFormatFlagIsPacked = 8u;
    private const int BufferCount = 3;
    private const int BufferFrames = 512;

    private readonly AudioMixer _mixer;
    private readonly nint _queue;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, uint, nint, int> _enqueueBuffer;
    private readonly delegate* unmanaged[Cdecl]<nint, byte, int> _stopQueue;
    private readonly delegate* unmanaged[Cdecl]<nint, byte, int> _disposeQueue;
    private GCHandle _selfHandle;
    private volatile bool _active;
    private volatile bool _stopping;
    private bool _disposed;

    private CoreAudioOutput(
        AudioMixer mixer,
        nint queue,
        GCHandle selfHandle,
        delegate* unmanaged[Cdecl]<nint, nint, uint, nint, int> enqueueBuffer,
        delegate* unmanaged[Cdecl]<nint, byte, int> stopQueue,
        delegate* unmanaged[Cdecl]<nint, byte, int> disposeQueue)
    {
        _mixer = mixer;
        _queue = queue;
        _selfHandle = selfHandle;
        _enqueueBuffer = enqueueBuffer;
        _stopQueue = stopQueue;
        _disposeQueue = disposeQueue;
        _active = true;
    }

    public string BackendName => "CoreAudio";
    public int SampleRate => _mixer.SampleRate;
    public bool IsActive => _active;
    public long UnderrunCount => 0;

    public static bool TryCreate(AudioMixer mixer, Action<string>? diagnosticHandler, out IAudioOutput? output)
    {
        output = null;
        if (!OperatingSystem.IsMacOS())
            return false;

        if (!NativeLibrary.TryLoad(AudioToolboxPath, out var toolbox))
        {
            diagnosticHandler?.Invoke("AudioToolbox.framework could not be loaded; falling back to NullAudioOutput.");
            return false;
        }

        if (!NativeLibrary.TryGetExport(toolbox, "AudioQueueNewOutput", out var newOutputPtr) ||
            !NativeLibrary.TryGetExport(toolbox, "AudioQueueAllocateBuffer", out var allocPtr) ||
            !NativeLibrary.TryGetExport(toolbox, "AudioQueueEnqueueBuffer", out var enqueuePtr) ||
            !NativeLibrary.TryGetExport(toolbox, "AudioQueueStart", out var startPtr) ||
            !NativeLibrary.TryGetExport(toolbox, "AudioQueueStop", out var stopPtr) ||
            !NativeLibrary.TryGetExport(toolbox, "AudioQueueDispose", out var disposePtr))
        {
            diagnosticHandler?.Invoke("Required AudioQueue exports are missing in AudioToolbox; falling back to NullAudioOutput.");
            return false;
        }

        var newOutput = (delegate* unmanaged[Cdecl]<AudioStreamBasicDescription*, delegate* unmanaged[Cdecl]<nint, nint, nint, void>, nint, nint, nint, uint, nint*, int>)newOutputPtr;
        var allocBuffer = (delegate* unmanaged[Cdecl]<nint, uint, nint*, int>)allocPtr;
        var enqueueBuffer = (delegate* unmanaged[Cdecl]<nint, nint, uint, nint, int>)enqueuePtr;
        var startQueue = (delegate* unmanaged[Cdecl]<nint, nint, int>)startPtr;
        var stopQueue = (delegate* unmanaged[Cdecl]<nint, byte, int>)stopPtr;
        var disposeQueue = (delegate* unmanaged[Cdecl]<nint, byte, int>)disposePtr;

        var format = new AudioStreamBasicDescription
        {
            SampleRate = mixer.SampleRate,
            FormatId = AudioFormatLinearPcm,
            FormatFlags = AudioFormatFlagIsFloat | AudioFormatFlagIsPacked,
            BytesPerPacket = 8,
            FramesPerPacket = 1,
            BytesPerFrame = 8,
            ChannelsPerFrame = 2,
            BitsPerChannel = 32,
            Reserved = 0
        };

        var state = new CoreAudioState(mixer);
        var stateHandle = GCHandle.Alloc(state);
        nint queue = 0;

        try
        {
            var status = newOutput(&format, &OnBufferCompleted, GCHandle.ToIntPtr(stateHandle), 0, 0, 0, &queue);
            if (status != 0 || queue == 0)
            {
                diagnosticHandler?.Invoke($"AudioQueueNewOutput failed with OSStatus {status}; falling back to NullAudioOutput.");
                stateHandle.Free();
                return false;
            }

            state.EnqueueBuffer = enqueueBuffer;
            const uint bufferBytes = BufferFrames * 8u;
            for (var i = 0; i < BufferCount; i++)
            {
                nint bufferPtr = 0;
                status = allocBuffer(queue, bufferBytes, &bufferPtr);
                if (status != 0 || bufferPtr == 0)
                {
                    diagnosticHandler?.Invoke($"AudioQueueAllocateBuffer failed with OSStatus {status}.");
                    disposeQueue(queue, 1);
                    stateHandle.Free();
                    return false;
                }

                var buffer = (AudioQueueBuffer*)bufferPtr;
                buffer->AudioDataByteSize = bufferBytes;
                mixer.Render(new Span<float>((void*)buffer->AudioData, BufferFrames * 2));
                status = enqueueBuffer(queue, bufferPtr, 0, 0);
                if (status != 0)
                {
                    diagnosticHandler?.Invoke($"AudioQueueEnqueueBuffer failed with OSStatus {status}.");
                    disposeQueue(queue, 1);
                    stateHandle.Free();
                    return false;
                }
            }

            var wrapper = new CoreAudioOutput(mixer, queue, stateHandle, enqueueBuffer, stopQueue, disposeQueue);
            state.Owner = wrapper;

            status = startQueue(queue, 0);
            if (status != 0)
            {
                diagnosticHandler?.Invoke($"AudioQueueStart failed with OSStatus {status}; falling back to NullAudioOutput.");
                wrapper.Dispose();
                return false;
            }

            output = wrapper;
            return true;
        }
        catch (Exception ex)
        {
            diagnosticHandler?.Invoke($"CoreAudio initialization failed ({ex.Message}); falling back to NullAudioOutput.");
            if (queue != 0)
                disposeQueue(queue, 1);
            if (stateHandle.IsAllocated)
                stateHandle.Free();
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _stopping = true;
        _active = false;

        if (_queue != 0)
        {
            _stopQueue(_queue, 1);
            _disposeQueue(_queue, 1);
        }

        if (_selfHandle.IsAllocated)
            _selfHandle.Free();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnBufferCompleted(nint userData, nint queue, nint bufferPtr)
    {
        if (userData == 0 || bufferPtr == 0)
            return;

        var handle = GCHandle.FromIntPtr(userData);
        if (handle.Target is not CoreAudioState state)
            return;
        if (state.Owner is { _stopping: true })
            return;

        var buffer = (AudioQueueBuffer*)bufferPtr;
        var byteSize = buffer->AudioDataBytesCapacity;
        buffer->AudioDataByteSize = byteSize;
        var sampleCount = (int)(byteSize / sizeof(float));
        state.Mixer.Render(new Span<float>((void*)buffer->AudioData, sampleCount));
        state.EnqueueBuffer(queue, bufferPtr, 0, 0);
    }

    private sealed class CoreAudioState(AudioMixer mixer)
    {
        public readonly AudioMixer Mixer = mixer;
        public delegate* unmanaged[Cdecl]<nint, nint, uint, nint, int> EnqueueBuffer;
        public CoreAudioOutput? Owner;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioStreamBasicDescription
    {
        public double SampleRate;
        public uint FormatId;
        public uint FormatFlags;
        public uint BytesPerPacket;
        public uint FramesPerPacket;
        public uint BytesPerFrame;
        public uint ChannelsPerFrame;
        public uint BitsPerChannel;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioQueueBuffer
    {
        public uint AudioDataBytesCapacity;
        public nint AudioData;
        public uint AudioDataByteSize;
        public nint UserData;
        public uint PacketDescriptionCapacity;
        public nint PacketDescriptions;
        public uint PacketDescriptionCount;
    }
}
