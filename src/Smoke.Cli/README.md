# Smoke command line

Tools for games built with the [Smoke engine](https://github.com/calango-labs/smoke-engine). They run without a window or GPU.

```sh
dotnet new tool-manifest
dotnet tool install Calango.Smoke.Cli
dotnet smoke world validate assets/world/world_index.glb --report work/world-validation.json
dotnet smoke capture compare work/run --references tests/approved --diff work/diff
```

| Group | Use |
| --- | --- |
| `world` | Inspect, validate, cook, compare, optimize and simulate GLB worlds |
| `capture` | Check the reports and images written by game tests, and approve new images |
| `shader` | Plan, compile and verify shader variants. Compiling needs the Vulkan SDK |

Run `dotnet smoke <group> --help` for its commands. Every command exits with 0 on success, 1 when the input does not pass, 2 for invalid arguments or input and 3 for operational failures.
