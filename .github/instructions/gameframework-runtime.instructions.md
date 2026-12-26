---
applyTo: "src/Smoke.GameFramework.Runtime/**"
---

Review Game lifecycle ordering, load cancellation, partial initialization, UI thread ownership and renderer teardown. Verify a minimal game can open and close without initializing optional modules. Check that startup failures release every owned resource exactly once.
