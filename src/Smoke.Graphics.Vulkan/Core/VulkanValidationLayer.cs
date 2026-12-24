using Silk.NET.Core.Contexts;
using Silk.NET.Vulkan;
using Silk.NET.Vulkan.Extensions.EXT;
using System.Runtime.InteropServices;

namespace Smoke.Graphics.Vulkan;

/// <summary>
/// Manages Khronos validation layer discovery, load probing, and <c>VK_EXT_debug_utils</c> messenger lifecycle.
/// </summary>
internal sealed unsafe class VulkanValidationLayer(bool? validationRequest, Action<string> onMessage)
{
    public const string LayerName = "VK_LAYER_KHRONOS_validation";
    public const string DebugUtilsExtension = "VK_EXT_debug_utils";

    private static readonly DebugUtilsMessengerCallbackFunctionEXT NativeCallback = OnNativeMessage;
    private GCHandle _callbackHandle;
    private ExtDebugUtils? _debugUtilsApi;
    private DebugUtilsMessengerEXT _messenger;

    public bool ValidationEnabled { get; private set; }
    public bool DebugUtilsEnabled { get; private set; }

    public bool PrepareForInstance(Vk vk)
    {
        var enabled = ResolveValidation(out var requested) && HasValidationLayer(vk, requested) && CanLoadValidationLayer(vk, requested);
        ValidationEnabled = enabled;
        DebugUtilsEnabled = enabled && VulkanInstanceExtensions.IsAvailable(vk, DebugUtilsExtension);
        if (!_callbackHandle.IsAllocated)
            _callbackHandle = GCHandle.Alloc(this);
        return enabled;
    }

    public DebugUtilsMessengerCreateInfoEXT CreateMessengerInfo() => new()
    {
        SType = StructureType.DebugUtilsMessengerCreateInfoExt,
        MessageSeverity = DebugUtilsMessageSeverityFlagsEXT.WarningBitExt | DebugUtilsMessageSeverityFlagsEXT.ErrorBitExt,
        MessageType = DebugUtilsMessageTypeFlagsEXT.GeneralBitExt | DebugUtilsMessageTypeFlagsEXT.ValidationBitExt | DebugUtilsMessageTypeFlagsEXT.PerformanceBitExt,
        PfnUserCallback = NativeCallback,
        PUserData = (void*)GCHandle.ToIntPtr(_callbackHandle)
    };

    public void AttachMessenger(INativeContext instanceContext, Instance instance)
    {
        if (!DebugUtilsEnabled)
            return;

        _debugUtilsApi = new ExtDebugUtils(instanceContext);
        var createInfo = CreateMessengerInfo();
        VulkanResult.EnsureSuccess(
            _debugUtilsApi.CreateDebugUtilsMessenger(instance, &createInfo, null, out _messenger),
            "vkCreateDebugUtilsMessengerEXT");
    }

    public void ReleaseHandleOnFailure()
    {
        if (_callbackHandle.IsAllocated)
            _callbackHandle.Free();
    }

    public void Destroy(Instance instance)
    {
        if (instance.Handle != 0 && _messenger.Handle != 0)
            _debugUtilsApi?.DestroyDebugUtilsMessenger(instance, _messenger, null);
        _messenger = default;
        if (_callbackHandle.IsAllocated)
            _callbackHandle.Free();
        _debugUtilsApi?.Dispose();
        _debugUtilsApi = null;
    }

    private bool ResolveValidation(out bool requested)
    {
        var choice = validationRequest;
        if (choice is null)
        {
            var text = Environment.GetEnvironmentVariable(VulkanViewportRenderer.ValidationEnvironmentVariable)?.Trim();
            if (string.Equals(text, "1", StringComparison.Ordinal) || string.Equals(text, "true", StringComparison.OrdinalIgnoreCase))
                choice = true;
            else if (string.Equals(text, "0", StringComparison.Ordinal) || string.Equals(text, "false", StringComparison.OrdinalIgnoreCase))
                choice = false;
        }
        requested = choice == true;
#if DEBUG
        return choice ?? true;
#else
        return choice ?? false;
#endif
    }

    private bool CanLoadValidationLayer(Vk vk, bool requested)
    {
        List<string> extensionNames = [];
        var flags = VulkanInstanceExtensions.AddPortability(vk, extensionNames);
        using var extensions = new Utf8NameList(extensionNames);
        using var layers = new Utf8NameList([LayerName]);
        var appInfo = new ApplicationInfo { SType = StructureType.ApplicationInfo, ApiVersion = VulkanApiVersion.Pack(VulkanApiVersion.Floor) };
        var createInfo = new InstanceCreateInfo
        {
            SType = StructureType.InstanceCreateInfo,
            Flags = flags,
            PApplicationInfo = &appInfo,
            EnabledExtensionCount = extensions.Count,
            PpEnabledExtensionNames = extensions.Pointer,
            EnabledLayerCount = layers.Count,
            PpEnabledLayerNames = layers.Pointer
        };
        var result = vk.CreateInstance(&createInfo, null, out var probe);
        if (result == Result.Success)
        {
            vk.DestroyInstance(probe, null);
            return true;
        }
        if (result != Result.ErrorLayerNotPresent)
            return true;

        if (requested)
        {
            onMessage($"Vulkan validation layer unavailable: {LayerName} is listed by the loader but " +
                $"its library could not be loaded (vkCreateInstance returned {result}). Continuing without validation. On macOS, set " +
                "VK_LAYER_PATH to a manifest with an absolute library path, as tools/validate-macos.sh does.");
        }
        return false;
    }

    private bool HasValidationLayer(Vk vk, bool requested)
    {
        if (FindValidationLayer(vk))
            return true;
        if (requested)
        {
            onMessage($"Vulkan validation layer unavailable: {LayerName} was requested but the loader " +
                "does not list it. Continuing without validation. Install the Vulkan SDK or the Khronos validation layers " +
                "(macOS: brew install vulkan-validationlayers, with VK_LAYER_PATH set as tools/validate-macos.sh does).");
        }
        return false;
    }

    private static bool FindValidationLayer(Vk vk)
    {
        uint count = 0;
        if (vk.EnumerateInstanceLayerProperties(&count, null) != Result.Success || count == 0)
            return false;
        var properties = new LayerProperties[count];
        fixed (LayerProperties* pointer = properties)
        {
            if (vk.EnumerateInstanceLayerProperties(&count, pointer) != Result.Success)
                return false;
            for (var index = 0; index < count; index++)
            {
                byte* name = pointer[index].LayerName;
                if (string.Equals(Marshal.PtrToStringUTF8((nint)name), LayerName, StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }

    private static uint OnNativeMessage(
        DebugUtilsMessageSeverityFlagsEXT severity,
        DebugUtilsMessageTypeFlagsEXT type,
        DebugUtilsMessengerCallbackDataEXT* callbackData,
        void* userData)
    {
        try
        {
            var handle = GCHandle.FromIntPtr((nint)userData);
            if (handle.Target is VulkanValidationLayer layer)
            {
                var level = (severity & DebugUtilsMessageSeverityFlagsEXT.ErrorBitExt) != 0 ? "ERROR" : "WARNING";
                var message = Marshal.PtrToStringUTF8((nint)callbackData->PMessage) ?? "Vulkan validation message (empty).";
                layer.Emit($"Vulkan {level}: {message}");
            }
        }
        catch
        {
            // Exceptions must never cross the native Vulkan callback boundary.
        }

        return 0;
    }

    private void Emit(string message) => onMessage(message);
}
