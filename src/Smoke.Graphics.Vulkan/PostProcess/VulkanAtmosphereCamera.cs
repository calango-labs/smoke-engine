using System.Numerics;

namespace Smoke.Graphics.Vulkan;

/// <summary>Camera of a frame in world metres. The focal scales ride in the w of <see cref="Right"/> and <see cref="Up"/>.</summary>
internal readonly record struct VulkanAtmosphereCamera(Vector3 Eye, Vector4 Right, Vector4 Up, Vector3 Forward);
