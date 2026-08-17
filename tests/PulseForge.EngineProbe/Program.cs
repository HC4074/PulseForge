using PulseForge.Models;
using PulseForge.Services;

Console.WriteLine($"AVX2={StressEngine.Avx2Available} AVX512={StressEngine.Avx512Available} Shader={StressEngine.ShaderCompilerAvailable}");
var simd = args.Contains("--avx2") ? SimdMode.Avx2 : SimdMode.Auto;
var profileArgs = args.Where(x => !x.StartsWith("--", StringComparison.Ordinal)).ToArray();
var profiles = profileArgs.Length == 0
    ? new[] { StressProfile.CoreVector, StressProfile.CoreSweep, StressProfile.CacheCoherency, StressProfile.MemoryController, StressProfile.TransientHammer, StressProfile.ShaderCompile }
    : profileArgs.Select(Enum.Parse<StressProfile>).ToArray();
foreach (var profile in profiles)
{
    if (profile == StressProfile.ShaderCompile && !StressEngine.ShaderCompilerAvailable) continue;
    using var engine = new StressEngine();
    StressFault? fault = null;
    engine.Fault += value => fault = value;
    engine.PhaseCompleted += value => Console.WriteLine($"  {value.Phase}: {value.RawScore:F2} {value.Unit}, spread {value.SpreadPercent:F1}%");
    var settings = new StressSettings(profile, simd, 2, 64, 80, TimeSpan.FromSeconds(3), 0, 8);
    var result = await engine.RunAsync(settings);
    Console.WriteLine($"{profile}: {result}{(fault is null ? string.Empty : $" — {fault.Message}")}");
    if (result != RunState.Passed) Environment.ExitCode = 1;
}
