# Smoke command line

Tools for games built with the [Smoke engine](https://github.com/calango-labs/smoke-engine). They run without a window or GPU.

```sh
dotnet new tool-manifest
dotnet tool install Calango.Smoke.Cli
dotnet smoke world validate assets/world/world_index.glb --report work/world-validation.json
```

Run `dotnet smoke --help` for the command groups. Every command exits with 0 on success, 1 when the input does not pass, 2 for invalid arguments or input and 3 for operational failures.
