# Smoke Engine review

Follow AGENTS.md and the matching path instructions. Report concrete risks in changed lines, including the affected caller, a failure scenario and a focused verification step. Prioritize correctness, ownership, Native AOT compatibility, optional feature cost and regressions over style. Distinguish measured results from hypotheses. Do not assume an unexecuted test passed.

For public contracts, check binary compatibility, named arguments and default behavior. Check runtime dependencies and trim reachability across projects. For performance claims, compare the same workload and toolchain with the feature off and on. Flag hidden startup, steady-state, graphics memory and shutdown costs separately.
