using PulseForge.Models;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace PulseForge.Services;

public sealed class StressEngine : IDisposable
{
    private CancellationTokenSource? _cts;
    private volatile PhaseKind _phase;
    private long _operations, _bytesTouched, _verifiedBytes, _scoreUnits;
    private int _errors, _activeWorkers, _cycle;
    private string _phaseName = "Ready";
    private readonly object _faultLock = new();
    private long[] _coherencyLines = [];
    private int _focusWorker;
    private int _workerCount;

    public event Action<EngineSnapshot>? Snapshot;
    public event Action<StressFault>? Fault;
    public event Action<PhaseScore>? PhaseCompleted;
    public event Action<RunState>? StateChanged;

    public bool IsRunning => _cts is not null;
    public static bool Avx2Available => Avx2.IsSupported;
    public static bool Avx512Available => Avx512F.IsSupported && Vector512.IsHardwareAccelerated;
    public static bool ShaderCompilerAvailable => ShaderCompiler.IsAvailable;

    public async Task<RunState> RunAsync(StressSettings settings)
    {
        if (_cts is not null) throw new InvalidOperationException("A stress campaign is already running.");
        Validate(settings);
        ResetCounters();
        using var cts = new CancellationTokenSource();
        _cts = cts;
        _coherencyLines = new long[Math.Max(64, settings.WorkerCount * 2)];
        _workerCount = settings.WorkerCount;
        RunJournal.Begin(settings);
        var token = cts.Token;
        StateChanged?.Invoke(RunState.Running);
        var sw = Stopwatch.StartNew();
        var workers = new Task[settings.WorkerCount];

        try
        {
            var bytesPerWorker = Math.Max(4 * 1024 * 1024, (long)settings.MemoryMiB * 1024 * 1024 / settings.WorkerCount);
            for (var i = 0; i < workers.Length; i++)
            {
                var workerId = i;
                workers[i] = Task.Factory.StartNew(() => WorkerLoop(workerId, bytesPerWorker, settings, token),
                    token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }

            var readyDeadline = Stopwatch.StartNew();
            while (Volatile.Read(ref _activeWorkers) < settings.WorkerCount)
            {
                if (Volatile.Read(ref _errors) > 0) throw new InvalidOperationException("A worker failed during memory preparation.");
                if (readyDeadline.Elapsed > TimeSpan.FromSeconds(60)) throw new TimeoutException("Stress memory preparation timed out.");
                await Task.Delay(25, token);
            }
            sw.Restart();

            var coordinator = CoordinatePhases(settings, sw, token);
            while (!coordinator.IsCompleted && !token.IsCancellationRequested)
            {
                await Task.Delay(200, CancellationToken.None);
                PublishSnapshot(settings, sw);
                if (Volatile.Read(ref _errors) > 0) cts.Cancel();
            }
            await coordinator;
            cts.Cancel();
            await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(8));
            PublishSnapshot(settings, sw, 1);
            var result = Volatile.Read(ref _errors) > 0 ? RunState.Failed : RunState.Passed;
            RunJournal.Complete(result);
            StateChanged?.Invoke(result);
            return result;
        }
        catch (OperationCanceledException)
        {
            try { await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(8)); } catch { }
            var result = Volatile.Read(ref _errors) > 0 ? RunState.Failed : RunState.Aborted;
            RunJournal.Complete(result);
            StateChanged?.Invoke(result);
            return result;
        }
        catch (Exception ex)
        {
            ReportFault(new StressFault(DateTimeOffset.Now, -1, _phaseName, 0, 0, 0, ex.Message));
            cts.Cancel();
            RunJournal.Complete(RunState.Failed);
            StateChanged?.Invoke(RunState.Failed);
            return RunState.Failed;
        }
        finally
        {
            _phase = PhaseKind.Stop;
            _cts = null;
        }
    }

    public void Stop()
    {
        StateChanged?.Invoke(RunState.Stopping);
        _cts?.Cancel();
    }

    private async Task CoordinatePhases(StressSettings settings, Stopwatch sw, CancellationToken token)
    {
        var phases = BuildPhasePlan(settings.Profile);
        var phaseIndex = 0;
        while (sw.Elapsed < settings.Duration)
        {
            token.ThrowIfCancellationRequested();
            var phase = phases[phaseIndex++ % phases.Length];
            if (phaseIndex % phases.Length == 1) Interlocked.Increment(ref _cycle);
            _phase = phase.Kind;
            _phaseName = phase.Name;
            RunJournal.MarkPhase(phase.Name);
            var remaining = settings.Duration - sw.Elapsed;
            var delay = remaining < phase.Duration ? remaining : phase.Duration;
            if (delay > TimeSpan.Zero) await MeasurePhase(phase, delay, token);
        }
        _phase = PhaseKind.Stop;
    }

    private async Task MeasurePhase(PhaseSpec phase, TimeSpan duration, CancellationToken token)
    {
        var timer = Stopwatch.StartNew();
        using var focusCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        var focusTask = phase.Kind == PhaseKind.CoreSweep ? RotateFocus(duration, focusCts.Token) : Task.CompletedTask;
        var warmup = TimeSpan.FromMilliseconds(Math.Min(1500, duration.TotalMilliseconds * 0.2));
        await Task.Delay(warmup, token);
        Interlocked.Exchange(ref _scoreUnits, 0);
        var samples = new List<double>();
        var last = 0L;
        var lastTime = timer.Elapsed;
        while (timer.Elapsed < duration)
        {
            var remaining = duration - timer.Elapsed;
            await Task.Delay(remaining < TimeSpan.FromSeconds(1) ? remaining : TimeSpan.FromSeconds(1), token);
            var now = timer.Elapsed;
            var current = Interlocked.Read(ref _scoreUnits);
            var seconds = (now - lastTime).TotalSeconds;
            if (seconds > 0.15) samples.Add((current - last) / seconds);
            last = current; lastTime = now;
        }
        focusCts.Cancel();
        try { await focusTask; } catch (OperationCanceledException) { }
        if (samples.Count == 0 || Volatile.Read(ref _errors) > 0) return;
        samples.Sort();
        var median = Median(samples);
        var deviations = samples.Select(x => Math.Abs(x - median)).OrderBy(x => x).ToList();
        var spread = median <= 0 ? 100 : Median(deviations) / median * 100;
        var (raw, unit, baseline) = phase.Kind switch
        {
            PhaseKind.VectorDense or PhaseKind.Transient => (median / 1e9, "Gop/s", 100.0),
            PhaseKind.CoreSweep => (median / 1e9, "Gop/s", 100.0),
            PhaseKind.CacheRelay => (median / 1e9, "Gop/s", 0.25),
            PhaseKind.MemoryWeave or PhaseKind.MemoryInvert => (median / (1L << 30), "GiB/s", 25.0),
            PhaseKind.ShaderCompile => (median * 60, "pairs/min", 60.0),
            _ => (median, "units/s", 1.0)
        };
        PhaseCompleted?.Invoke(new PhaseScore(phase.Name, raw, unit, raw / baseline * 1000, spread, spread <= 5, samples.Count));
    }

    private async Task RotateFocus(TimeSpan duration, CancellationToken token)
    {
        var timer = Stopwatch.StartNew();
        var worker = 0;
        while (timer.Elapsed < duration)
        {
            Volatile.Write(ref _focusWorker, worker++ % Math.Max(1, _workerCount));
            await Task.Delay(250, token);
        }
    }

    private static double Median(IReadOnlyList<double> values) => values.Count == 0 ? 0 :
        values.Count % 2 == 0 ? (values[values.Count / 2 - 1] + values[values.Count / 2]) / 2 : values[values.Count / 2];

    private static PhaseSpec[] BuildPhasePlan(StressProfile profile) => profile switch
    {
        StressProfile.CoreVector => [new(PhaseKind.VectorDense, "VECTOR AVALANCHE", TimeSpan.FromSeconds(20))],
        StressProfile.CoreSweep => [new(PhaseKind.CoreSweep, "CORE SWEEP", TimeSpan.FromSeconds(20))],
        StressProfile.CacheCoherency => [new(PhaseKind.CacheRelay, "CACHE RELAY", TimeSpan.FromSeconds(20))],
        StressProfile.MemoryController => [new(PhaseKind.MemoryWeave, "MEMORY WEAVE", TimeSpan.FromSeconds(12)), new(PhaseKind.MemoryInvert, "ADDRESS INVERSION", TimeSpan.FromSeconds(12))],
        StressProfile.TransientHammer => [new(PhaseKind.Transient, "CLOCK EDGE", TimeSpan.FromSeconds(20))],
        StressProfile.ShaderCompile => [new(PhaseKind.ShaderCompile, "SHADER FORGE", TimeSpan.FromSeconds(20))],
        _ =>
        [
            new(PhaseKind.VectorDense, "VECTOR AVALANCHE", TimeSpan.FromSeconds(8)),
            new(PhaseKind.Transient, "CLOCK EDGE", TimeSpan.FromSeconds(8)),
            new(PhaseKind.CoreSweep, "CORE SWEEP", TimeSpan.FromSeconds(8)),
            new(PhaseKind.CacheRelay, "CACHE RELAY", TimeSpan.FromSeconds(7)),
            new(PhaseKind.MemoryWeave, "MEMORY WEAVE", TimeSpan.FromSeconds(9)),
            new(PhaseKind.ShaderCompile, "SHADER FORGE", TimeSpan.FromSeconds(8)),
            new(PhaseKind.MemoryInvert, "ADDRESS INVERSION", TimeSpan.FromSeconds(7))
        ]
    };

    private unsafe void WorkerLoop(int workerId, long requestedBytes, StressSettings settings, CancellationToken token)
    {
        var usableBytes = (nuint)Math.Max(2 * 1024 * 1024, requestedBytes / 2);
        usableBytes &= ~(nuint)63;
        var left = (ulong*)NativeMemory.AlignedAlloc(usableBytes, 64);
        var right = (ulong*)NativeMemory.AlignedAlloc(usableBytes, 64);
        if (left is null || right is null) throw new OutOfMemoryException("Could not reserve aligned stress memory.");
        var registered = false;
        try
        {
            var count = usableBytes / sizeof(ulong);
            Initialize(left, right, count, (ulong)(workerId + 1) * 0x9E3779B97F4A7C15UL);
            Thread.CurrentThread.Priority = ThreadPriority.AboveNormal;
            Interlocked.Increment(ref _activeWorkers);
            registered = true;
            var pass = 0UL;
            while (!token.IsCancellationRequested)
            {
                var phase = _phase;
                switch (phase)
                {
                    case PhaseKind.VectorDense: VectorPass(left, right, count, settings.Simd, workerId, pass++, token); break;
                    case PhaseKind.Transient:
                        VectorBurst(left, right, count, settings.Simd, workerId, pass++, settings.PulseMilliseconds, token);
                        break;
                    case PhaseKind.CoreSweep:
                        if (workerId == Volatile.Read(ref _focusWorker)) VectorBurst(left, right, count, settings.Simd, workerId, pass++, 6, token);
                        else Thread.Sleep(1);
                        break;
                    case PhaseKind.MemoryWeave: MemoryWeave(left, right, count, workerId, pass++, token); break;
                    case PhaseKind.MemoryInvert: MemoryInvert(left, right, count, workerId, pass++, token); break;
                    case PhaseKind.CacheRelay: CacheRelay(workerId, pass++, token); break;
                    case PhaseKind.ShaderCompile: CompilePass(workerId, pass++, settings.Intensity, token); break;
                    case PhaseKind.Stop: return;
                    default: Thread.SpinWait(64); break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ReportFault(new StressFault(DateTimeOffset.Now, workerId, _phaseName, 0, 0, 0, ex.Message));
        }
        finally
        {
            NativeMemory.AlignedFree(left); NativeMemory.AlignedFree(right);
            if (registered) Interlocked.Decrement(ref _activeWorkers);
        }
    }

    private unsafe void VectorPass(ulong* a, ulong* b, nuint count, SimdMode mode, int worker, ulong pass, CancellationToken token)
    {
        if ((mode == SimdMode.Avx512 || mode == SimdMode.Auto) && Avx512Available) Vector512Pass(a, b, count, pass);
        else Vector256Pass(a, b, count, pass);
        VerifyMirrors(a, b, count, worker, "vector", token);
    }

    private unsafe void VectorBurst(ulong* a, ulong* b, nuint count, SimdMode mode, int worker, ulong pass, int pulseMs, CancellationToken token)
    {
        var timer = Stopwatch.StartNew();
        var hot = Math.Max(2, pulseMs + (int)((pass * 17 + (ulong)worker * 7) % (ulong)Math.Max(2, pulseMs)));
        while (timer.ElapsedMilliseconds < hot && !token.IsCancellationRequested)
        {
            if ((mode == SimdMode.Avx512 || mode == SimdMode.Auto) && Avx512Available) Vector512Pass(a, b, count, pass++);
            else Vector256Pass(a, b, count, pass++);
        }
        VerifyMirrors(a, b, count, worker, "transient", token);
        var cool = 1 + (int)((pass * 13 + (ulong)worker) % (ulong)Math.Max(2, pulseMs));
        Thread.Sleep(cool);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private unsafe void Vector256Pass(ulong* a, ulong* b, nuint count, ulong pass)
    {
        var salt = Vector256.Create(0xD6E8FEB86659FD93UL ^ pass);
        for (nuint i = 0; i + 4 <= count; i += 4)
        {
            var x = Vector256.LoadAligned(a + i); var y = Vector256.LoadAligned(b + i);
            for (var r = 0; r < 12; r++)
            {
                x = ((x << 13) ^ (x >> 7) ^ salt) + (x << 3);
                y = ((y << 13) ^ (y >> 7) ^ salt) + (y << 3);
                salt += Vector256.Create(0x9E3779B97F4A7C15UL);
            }
            var mask = Vector256.Create(0x000FFFFFFFFFFFFFUL);
            var exponent = Vector256.Create(0x3FE0000000000000UL);
            var dx = Vector256.AsDouble((x & mask) | exponent);
            var dy = Vector256.AsDouble((y & mask) | exponent);
            var mul = Vector256.Create(0.9999997615814209);
            var add = Vector256.Create(0.0000001192092896);
            for (var r = 0; r < 24; r++)
            {
                dx = Fma.IsSupported ? Fma.MultiplyAdd(dx, mul, add) : dx * mul + add;
                dy = Fma.IsSupported ? Fma.MultiplyAdd(dy, mul, add) : dy * mul + add;
            }
            x = Vector256.AsUInt64(dx); y = Vector256.AsUInt64(dy);
            Vector256.StoreAligned(x, a + i); Vector256.StoreAligned(y, b + i);
        }
        Interlocked.Add(ref _operations, checked((long)(count * 60 * 4)));
        Interlocked.Add(ref _scoreUnits, checked((long)(count * 60 * 4)));
        Interlocked.Add(ref _bytesTouched, checked((long)(count * 16)));
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private unsafe void Vector512Pass(ulong* a, ulong* b, nuint count, ulong pass)
    {
        var salt = Vector512.Create(0xA0761D6478BD642FUL ^ pass);
        for (nuint i = 0; i + 8 <= count; i += 8)
        {
            var x = Vector512.LoadAligned(a + i); var y = Vector512.LoadAligned(b + i);
            for (var r = 0; r < 16; r++)
            {
                x = ((x << 17) ^ (x >> 11) ^ salt) + (x << 5);
                y = ((y << 17) ^ (y >> 11) ^ salt) + (y << 5);
                salt += Vector512.Create(0xE7037ED1A0B428DBUL);
            }
            var mask = Vector512.Create(0x000FFFFFFFFFFFFFUL);
            var exponent = Vector512.Create(0x3FE0000000000000UL);
            var dx = Vector512.AsDouble((x & mask) | exponent);
            var dy = Vector512.AsDouble((y & mask) | exponent);
            var mul = Vector512.Create(0.9999997615814209);
            var add = Vector512.Create(0.0000001192092896);
            for (var r = 0; r < 32; r++)
            {
                dx = Avx512F.FusedMultiplyAdd(dx, mul, add);
                dy = Avx512F.FusedMultiplyAdd(dy, mul, add);
            }
            x = Vector512.AsUInt64(dx); y = Vector512.AsUInt64(dy);
            Vector512.StoreAligned(x, a + i); Vector512.StoreAligned(y, b + i);
        }
        Interlocked.Add(ref _operations, checked((long)(count * 80 * 8)));
        Interlocked.Add(ref _scoreUnits, checked((long)(count * 80 * 8)));
        Interlocked.Add(ref _bytesTouched, checked((long)(count * 16)));
    }

    private unsafe void MemoryWeave(ulong* a, ulong* b, nuint count, int worker, ulong pass, CancellationToken token)
    {
        var key = 0xD1B54A32D192ED03UL ^ pass ^ (ulong)worker;
        for (nuint i = 0; i < count; i++)
        {
            var value = Mix((ulong)i ^ key);
            a[i] = value; b[i] = value;
        }
        var stride = (nuint)8191;
        for (nuint start = 0; start < stride && start < count; start++)
            for (nuint i = start; i < count; i += stride)
            {
                var expected = Mix((ulong)i ^ key);
                if (a[i] != expected || b[i] != expected)
                {
                    ReportMismatch(worker, "memory-weave", i, expected, a[i] != expected ? a[i] : b[i]);
                    return;
                }
            }
        Interlocked.Add(ref _bytesTouched, checked((long)(count * 24)));
        Interlocked.Add(ref _scoreUnits, checked((long)(count * 24)));
        Interlocked.Add(ref _verifiedBytes, checked((long)(count * 16)));
        token.ThrowIfCancellationRequested();
    }

    private unsafe void MemoryInvert(ulong* a, ulong* b, nuint count, int worker, ulong pass, CancellationToken token)
    {
        var pattern = (pass & 1) == 0 ? 0xAAAAAAAAAAAAAAAAUL : 0x5555555555555555UL;
        for (nuint i = 0; i < count; i++) { var v = pattern ^ Mix((ulong)i); a[i] = v; b[i] = v; }
        for (nuint i = count; i-- > 0;)
        {
            var expected = pattern ^ Mix((ulong)i);
            if (a[i] != expected || b[i] != expected) { ReportMismatch(worker, "address-inversion", i, expected, a[i] != expected ? a[i] : b[i]); return; }
            a[i] = ~expected; b[i] = ~expected;
        }
        Interlocked.Add(ref _bytesTouched, checked((long)(count * 32)));
        Interlocked.Add(ref _scoreUnits, checked((long)(count * 32)));
        Interlocked.Add(ref _verifiedBytes, checked((long)(count * 16)));
        token.ThrowIfCancellationRequested();
    }

    private void CompilePass(int worker, ulong pass, int intensity, CancellationToken token)
    {
        if (!ShaderCompilerAvailable) throw new PlatformNotSupportedException("The Windows shader compiler is unavailable.");
        var seed = unchecked((uint)(pass * 747796405UL + (ulong)worker * 2891336453UL));
        var complexity = 60 + intensity;
        var first = ShaderCompiler.Compile(seed, complexity);
        var second = ShaderCompiler.Compile(seed, complexity);
        if (!first.AsSpan().SequenceEqual(second))
            ReportMismatch(worker, "shader-forge", checked((nuint)pass), BitConverter.ToUInt64(first), BitConverter.ToUInt64(second));
        Interlocked.Add(ref _operations, complexity * 2L);
        Interlocked.Increment(ref _scoreUnits);
        Interlocked.Add(ref _verifiedBytes, first.Length + second.Length);
        token.ThrowIfCancellationRequested();
    }

    private void CacheRelay(int worker, ulong pass, CancellationToken token)
    {
        var slot = worker;
        var before = Volatile.Read(ref _coherencyLines[slot]);
        const int increments = 250_000;
        long observed = 0;
        for (var i = 0; i < increments; i++)
        {
            Interlocked.Increment(ref _coherencyLines[slot]);
            observed ^= Volatile.Read(ref _coherencyLines[(slot + 1) % _coherencyLines.Length]);
            if ((i & 0x3FFF) == 0) token.ThrowIfCancellationRequested();
        }
        var after = Volatile.Read(ref _coherencyLines[slot]);
        GC.KeepAlive(observed);
        if (after - before != increments)
            ReportMismatch(worker, "cache-relay", checked((nuint)pass), (ulong)(before + increments), (ulong)after);
        Interlocked.Add(ref _operations, increments * 2L);
        Interlocked.Add(ref _scoreUnits, increments * 2L);
    }

    private unsafe void VerifyMirrors(ulong* a, ulong* b, nuint count, int worker, string kernel, CancellationToken token)
    {
        for (nuint i = 0; i < count; i++)
        {
            if (a[i] != b[i]) { ReportMismatch(worker, kernel, i, a[i], b[i]); return; }
            if ((i & 0x3FFFF) == 0) token.ThrowIfCancellationRequested();
        }
        Interlocked.Add(ref _verifiedBytes, checked((long)(count * 16)));
    }

    private unsafe static void Initialize(ulong* a, ulong* b, nuint count, ulong seed)
    {
        for (nuint i = 0; i < count; i++) a[i] = b[i] = Mix(seed + (ulong)i);
    }

    private static ulong Mix(ulong x)
    {
        x ^= x >> 30; x *= 0xBF58476D1CE4E5B9UL;
        x ^= x >> 27; x *= 0x94D049BB133111EBUL;
        return x ^ (x >> 31);
    }

    private void ReportMismatch(int worker, string kernel, nuint offset, ulong expected, ulong actual) =>
        ReportFault(new StressFault(DateTimeOffset.Now, worker, kernel, offset * 8, expected, actual, "Calculation or memory mismatch detected."));

    private void ReportFault(StressFault fault)
    {
        lock (_faultLock)
        {
            Interlocked.Increment(ref _errors);
            Fault?.Invoke(fault);
            _cts?.Cancel();
        }
    }

    private void PublishSnapshot(StressSettings settings, Stopwatch sw, double? forcedProgress = null)
    {
        var path = settings.Simd switch
        {
            SimdMode.Avx512 when Avx512Available => "AVX-512",
            SimdMode.Auto when Avx512Available => "AVX-512 AUTO",
            _ => "AVX2"
        };
        Snapshot?.Invoke(new EngineSnapshot(sw.Elapsed, forcedProgress ?? Math.Clamp(sw.Elapsed.TotalMilliseconds / settings.Duration.TotalMilliseconds, 0, 1),
            Volatile.Read(ref _cycle), Interlocked.Read(ref _operations), Interlocked.Read(ref _bytesTouched), Interlocked.Read(ref _verifiedBytes),
            Volatile.Read(ref _activeWorkers), Volatile.Read(ref _errors), _phaseName, path));
    }

    private static void Validate(StressSettings settings)
    {
        if (!Avx2Available) throw new PlatformNotSupportedException("PulseForge requires an AVX2-capable x64 processor.");
        if (settings.Simd == SimdMode.Avx512 && !Avx512Available) throw new PlatformNotSupportedException("AVX-512 is not available on this processor and OS.");
        if (settings.WorkerCount is < 1 or > 256) throw new ArgumentOutOfRangeException(nameof(settings.WorkerCount));
        if (settings.MemoryMiB < settings.WorkerCount * 8) throw new ArgumentOutOfRangeException(nameof(settings.MemoryMiB));
    }

    private void ResetCounters()
    {
        _operations = _bytesTouched = _verifiedBytes = _scoreUnits = 0; _errors = _activeWorkers = _cycle = 0; _phaseName = "Preparing"; _phase = PhaseKind.None;
    }

    public void Dispose() { Stop(); _cts?.Dispose(); }

    private enum PhaseKind { None, VectorDense, Transient, CoreSweep, CacheRelay, MemoryWeave, MemoryInvert, ShaderCompile, Stop }
    private readonly record struct PhaseSpec(PhaseKind Kind, string Name, TimeSpan Duration);
}
