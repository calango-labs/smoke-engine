---
applyTo: "src/Smoke.GameFramework/**"
---

Trace each new feature from an empty GameHost through initialization, StepFrame and disposal. Flag automatic registration, idle polling, new per-host state, static roots, eager arrays and event subscriptions that charge games which never opt in. Check a game with physics but no vehicles, a game without combat or AI, and a game without inventory.

Keep platform, renderer and content policy out of portable gameplay. Prefer explicit registration and instance-owned state. Require an enabled behavior test plus evidence from the disabled Native AOT probe. Check the native map, startup allocation delta, executable size and zero managed allocations per warmed frame. Treat additions to the allowed host symbols as a design change requiring evidence.
