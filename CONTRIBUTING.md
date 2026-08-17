# Contributing

Issues and focused pull requests are welcome. For kernel changes, include the
processor model, Windows build, SIMD path, worker count, memory allocation, and
at least three before/after campaign runs.

Changes to scoring constants or work accounting must update the PulseMark
version and methodology. Changes to correctness checks must include an injected
error test or a reproducible failing configuration. Keep benchmark and
correctness results separate.

Run before opening a pull request:

```powershell
dotnet build -c Release
dotnet run -c Release --project tests/PulseForge.EngineProbe
```

Never commit firmware profiles, crash dumps containing personal data, signing
keys, or third-party binaries without a compatible license and provenance.
