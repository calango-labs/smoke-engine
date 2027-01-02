using System.Text.Json;

namespace Smoke.Cli;

/// <summary>Process exit codes shared by every command.</summary>
public static class ExitCodes
{
    public const int Success = 0;

    /// <summary>The command ran and the input did not pass. Includes required checks that were inconclusive.</summary>
    public const int Failed = 1;

    /// <summary>Invalid arguments or configuration, or a missing or malformed input.</summary>
    public const int InvalidArgumentsOrInput = 2;

    /// <summary>Unexpected operational failure or cancellation.</summary>
    public const int OperationalFailure = 3;

    /// <summary>The input is valid but uses something the engine does not support. Converting it can help.</summary>
    public const int Unsupported = 4;

    /// <summary>The exit code of a command that an exception ended.</summary>
    internal static int For(Exception exception) => exception switch
    {
        NotSupportedException => Unsupported,
        ArgumentException or FileNotFoundException or DirectoryNotFoundException or InvalidDataException or JsonException => InvalidArgumentsOrInput,
        _ => OperationalFailure
    };
}
