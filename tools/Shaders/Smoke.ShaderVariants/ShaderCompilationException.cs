namespace Smoke.ShaderVariants;

/// <summary>A shader compiler rejected the source of a variant.</summary>
public sealed class ShaderCompilationException(string message) : Exception(message);
