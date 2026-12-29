using Smoke.Diagnostics;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Smoke.Perf;

internal static class EnvironmentProbe
{
    public static PerformanceEnvironmentMetadata Capture(
        string graphicsBackend,
        string graphicsDevice,
        string graphicsDriverVersion,
        string resolution,
        string qualityPreset,
        bool? vSyncEnabled,
        float? renderScale,
        double? fixedFrequencyHz,
        int? workerCount,
        bool? vulkanValidationEnabled,
        string[] activeInstrumentation)
    {
        return new PerformanceEnvironmentMetadata(
            GitCommit: TryGetGitCommit(),
            BuildConfiguration: GetBuildConfiguration(),
            RuntimeDescription: RuntimeInformation.FrameworkDescription,
            SdkVersion: Environment.Version.ToString(),
            OsDescription: SanitizeOsDescription(),
            ProcessArchitecture: RuntimeInformation.ProcessArchitecture.ToString(),
            CpuDescription: GetCpuDescription(),
            LogicalCpuCount: Environment.ProcessorCount,
            GraphicsBackend: graphicsBackend,
            GraphicsDevice: graphicsDevice,
            GraphicsDriverVersion: graphicsDriverVersion,
            Resolution: resolution,
            QualityPreset: qualityPreset,
            VSyncEnabled: vSyncEnabled,
            RenderScale: renderScale,
            FixedFrequencyHz: fixedFrequencyHz,
            WorkerCount: workerCount,
            VulkanValidationEnabled: vulkanValidationEnabled,
            ActiveInstrumentation: activeInstrumentation);
    }

    private static string GetBuildConfiguration()
    {
#if DEBUG
        return "Debug";
#else
        return "Release";
#endif
    }

    private static string SanitizeOsDescription()
    {
        // RuntimeInformation.OSDescription does not include usernames or personal paths.
        return RuntimeInformation.OSDescription.Trim();
    }

    private static string GetCpuDescription()
    {
        var id = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER");
        if (!string.IsNullOrWhiteSpace(id))
            return id.Trim();
        return string.Create(CultureInfo.InvariantCulture, $"{RuntimeInformation.ProcessArchitecture} ({Environment.ProcessorCount} logical cores)");
    }

    private static string TryGetGitCommit()
    {
        try
        {
            var psi = new ProcessStartInfo("git", "rev-parse --short=12 HEAD")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc is null)
                return "unknown";
            var output = proc.StandardOutput.ReadToEnd().Trim();
            proc.WaitForExit(3000);
            if (proc.ExitCode == 0 && output.Length > 0)
                return output;
        }
        catch
        {
            // Ignore when git is unavailable or running outside a git repository.
        }
        return "unknown";
    }
}
