namespace PulseForge.Models;

public enum StressProfile
{
    Campaign,
    TransientHammer,
    CoreVector,
    CoreSweep,
    CacheCoherency,
    MemoryController,
    ShaderCompile
}

public enum SimdMode
{
    Auto,
    Avx2,
    Avx512
}

public sealed record StressSettings(
    StressProfile Profile,
    SimdMode Simd,
    int WorkerCount,
    int MemoryMiB,
    int Intensity,
    TimeSpan Duration,
    double ThermalLimitC,
    int PulseMilliseconds);

public sealed record EngineSnapshot(
    TimeSpan Elapsed,
    double Progress,
    int Cycle,
    long Operations,
    long BytesTouched,
    long VerifiedBytes,
    int ActiveWorkers,
    int ErrorCount,
    string Phase,
    string SimdPath);

public sealed record StressFault(
    DateTimeOffset Timestamp,
    int Worker,
    string Kernel,
    nuint Offset,
    ulong Expected,
    ulong Actual,
    string Message);

public sealed record PhaseScore(string Phase, double RawScore, string Unit, double PulseMark,
    double SpreadPercent, bool Valid, int Samples);

public enum RunState { Idle, Running, Stopping, Passed, Failed, Aborted }
