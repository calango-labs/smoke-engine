using Silk.NET.Vulkan;
using System.Buffers.Binary;
using System.Security;
using System.Security.Cryptography;

namespace Smoke.Graphics.Vulkan;

/// <summary>Adapter and driver identity used to validate persisted Vulkan pipeline cache blobs.</summary>
internal readonly record struct VulkanPipelineCacheIdentity(
    uint VendorId,
    uint DeviceId,
    uint DriverVersion,
    uint ApiVersion,
    ulong PipelineCacheUuidLow,
    ulong PipelineCacheUuidHigh)
{
    public static unsafe VulkanPipelineCacheIdentity FromProperties(in PhysicalDeviceProperties properties)
    {
        var props = properties;
        var uuid = new ReadOnlySpan<byte>(props.PipelineCacheUuid, 16);
        return new VulkanPipelineCacheIdentity(
            props.VendorID,
            props.DeviceID,
            props.DriverVersion,
            props.ApiVersion,
            BinaryPrimitives.ReadUInt64LittleEndian(uuid[..8]),
            BinaryPrimitives.ReadUInt64LittleEndian(uuid[8..]));
    }
}

/// <summary>Pipeline cache load, persistence, and pipeline creation timing statistics for a renderer instance.</summary>
public readonly record struct VulkanPipelineCacheStats(
    bool LoadedFromDisk,
    int LoadedBytes,
    bool SavedToDisk,
    int SavedBytes,
    string? CachePath,
    long PipelineCreationTicks);

/// <summary>Reads and atomically persists driver-keyed Vulkan pipeline cache blobs with integrity verification.</summary>
internal static class VulkanPipelineCacheStore
{
    public const string DirectoryEnvironmentVariable = "SMOKE_PIPELINE_CACHE_DIR";
    internal const uint Magic = 0x43504D53u; // "SMPC" little-endian
    internal const uint FormatVersion = 1u;
    internal const int HeaderSize = 76;
    internal const int MaxCacheBytes = 64 * 1024 * 1024;

    public static string? ResolveDirectory(string? explicitDirectory, string? environmentValue = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitDirectory))
            return IsDisabledToken(explicitDirectory) ? null : explicitDirectory;

        var env = environmentValue ?? Environment.GetEnvironmentVariable(DirectoryEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(env))
            return IsDisabledToken(env) ? null : env;

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrWhiteSpace(localAppData) ? null : Path.Combine(localAppData, "Smoke", "pipeline-cache");
    }

    /// <summary>Each application has its own file. In a shared one every game would load the pipelines of all the others.</summary>
    public static string GetCacheFilePath(string directory, string application, in VulkanPipelineCacheIdentity identity)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(application);
        var name = string.Join("_", application.Split(Path.GetInvalidFileNameChars()));
        return Path.Combine(directory, $"{name}-vulkan-v{identity.VendorId:x4}-d{identity.DeviceId:x4}.smpc");
    }

    public static bool TryLoad(string filePath, in VulkanPipelineCacheIdentity expectedIdentity, out byte[] payload, out byte[] payloadHash)
    {
        payload = [];
        payloadHash = [];
        if (string.IsNullOrWhiteSpace(filePath))
            return false;

        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length < HeaderSize || info.Length > HeaderSize + MaxCacheBytes)
                return false;

            var fileBytes = File.ReadAllBytes(filePath);
            return TryDeserialize(fileBytes, in expectedIdentity, out payload, out payloadHash);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            payload = [];
            payloadHash = [];
            return false;
        }
    }

    internal static bool TryDeserialize(ReadOnlySpan<byte> fileBytes, in VulkanPipelineCacheIdentity expectedIdentity,
        out byte[] payload, out byte[] payloadHash)
    {
        payload = [];
        payloadHash = [];
        if (fileBytes.Length < HeaderSize)
            return false;

        var magic = BinaryPrimitives.ReadUInt32LittleEndian(fileBytes[0..4]);
        var version = BinaryPrimitives.ReadUInt32LittleEndian(fileBytes[4..8]);
        var vendorId = BinaryPrimitives.ReadUInt32LittleEndian(fileBytes[8..12]);
        var deviceId = BinaryPrimitives.ReadUInt32LittleEndian(fileBytes[12..16]);
        var driverVersion = BinaryPrimitives.ReadUInt32LittleEndian(fileBytes[16..20]);
        var apiVersion = BinaryPrimitives.ReadUInt32LittleEndian(fileBytes[20..24]);
        var uuidLow = BinaryPrimitives.ReadUInt64LittleEndian(fileBytes[24..32]);
        var uuidHigh = BinaryPrimitives.ReadUInt64LittleEndian(fileBytes[32..40]);
        var payloadLength = BinaryPrimitives.ReadInt32LittleEndian(fileBytes[40..44]);

        if (magic != Magic ||
            version != FormatVersion ||
            vendorId != expectedIdentity.VendorId ||
            deviceId != expectedIdentity.DeviceId ||
            driverVersion != expectedIdentity.DriverVersion ||
            apiVersion != expectedIdentity.ApiVersion ||
            uuidLow != expectedIdentity.PipelineCacheUuidLow ||
            uuidHigh != expectedIdentity.PipelineCacheUuidHigh ||
            payloadLength <= 0 ||
            payloadLength > MaxCacheBytes ||
            fileBytes.Length != HeaderSize + payloadLength)
        {
            return false;
        }

        var expectedHash = fileBytes.Slice(44, SHA256.HashSizeInBytes);
        var payloadSpan = fileBytes.Slice(HeaderSize, payloadLength);
        Span<byte> actualHash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(payloadSpan, actualHash);
        if (!CryptographicOperations.FixedTimeEquals(expectedHash, actualHash))
            return false;

        payload = payloadSpan.ToArray();
        payloadHash = actualHash.ToArray();
        return true;
    }

    public static byte[] Serialize(in VulkanPipelineCacheIdentity identity, ReadOnlySpan<byte> payload, out byte[] payloadHash)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(payload.Length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(payload.Length, MaxCacheBytes);

        payloadHash = SHA256.HashData(payload);
        return SerializeWithHash(in identity, payload, payloadHash);
    }

    public static bool TrySave(string filePath, in VulkanPipelineCacheIdentity identity, ReadOnlySpan<byte> payload,
        ReadOnlySpan<byte> previousHash, out byte[] savedHash)
    {
        if (string.IsNullOrWhiteSpace(filePath) || payload.IsEmpty || payload.Length > MaxCacheBytes)
        {
            savedHash = [];
            return false;
        }

        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(payload, hash);
        if (previousHash.Length == SHA256.HashSizeInBytes && previousHash.SequenceEqual(hash))
        {
            savedHash = previousHash.ToArray();
            return false;
        }

        var bytes = SerializeWithHash(in identity, payload, hash);
        var tempPath = $"{filePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            var directory = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            File.WriteAllBytes(tempPath, bytes);
            File.Move(tempPath, filePath, overwrite: true);
            savedHash = hash.ToArray();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            TryDeleteQuietly(tempPath);
            savedHash = [];
            return false;
        }
    }

    private static byte[] SerializeWithHash(in VulkanPipelineCacheIdentity identity, ReadOnlySpan<byte> payload,
        ReadOnlySpan<byte> payloadHash)
    {
        var buffer = new byte[HeaderSize + payload.Length];
        var span = buffer.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(span[0..4], Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(span[4..8], FormatVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(span[8..12], identity.VendorId);
        BinaryPrimitives.WriteUInt32LittleEndian(span[12..16], identity.DeviceId);
        BinaryPrimitives.WriteUInt32LittleEndian(span[16..20], identity.DriverVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(span[20..24], identity.ApiVersion);
        BinaryPrimitives.WriteUInt64LittleEndian(span[24..32], identity.PipelineCacheUuidLow);
        BinaryPrimitives.WriteUInt64LittleEndian(span[32..40], identity.PipelineCacheUuidHigh);
        BinaryPrimitives.WriteInt32LittleEndian(span[40..44], payload.Length);
        payloadHash.CopyTo(span.Slice(44, SHA256.HashSizeInBytes));
        payload.CopyTo(span[HeaderSize..]);
        return buffer;
    }

    private static bool IsDisabledToken(string value)
    {
        var trimmed = value.AsSpan().Trim();
        return trimmed.Equals("off", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("0", StringComparison.Ordinal) ||
            trimmed.Equals("none", StringComparison.OrdinalIgnoreCase);
    }

    private static void TryDeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            // Best-effort cleanup of abandoned staging file.
        }
    }
}
