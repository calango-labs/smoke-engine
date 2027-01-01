using System.Security.Cryptography;

namespace Smoke.Networking;

/// <summary>
/// AES-256-GCM in both directions of a connection. A datagram is a type (u8), a counter (u64), the ciphertext and a tag.
/// The nonce is the counter, which only grows, and the type and counter are authenticated. A counter is accepted once.
/// </summary>
internal sealed class SecureChannel : IDisposable
{
    /// <summary>How far behind the newest counter a datagram may arrive.</summary>
    public const int ReplayWindow = 1024;

    /// <summary>Failed decryptions after which the rest of an update's datagrams are dropped unread.</summary>
    public const int MaxFailuresPerUpdate = 64;

    private readonly AesGcm _send;
    private readonly AesGcm _receive;
    private readonly ulong[] _seen = new ulong[ReplayWindow / 64];
    private ulong _next;
    private ulong _newest;
    private int _failures;
    private bool _disposed;

    public SecureChannel(AesGcm send, AesGcm receive)
    {
        _send = send;
        _receive = receive;
    }

    /// <summary>Writes a datagram that holds the payload and returns its length, or zero once disposed.</summary>
    public int Seal(byte type, ReadOnlySpan<byte> payload, Span<byte> datagram)
    {
        if (_disposed)
            return 0;
        var length = Wire.Overhead + payload.Length;
        var counter = _next++;
        datagram[0] = type;
        Wire.WriteU64(datagram, 1, counter);
        Span<byte> nonce = stackalloc byte[KeySchedule.NonceSize];
        WriteNonce(nonce, counter);
        _send.Encrypt(nonce, payload, datagram.Slice(Wire.HeaderSize, payload.Length),
            datagram.Slice(length - KeySchedule.TagSize, KeySchedule.TagSize), datagram[..Wire.HeaderSize]);
        return length;
    }

    /// <summary>Decrypts a datagram. False for one that is forged, damaged or already received.</summary>
    public bool TryOpen(ReadOnlySpan<byte> datagram, Span<byte> payload, out ulong counter, out int length)
    {
        counter = 0;
        length = datagram.Length - Wire.Overhead;
        if (_disposed || length < 0 || length > payload.Length || _failures >= MaxFailuresPerUpdate)
            return false;
        counter = Wire.ReadU64(datagram, 1);
        if (!IsNew(counter))
            return false;
        Span<byte> nonce = stackalloc byte[KeySchedule.NonceSize];
        WriteNonce(nonce, counter);
        try
        {
            _receive.Decrypt(nonce, datagram.Slice(Wire.HeaderSize, length), datagram[^KeySchedule.TagSize..],
                payload[..length], datagram[..Wire.HeaderSize]);
        }
        catch (AuthenticationTagMismatchException)
        {
            _failures++;
            return false;
        }
        Mark(counter);
        return true;
    }

    /// <summary>Starts the failure allowance of a new update.</summary>
    public void ResetFailures() => _failures = 0;

    /// <summary>The client's proof that it derived the keys. It takes the first counter.</summary>
    public void SealProof(ReadOnlySpan<byte> transcript, Span<byte> tag)
    {
        Span<byte> nonce = stackalloc byte[KeySchedule.NonceSize];
        WriteNonce(nonce, _next++);
        _send.Encrypt(nonce, default, default, tag, transcript);
    }

    public bool VerifyProof(ReadOnlySpan<byte> transcript, ReadOnlySpan<byte> tag)
    {
        Span<byte> nonce = stackalloc byte[KeySchedule.NonceSize];
        WriteNonce(nonce, 0);
        try
        {
            _receive.Decrypt(nonce, default, tag, default, transcript);
        }
        catch (AuthenticationTagMismatchException)
        {
            return false;
        }
        Mark(0);
        return true;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _send.Dispose();
        _receive.Dispose();
    }

    public static void WriteNonce(Span<byte> nonce, ulong counter)
    {
        nonce.Clear();
        Wire.WriteU64(nonce, KeySchedule.NonceSize - sizeof(ulong), counter);
    }

    // The window is a ring of bits, indexed by the counter.
    private bool IsNew(ulong counter) => counter > _newest ||
        _newest - counter < ReplayWindow && (_seen[(int)(counter % ReplayWindow / 64)] & 1UL << (int)(counter % 64)) == 0;

    private void Mark(ulong counter)
    {
        if (counter > _newest)
        {
            if (counter - _newest >= ReplayWindow)
                Array.Clear(_seen);
            else
                for (var skipped = _newest + 1; skipped <= counter; skipped++)
                    _seen[(int)(skipped % ReplayWindow / 64)] &= ~(1UL << (int)(skipped % 64));
            _newest = counter;
        }
        _seen[(int)(counter % ReplayWindow / 64)] |= 1UL << (int)(counter % 64);
    }
}
