# Architecture

## Design goals

PulseForge is split into a presentation layer and an unsafe, cancellation-aware
stress engine. The interface remains responsive while workers own aligned native
buffers and run independently on long-lived threads.

No worker trusts a throughput result as evidence of correctness. Vector kernels
transform two independently addressed buffers and compare them. Memory kernels
derive expected values from an address and pass key rather than trusting a saved
copy. Shader Forge compiles identical generated source twice and compares the
resulting bytecode hashes.

## Campaign phases

1. **Vector Avalanche** maintains dense AVX execution and cache traffic.
2. **Clock Edge** varies hot and recovery windows per worker and pass.
3. **Memory Weave** writes sequentially and verifies at a coprime stride.
4. **Shader Forge** exercises parsing, optimization, code generation, integer work,
   cache, and memory allocation through the Windows HLSL compiler.
5. **Address Inversion** checks alternating data backgrounds in reverse order.

The shader phase is compilation-like CPU stress. It is not a GPU workload and
does not submit commands to a graphics device.

## Scoring

Each phase discards an initial warm-up interval, samples completed work in
one-second windows, and reports the median. Median absolute deviation is shown
as the run spread. High-variance phases do not enter the geometric-mean
PulseMark composite.

PulseMark v1 normalizes vector work against 100 Gop/s, memory work against
25 GiB/s, and Shader Forge against 60 verified compile pairs per minute. These
anchors define an index, not an external unit or performance claim.

## Failure attribution

Attribution is intentionally probabilistic. A vector mismatch points first to
core execution, voltage, or cache; address-pattern failures point first to RAM,
the memory controller, or interconnect; compilation failures point first to CPU
core, cache/ring, or memory-controller behavior. Power delivery and temperature
can affect every category.
