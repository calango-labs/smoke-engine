using Smoke.Diagnostics;
using System.Diagnostics;
using Microsoft.Win32;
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
            SdkVersion: BuildSdk.Version,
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
        if (OperatingSystem.IsWindows())
        {
            var name = Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0",
                "ProcessorNameString", null) as string;
            if (!string.IsNullOrWhiteSpace(name))
                return name.Trim();
        }
        if (OperatingSystem.IsLinux() && File.Exists("/proc/cpuinfo"))
        {
            foreach (var line in File.ReadLines("/proc/cpuinfo"))
            {
                var separator = line.IndexOf(':');
                if (separator > 0 && line[..separator].Trim() is "model name" or "Hardware")
                    return line[(separator + 1)..].Trim();
            }
        }
        if (OperatingSystem.IsMacOS())
            return ReadCommand("/usr/sbin/sysctl", "-n machdep.cpu.brand_string");
        return "unknown";
    }

    private static string TryGetGitCommit() => ReadCommand("git", "rev-parse --short=12 HEAD");

    private static string ReadCommand(string executable, string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo(executable, arguments)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc is null)
                return "unknown";
            if (!proc.WaitForExit(3000))
            {
                proc.Kill();
                return "unknown";
            }
            var output = proc.StandardOutput.ReadToEnd().Trim();
            if (proc.ExitCode == 0 && output.Length > 0)
                return output;
        }
        catch
        {
            // Metadata probes may be unavailable on restricted hosts.
        }
        return "unknown";
    }
}
