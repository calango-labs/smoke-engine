using System.Security.Cryptography;

namespace Smoke.Networking;

/// <summary>
/// Issues connect tokens. A backend that has authenticated a player issues one with a key it shares with the game server,
/// and gives the result to that player over an authenticated, encrypted channel such as HTTPS.
/// </summary>
/// <remarks>
/// A token is a format byte, a random identifier (16 bytes), an expiry (Unix milliseconds, i64) and, encrypted, the
/// player identifier (u64), the client's secret (32 bytes) and the user data. The key of each token is derived from the
/// shared key and the identifier. The protocol identifier is authenticated and not sent.
/// </remarks>
public static class ConnectToken
{
    /// <summary>The size of the key shared by the backend and the game server.</summary>
    public const int KeySize = 32;

    /// <summary>The most user data a token holds.</summary>
    public const int MaxUserDataSize = 512;

    private const byte Format = 1;
    private const int IdSize = 16;
    private const int HeaderSize = 1 + IdSize + sizeof(long);
    private const int ClaimsSize = sizeof(ulong) + ConnectCredentials.SecretSize;
    private const int MinSize = HeaderSize + ClaimsSize + KeySchedule.TagSize;

    /// <summary>Creates a token that one client can use once on one server before it expires.</summary>
    /// <param name="key">The shared key of <see cref="KeySize"/> random bytes. Give each game server its own.</param>
    /// <param name="protocolId">The game's <see cref="NetworkOptions.ProtocolId"/>.</param>
    /// <param name="playerId">Becomes <see cref="NetworkPlayer.Id"/>.</param>
    /// <param name="expires">When the server stops accepting the token. Keep it short, such as a minute ahead.</param>
    /// <param name="userData">Becomes <see cref="NetworkPlayer.Data"/>.</param>
    /// <param name="serverPublicKey">Copied to the result, to pin the server.</param>
    /// <returns>The credentials to pass to <see cref="NetworkClient"/>.</returns>
    public static ConnectCredentials Issue(ReadOnlySpan<byte> key, uint protocolId, ulong playerId, DateTimeOffset expires,
        ReadOnlySpan<byte> userData = default, ReadOnlyMemory<byte> serverPublicKey = default)
    {
        if (key.Length != KeySize)
            throw new ArgumentException($"The key must have {KeySize} bytes.", nameof(key));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(userData.Length, MaxUserDataSize, nameof(userData));

        var token = new byte[MinSize + userData.Length];
        token[0] = Format;
        RandomNumberGenerator.Fill(token.AsSpan(1, IdSize));
        Wire.WriteU64(token, 1 + IdSize, (ulong)expires.ToUnixTimeMilliseconds());
        var secret = RandomNumberGenerator.GetBytes(ConnectCredentials.SecretSize);

        var claims = new byte[ClaimsSize + userData.Length];
        Wire.WriteU64(claims, 0, playerId);
        secret.CopyTo(claims, sizeof(ulong));
        userData.CopyTo(claims.AsSpan(ClaimsSize));

        Span<byte> associated = stackalloc byte[HeaderSize + sizeof(uint)];
        Associate(token, protocolId, associated);
        using (var cipher = Cipher(key, token.AsSpan(1, IdSize)))
        {
            Span<byte> nonce = stackalloc byte[KeySchedule.NonceSize];
            nonce.Clear();
            cipher.Encrypt(nonce, claims, token.AsSpan(HeaderSize, claims.Length),
                token.AsSpan(HeaderSize + claims.Length), associated);
        }
        CryptographicOperations.ZeroMemory(claims);
        return new ConnectCredentials { Data = token, Secret = secret, ServerPublicKey = serverPublicKey };
    }

    internal static bool TryReadHeader(ReadOnlySpan<byte> token, out Guid id, out long expires)
    {
        var valid = token.Length is >= MinSize and <= MinSize + MaxUserDataSize && token[0] == Format;
        id = valid ? new Guid(token.Slice(1, IdSize)) : default;
        expires = valid ? (long)Wire.ReadU64(token, 1 + IdSize) : 0;
        return valid;
    }

    internal static bool TryOpen(ReadOnlySpan<byte> key, uint protocolId, ReadOnlySpan<byte> token, Span<byte> secret,
        out NetworkPlayer player)
    {
        player = default;
        var length = token.Length - HeaderSize - KeySchedule.TagSize;
        Span<byte> associated = stackalloc byte[HeaderSize + sizeof(uint)];
        Associate(token, protocolId, associated);
        Span<byte> claims = stackalloc byte[ClaimsSize + MaxUserDataSize];
        claims = claims[..length];
        Span<byte> nonce = stackalloc byte[KeySchedule.NonceSize];
        nonce.Clear();
        using var cipher = Cipher(key, token.Slice(1, IdSize));
        try
        {
            cipher.Decrypt(nonce, token.Slice(HeaderSize, length), token[(HeaderSize + length)..], claims, associated);
        }
        catch (AuthenticationTagMismatchException)
        {
            return false;
        }
        claims.Slice(sizeof(ulong), ConnectCredentials.SecretSize).CopyTo(secret);
        player = new NetworkPlayer(Wire.ReadU64(claims, 0), claims[ClaimsSize..].ToArray());
        CryptographicOperations.ZeroMemory(claims);
        return true;
    }

    private static void Associate(ReadOnlySpan<byte> token, uint protocolId, Span<byte> associated)
    {
        token[..HeaderSize].CopyTo(associated);
        Wire.WriteU32(associated, HeaderSize, protocolId);
    }

    private static AesGcm Cipher(ReadOnlySpan<byte> key, ReadOnlySpan<byte> id)
    {
        Span<byte> derived = stackalloc byte[KeySchedule.KeySize];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, key, derived, id, "Smoke.Net connect token 1"u8);
        var cipher = new AesGcm(derived, KeySchedule.TagSize);
        CryptographicOperations.ZeroMemory(derived);
        return cipher;
    }
}

/// <summary>Accepts the tokens of <see cref="ConnectToken.Issue"/>, each once.</summary>
/// <remarks>
/// It remembers the used tokens until they expire, up to a fixed number. While that memory is full it refuses new tokens.
/// A restart forgets them. It is not thread safe, so give each server thread its own instance and key.
/// </remarks>
public sealed class ConnectTokenAuthenticator : INetworkAuthenticator, IDisposable
{
    private readonly byte[] _key;
    private readonly uint _protocolId;
    private readonly int _capacity;
    private readonly TimeProvider _time;
    private readonly Dictionary<Guid, long> _used = [];
    private readonly List<Guid> _expired = [];
    private long _latest; // The clock never moves back here, so a forgotten token stays expired.
    private bool _disposed;

    /// <param name="key">The key the backend issues with. It is copied.</param>
    /// <param name="protocolId">The game's <see cref="NetworkOptions.ProtocolId"/>.</param>
    /// <param name="capacity">The most unexpired tokens remembered. Size it for the joins in one token lifetime.</param>
    /// <param name="time">The clock that expiry is checked against.</param>
    public ConnectTokenAuthenticator(ReadOnlySpan<byte> key, uint protocolId, int capacity = 4096, TimeProvider? time = null)
    {
        if (key.Length != ConnectToken.KeySize)
            throw new ArgumentException($"The key must have {ConnectToken.KeySize} bytes.", nameof(key));
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _key = key.ToArray();
        _protocolId = protocolId;
        _capacity = capacity;
        _time = time ?? TimeProvider.System;
    }

    public bool TryAuthenticate(ReadOnlySpan<byte> credential, Span<byte> secret, out NetworkPlayer player)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        player = default;
        return ConnectToken.TryReadHeader(credential, out var id, out var expires) && expires > Now() &&
            !_used.ContainsKey(id) && ConnectToken.TryOpen(_key, _protocolId, credential, secret, out player);
    }

    public bool Admit(ReadOnlySpan<byte> credential)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var now = Now();
        if (!ConnectToken.TryReadHeader(credential, out var id, out var expires) || expires <= now || _used.ContainsKey(id))
            return false;
        if (_used.Count >= _capacity)
        {
            foreach (var (used, until) in _used)
                if (until <= now)
                    _expired.Add(used);
            foreach (var used in _expired)
                _used.Remove(used);
            _expired.Clear();
            if (_used.Count >= _capacity)
                return false;
        }
        _used.Add(id, expires);
        return true;
    }

    /// <summary>Clears the key.</summary>
    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(_key);
        _disposed = true;
    }

    private long Now() => _latest = Math.Max(_latest, _time.GetUtcNow().ToUnixTimeMilliseconds());
}
