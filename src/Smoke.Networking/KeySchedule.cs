using System.Security.Cryptography;

namespace Smoke.Networking;

/// <summary>
/// The keys of one handshake, derived by both sides. The construction follows Noise NKpsk with TLS 1.3 style key
/// confirmation, and is described in docs/networking.md. Each method is called once, in the order listed.
/// </summary>
internal sealed class KeySchedule : IDisposable
{
    public const int KeySize = 32;
    public const int TagSize = 16;
    public const int NonceSize = 12;
    public const int HashSize = 32;
    public const int PublicKeySize = 64;

    private readonly byte[] _secret = new byte[HashSize];
    private readonly byte[] _transcript = new byte[HashSize];
    private readonly AesGcm _server;
    private readonly AesGcm _client;

    /// <param name="serverKey">The server's long-term public key, or empty when the client pins none.</param>
    /// <param name="hello">The client's whole hello with its cookie.</param>
    /// <param name="serverHello">The server's hello without its tag.</param>
    /// <param name="ephemeral">The agreement of the two ephemeral keys.</param>
    /// <param name="identity">The agreement with the server's long-term key, or empty when the client pins none.</param>
    public KeySchedule(ReadOnlySpan<byte> serverKey, ReadOnlySpan<byte> hello, ReadOnlySpan<byte> serverHello, ReadOnlySpan<byte> ephemeral,
        ReadOnlySpan<byte> identity)
    {
        Absorb("Smoke.Net handshake 1"u8, serverKey);
        Absorb(_transcript, hello);
        Absorb(_transcript, serverHello);

        Span<byte> material = stackalloc byte[2 * HashSize];
        ephemeral.CopyTo(material);
        identity.CopyTo(material[HashSize..]);
        HKDF.Extract(HashAlgorithmName.SHA256, material[..(HashSize + identity.Length)], _transcript, _secret);
        CryptographicOperations.ZeroMemory(material);

        _server = Cipher(_secret, "server handshake"u8);
        _client = Cipher(_secret, "client handshake"u8);
    }

    /// <summary>Confirms that the server derived the same keys from the same messages.</summary>
    public void SealServerHello(Span<byte> tag)
    {
        Seal(_server, 0, default, default, tag, _transcript);
        Absorb(_transcript, tag);
    }

    public bool VerifyServerHello(ReadOnlySpan<byte> tag)
    {
        if (!TryOpen(_server, 0, default, tag, default, _transcript))
            return false;
        Absorb(_transcript, tag);
        return true;
    }

    /// <summary>Encrypts the credential. The output is the ciphertext and its tag.</summary>
    public void SealCredential(ReadOnlySpan<byte> header, ReadOnlySpan<byte> credential, Span<byte> output)
    {
        Span<byte> associated = stackalloc byte[HashSize + Wire.AuthHeaderSize];
        Associate(header, associated);
        Seal(_client, 0, credential, output[..credential.Length], output[credential.Length..], associated);
    }

    public bool TryOpenCredential(ReadOnlySpan<byte> header, ReadOnlySpan<byte> sealedCredential, Span<byte> credential)
    {
        Span<byte> associated = stackalloc byte[HashSize + Wire.AuthHeaderSize];
        Associate(header, associated);
        return TryOpen(_client, 0, sealedCredential[..^TagSize], sealedCredential[^TagSize..], credential, associated);
    }

    /// <summary>A refusal that only the peer of this handshake could have sent.</summary>
    public void SealRefusal(byte reason, Span<byte> tag)
    {
        Span<byte> associated = stackalloc byte[HashSize + 1];
        _transcript.CopyTo(associated);
        associated[HashSize] = reason;
        Seal(_server, 1, default, default, tag, associated);
    }

    public bool VerifyRefusal(byte reason, ReadOnlySpan<byte> tag)
    {
        Span<byte> associated = stackalloc byte[HashSize + 1];
        _transcript.CopyTo(associated);
        associated[HashSize] = reason;
        return TryOpen(_server, 1, default, tag, default, associated);
    }

    /// <summary>The connection's keys, bound to the whole handshake and the client's secret.</summary>
    /// <param name="auth">The client's authentication message up to the end of the sealed credential.</param>
    /// <param name="secret">The client's secret, all zero when it has none.</param>
    /// <param name="isServer">Which direction this side sends in.</param>
    /// <param name="transcript">The final transcript hash, which the client's proof covers.</param>
    public SecureChannel Derive(ReadOnlySpan<byte> auth, ReadOnlySpan<byte> secret, bool isServer, Span<byte> transcript)
    {
        // Leaves the transcript as it was, so that a refusal can still be sealed.
        Hash(_transcript, auth, transcript);
        Span<byte> material = stackalloc byte[HashSize + ConnectCredentials.SecretSize];
        _secret.CopyTo(material);
        secret.CopyTo(material[HashSize..]);
        Span<byte> master = stackalloc byte[HashSize];
        HKDF.Extract(HashAlgorithmName.SHA256, material, transcript, master);
        var toServer = Cipher(master, "client to server"u8);
        var toClient = Cipher(master, "server to client"u8);
        CryptographicOperations.ZeroMemory(material);
        CryptographicOperations.ZeroMemory(master);
        return isServer ? new SecureChannel(toClient, toServer) : new SecureChannel(toServer, toClient);
    }

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(_secret);
        _server.Dispose();
        _client.Dispose();
    }

    public static void WritePublicKey(ECDiffieHellman key, Span<byte> destination)
    {
        var point = key.ExportParameters(false).Q;
        point.X.CopyTo(destination);
        point.Y.CopyTo(destination[(PublicKeySize / 2)..]);
    }

    /// <exception cref="CryptographicException">The bytes are not a point on the curve.</exception>
    public static ECDiffieHellman ReadPublicKey(ReadOnlySpan<byte> data)
    {
        var parameters = new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = data[..(PublicKeySize / 2)].ToArray(), Y = data[(PublicKeySize / 2)..].ToArray() },
        };
        try
        {
            return ECDiffieHellman.Create(parameters);
        }
        catch (PlatformNotSupportedException error)
        {
            // Windows reports a point off the curve this way.
            throw new CryptographicException("The bytes are not a point on the curve.", error);
        }
    }

    /// <summary>The SHA-256 of the shared point's X coordinate.</summary>
    public static byte[] Agree(ECDiffieHellman key, ECDiffieHellmanPublicKey peer) =>
        key.DeriveKeyFromHash(peer, HashAlgorithmName.SHA256);

    private void Absorb(ReadOnlySpan<byte> first, ReadOnlySpan<byte> second) => Hash(first, second, _transcript);

    private static void Hash(ReadOnlySpan<byte> first, ReadOnlySpan<byte> second, Span<byte> destination)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(first);
        hash.AppendData(second);
        hash.GetHashAndReset(destination);
    }

    private void Associate(ReadOnlySpan<byte> header, Span<byte> associated)
    {
        _transcript.CopyTo(associated);
        header.CopyTo(associated[HashSize..]);
    }

    private static AesGcm Cipher(ReadOnlySpan<byte> secret, ReadOnlySpan<byte> label)
    {
        Span<byte> key = stackalloc byte[KeySize];
        HKDF.Expand(HashAlgorithmName.SHA256, secret, key, label);
        var cipher = new AesGcm(key, TagSize);
        CryptographicOperations.ZeroMemory(key);
        return cipher;
    }

    private static void Seal(AesGcm cipher, ulong counter, ReadOnlySpan<byte> plaintext, Span<byte> ciphertext,
        Span<byte> tag, ReadOnlySpan<byte> associated)
    {
        Span<byte> nonce = stackalloc byte[NonceSize];
        SecureChannel.WriteNonce(nonce, counter);
        cipher.Encrypt(nonce, plaintext, ciphertext, tag, associated);
    }

    private static bool TryOpen(AesGcm cipher, ulong counter, ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> tag,
        Span<byte> plaintext, ReadOnlySpan<byte> associated)
    {
        Span<byte> nonce = stackalloc byte[NonceSize];
        SecureChannel.WriteNonce(nonce, counter);
        try
        {
            cipher.Decrypt(nonce, ciphertext, tag, plaintext, associated);
            return true;
        }
        catch (AuthenticationTagMismatchException)
        {
            return false;
        }
    }
}
