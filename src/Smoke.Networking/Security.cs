using System.Security.Cryptography;

namespace Smoke.Networking;

/// <summary>What a client proves when it connects, and whom it expects to reach. All parts are optional.</summary>
/// <remarks><see cref="NetworkClient"/> copies what it needs, so the caller can clear the arrays after connecting.</remarks>
public sealed class ConnectCredentials
{
    /// <summary>The most bytes <see cref="Data"/> holds.</summary>
    public const int MaxDataSize = 1024;

    /// <summary>The size of <see cref="Secret"/>.</summary>
    public const int SecretSize = 32;

    /// <summary>The bytes the server's <see cref="INetworkAuthenticator"/> receives, sent encrypted.</summary>
    public ReadOnlyMemory<byte> Data { get; init; }

    /// <summary>
    /// A random key of <see cref="SecretSize"/> bytes that the server also learns from <see cref="Data"/>. It is never
    /// sent. A connection succeeds only when both sides hold the same one. Empty when there is none. Never use a password:
    /// an impostor can test guesses at a weak value.
    /// </summary>
    public ReadOnlyMemory<byte> Secret { get; init; }

    /// <summary>
    /// The server's <see cref="NetworkServerKey.PublicKey"/>. The connection then fails unless the server holds the
    /// private key. Empty to accept whoever answers.
    /// </summary>
    public ReadOnlyMemory<byte> ServerPublicKey { get; init; }
}

/// <summary>Who a connected client is, as the server's <see cref="INetworkAuthenticator"/> established.</summary>
/// <param name="Id">The game's player identifier.</param>
/// <param name="Data">Anything else the authenticator vouches for.</param>
public readonly record struct NetworkPlayer(ulong Id, ReadOnlyMemory<byte> Data);

/// <summary>Decides which clients a <see cref="NetworkServer"/> accepts.</summary>
/// <remarks>
/// The server calls it on its own thread during <see cref="NetworkServer.Update"/>, so it must not block. The
/// credential bytes come from an untrusted client.
/// </remarks>
public interface INetworkAuthenticator
{
    /// <summary>Checks a credential. It must not record that the credential was used.</summary>
    /// <param name="credential">The client's <see cref="ConnectCredentials.Data"/>, at most 1024 bytes.</param>
    /// <param name="secret">
    /// <see cref="ConnectCredentials.SecretSize"/> zero bytes. Write the client's <see cref="ConnectCredentials.Secret"/>
    /// here, or leave them when the client has none.
    /// </param>
    /// <param name="player">Who the client is.</param>
    /// <returns>False to refuse the client.</returns>
    bool TryAuthenticate(ReadOnlySpan<byte> credential, Span<byte> secret, out NetworkPlayer player);

    /// <summary>
    /// Admits a client that passed <see cref="TryAuthenticate"/> and proved that it holds the secret. A credential that
    /// may be used only once is recorded here.
    /// </summary>
    /// <returns>False to refuse the client.</returns>
    bool Admit(ReadOnlySpan<byte> credential) => true;
}

/// <summary>A server's long-term P-256 key. Clients that know its public part detect an impostor.</summary>
/// <remarks>The caller disposes it, after every server that uses it.</remarks>
public sealed class NetworkServerKey : IDisposable
{
    /// <summary>The size of <see cref="PublicKey"/>.</summary>
    public const int PublicKeySize = KeySchedule.PublicKeySize;

    private readonly ECDiffieHellman _key;

    private NetworkServerKey(ECDiffieHellman key)
    {
        _key = key;
        var publicKey = new byte[PublicKeySize];
        KeySchedule.WritePublicKey(key, publicKey);
        PublicKey = publicKey;
    }

    /// <summary>The point to give to clients: X then Y, 32 bytes each.</summary>
    public ReadOnlyMemory<byte> PublicKey { get; }

    public static NetworkServerKey Create() => new(ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256));

    /// <summary>Reads a key written by <see cref="ExportPkcs8"/>.</summary>
    /// <exception cref="CryptographicException">The bytes are not a P-256 private key.</exception>
    public static NetworkServerKey ImportPkcs8(ReadOnlySpan<byte> data)
    {
        var key = ECDiffieHellman.Create();
        try
        {
            key.ImportPkcs8PrivateKey(data, out _);
            var curve = key.ExportParameters(false).Curve.Oid;
            if (key.KeySize != 256 || curve.Value != ECCurve.NamedCurves.nistP256.Oid.Value &&
                curve.FriendlyName is not ("nistP256" or "ECDH_P256" or "prime256v1"))
                throw new CryptographicException("The key is not a P-256 key.");
            return new NetworkServerKey(key);
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    /// <summary>The private key, unencrypted. Store it as a secret.</summary>
    public byte[] ExportPkcs8() => _key.ExportPkcs8PrivateKey();

    public void Dispose() => _key.Dispose();

    internal byte[] Agree(ECDiffieHellmanPublicKey peer) => KeySchedule.Agree(_key, peer);
}
