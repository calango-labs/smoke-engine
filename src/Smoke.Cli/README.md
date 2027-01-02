# Smoke command line

Tools for games built with the [Smoke engine](https://github.com/calango-labs/smoke-engine). They run without a window or GPU.

```sh
dotnet new tool-manifest
dotnet tool install Calango.Smoke.Cli
dotnet smoke world validate assets/world/world_index.glb --report work/world-validation.json
dotnet smoke model cook assets/door.glb --out Assets/door.smasset --lods 0.45,0.15 --box-collider
dotnet smoke character cook assets/player.glb --out Assets/player.smchar --lods 0.35:0.5,0.15:0.2
dotnet smoke animation cook assets/walk.glb --out Assets/walk.smanim
dotnet smoke capture compare work/run --references tests/approved --diff work/diff
```

| Group | Use |
| --- | --- |
| `world` | Inspect, validate, cook, compare, optimize and simulate GLB worlds. `cook --lods 0.45,0.15` adds levels of detail to every mesh |
| `model` | Cook a static GLB into a `.smasset`, with optional levels of detail and a box collider |
| `character` | Cook a skinned GLB with its skeleton, clips and sockets into a `.smchar` |
| `animation` | Cook the skeleton and clips of a GLB into a `.smanim` |
| `capture` | Check the reports and images written by game tests, and approve new images |
| `shader` | Plan, compile and verify shader variants. Compiling needs the Vulkan SDK |

Games load the cooked files with `StaticModelAsset.LoadCooked`, `SkinnedModelAsset.LoadCooked` and `AnimationPack.Load`. Textures in source GLBs must be PNG.

Brushed metal and hair take their stretched highlights from `KHR_materials_anisotropy`, without its texture and with the rotation reduced to along or across the tangent. Skin, wax and thin cloth take their scattered light from `KHR_materials_diffuse_transmission` or, in full, from the material extra `"smokeSubsurface": { "strength": 0.5, "color": [1, 0.4, 0.3], "wrap": 0.5 }`. Leaves need the extra `"smokeFoliageCard": true` to glow against the sun.

`world cook` stores the textures that its models share once, in `textures` next to `assets`. Keep both folders together.

Run `dotnet smoke <group> --help` for its commands. Every command exits with 0 on success, 1 when the input does not pass, 2 for invalid arguments or input and 3 for operational failures.
