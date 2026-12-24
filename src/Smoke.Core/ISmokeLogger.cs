namespace Smoke.Core;

public enum SmokeLogLevel { Trace, Debug, Info, Warning, Error }

/// <summary>Minimal AOT-friendly logging sink for engine modules and host applications.</summary>
public interface ISmokeLogger
{
    void Log(SmokeLogLevel level, string category, string message);
}

public sealed class NullSmokeLogger : ISmokeLogger
{
    public static NullSmokeLogger Instance { get; } = new();
    public void Log(SmokeLogLevel level, string category, string message) { }
}

public sealed class ConsoleSmokeLogger(SmokeLogLevel minimumLevel = SmokeLogLevel.Info) : ISmokeLogger
{
    public void Log(SmokeLogLevel level, string category, string message)
    {
        if (level < minimumLevel)
            return;
        var output = level >= SmokeLogLevel.Warning ? Console.Error : Console.Out;
        output.WriteLine($"[{level}] {category}: {message}");
    }
}
