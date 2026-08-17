# Test methodology

PulseForge uses several short, checked workloads because stability is not one
condition. A system can pass a sustained all-core load yet fail at high
single-core boost, during a frequency transition, under memory traffic, or in a
branch- and allocation-heavy compiler workload.

## Evidence behind the phase mix

Intel identified elevated voltage and temperature, along with elevated voltage
requests during idle and light activity, as contributors to the 13th/14th Gen
desktop Vmin-shift instability mechanism. This supports testing both sustained
execution and repeated hot/recovery transitions rather than treating maximum
package power as the only meaningful condition.

Memory-interface testing benefits from high transaction volume, varied data
patterns, copying/inversion, and checking during the run. Google's
`stressapptest` documents those principles and also notes their boundaries:
memory-interface workloads are useful for signal-integrity, controller, bus,
and coherency faults, but are not complete processor tests. PulseForge follows
the principles with an original implementation and separate core phases.

Overclocking communities repeatedly report that:

- ring/cache failures may appear at frequency transitions or as freezes rather
  than arithmetic errors;
- marginal FCLK can produce WHEA events or isolated throughput drops before a
  visible crash;
- different memory patterns catch different timing and temperature-sensitive
  faults;
- single-core cycling finds boost/undervolt faults that an all-core load can
  hide by lowering frequency.

These reports are observations, not a diagnostic specification. PulseForge
therefore labels component attribution as “most consistent with,” never as a
hardware verdict.

## Phase behavior

| Phase | Primary pressure | Correctness signal |
| --- | --- | --- |
| Vector Avalanche | AVX2/AVX-512 integer and FMA execution, caches | paired-buffer comparison |
| Clock Edge | voltage/frequency and load-line transitions | paired-buffer comparison |
| Core Sweep | individual logical processors at high boost | paired-buffer comparison |
| Cache Relay | cache-line ownership, coherency, ring/fabric | exact atomic increment count |
| Memory Weave | sequential writes plus coprime-stride reads | address-derived expected value |
| Shader Forge | parsing, optimization, code generation, allocation | independent bytecode hash |
| Address Inversion | RAM data background and reverse traversal | address-derived expected value |

## Variance

The first part of each phase is discarded. PulseForge then samples completed
work in fixed windows, reports the median, and calculates median absolute
deviation relative to that median. A spread above 5% is excluded from the
composite and marked inconclusive.

Large spread can be associated with marginal fabric behavior, but it can also
come from thermal throttling, power limits, Windows scheduling, another
application, or memory paging. Repeated high variance under controlled
conditions is evidence worth investigating, not a standalone failure.

## References

- [Intel: 13th and 14th Gen desktop instability root-cause update](https://community.intel.com/t5/Blogs/Tech-Innovation/Client/Intel-Core-13th-and-14th-Gen-Desktop-Instability-Root-Cause/post/1633627)
- [AMD: troubleshooting system stability](https://www.amd.com/en/resources/support-articles/faqs/TS-TIPS.html)
- [Google stressapptest design and limitations](https://github.com/stressapptest/stressapptest)
- [y-cruncher processor-specific optimization notes](https://www.numberworld.org/y-cruncher/internals/arch-optimizations.html)
- [Hardwareluxx community: FCLK throughput drops under VT3](https://www.hardwareluxx.de/community/threads/ryzen-ddr5-ram-oc-thread.1324121/page-180)
- [Overclocking community: cache/ring frequency-transition behavior](https://www.reddit.com/r/overclocking/comments/qicevs/tip_for_cachering_ratio_oc_intel/)
- [Overclocking community: FCLK stability and iteration variance](https://www.reddit.com/r/overclocking/comments/1uy76je/fclk_stability/)
