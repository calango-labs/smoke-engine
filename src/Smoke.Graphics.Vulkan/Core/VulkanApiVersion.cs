using Silk.NET.Vulkan;

namespace Smoke.Graphics.Vulkan;

/// <summary>Vulkan API version policy shared by the renderer and the device probe.</summary>
/// <remarks>
/// The instance requests <see cref="Target"/> when the loader reports it and <see cref="Floor"/> otherwise. The version
/// the renderer may rely on is the minimum of the requested version, the loader version and the selected device's
/// version. The renderer skips devices below <see cref="Floor"/>. Setting <see cref="OverrideVariable"/> to <c>1.3</c> caps the
/// request so the floor path can be exercised on an adapter that supports the target.
/// </remarks>
internal static class VulkanApiVersion
{
    public const string OverrideVariable = "SMOKE_VULKAN_API_VERSION";
    public static readonly Version Floor = new(1, 3);
    public static readonly Version Target = new(1, 4);

    public static uint Pack(Version version) => ((uint)version.Major << 22) | ((uint)version.Minor << 12);

    public static Version Unpack(uint packed) => new((int)((packed >> 22) & 0x7f), (int)((packed >> 12) & 0x3ff));

    /// <summary>Returns the instance-level version the loader supports. A Vulkan 1.0 loader lacks the query.</summary>
    public static unsafe Version GetLoaderVersion(Vk vk)
    {
        uint packed = 0;
        try
        {
            if (vk.EnumerateInstanceVersion(&packed) != Result.Success)
                return new Version(1, 0);
        }
        catch (EntryPointNotFoundException)
        {
            return new Version(1, 0);
        }
        return Unpack(packed);
    }

    /// <summary>Chooses the <c>VkApplicationInfo.apiVersion</c> for a new instance.</summary>
    public static Version SelectInstanceVersion(Version loaderVersion)
    {
        var requested = loaderVersion >= Target ? Target : Floor;
        var cap = ReadOverride();
        return cap is not null && cap < requested ? cap : requested;
    }

    /// <summary>Computes the version usable with a device. Callers skip devices below <see cref="Floor"/>.</summary>
    public static Version Negotiate(Version requested, Version loaderVersion, Version deviceVersion) =>
        Min(Min(requested, loaderVersion), deviceVersion);

    private static Version Min(Version left, Version right) => left <= right ? left : right;

    private static Version? ReadOverride()
    {
        var value = Environment.GetEnvironmentVariable(OverrideVariable);
        if (string.IsNullOrWhiteSpace(value))
            return null;
        if (Version.TryParse(value.Trim(), out var parsed) && parsed.Build < 0 && parsed >= Floor && parsed <= Target)
            return parsed;
        throw new InvalidOperationException(
            $"{OverrideVariable}='{value}' is invalid. Use a major.minor version from {Floor} to {Target}.");
    }
}
