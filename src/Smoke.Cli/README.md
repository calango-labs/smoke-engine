# Smoke command line

Tools for games built with the [Smoke engine](https://github.com/calango-labs/smoke-engine). They run without a window or GPU.

```sh
dotnet new tool-manifest
dotnet tool install Calango.Smoke.Cli
dotnet smoke world validate assets/world/world_index.glb --report work/world-validation.json
dotnet smoke model inspect assets/door.glb
dotnet smoke model cook assets/door.glb --out Assets/door.smasset --lods 0.25:0.45,0.08:0.15 --box-collider
dotnet smoke character cook assets/player.glb --out Assets/player.smchar --lods 0.35:0.5,0.15:0.2
dotnet smoke animation cook assets/animations --out Assets/animations
dotnet smoke animation check assets/walk.glb --speed 1.4 --reference assets/character.glb
dotnet smoke capture compare work/run --references tests/approved --diff work/diff
```

| Group | Use |
| --- | --- |
| `new` | Create a game with a test project, ready to run and to publish with Native AOT. It uses the engine version of the command and never overwrites files |
| `update` | Set one version for the engine packages and for this command in a game that uses `Directory.Packages.props` |
| `world` | Inspect, validate, cook, compare, optimize and simulate GLB worlds. `cook --lods 0.25:0.45,0.08:0.15` adds levels of detail to every mesh |
| `model` | Cook static GLBs into `.smasset` files, with optional levels of detail and a box collider, or report what a model contains with `inspect` |
| `character` | Cook a skinned GLB with its skeleton, clips and sockets into a `.smchar` |
| `animation` | Cook the skeleton and clips of a GLB, with or without a mesh, into a `.smanim`, and check clip quality with `check` |
| `capture` | Check the reports and images written by game tests, and approve new images |
| `shader` | Plan, compile and verify shader variants. Compiling needs the Vulkan SDK |

Start a game with the command installed for the user, because there is no project yet.

```sh
dotnet tool install -g Calango.Smoke.Cli
smoke new MyGame
cd MyGame
dotnet run --project src/MyGame
dotnet test
```

The game starts in `src/MyGame/Program.cs`. By default it includes a moving cube and a headless movement test.
Use `--empty` to start with an empty update loop and a startup test. Add `--no-test` to either variant to omit the test project and test dependencies.
For example, `smoke new MyGame --empty --no-test --out .` creates a minimal game in the current directory.

The game lists this command as a local tool of the same version as its engine packages. Run `dotnet tool restore` once per checkout, and `dotnet smoke update 0.3.0` to move both to another version.

Games load the cooked files with `StaticModelAsset.LoadCooked`, `SkinnedModelAsset.LoadCooked` and `AnimationPack.Load`. Textures in source GLBs must be PNG, inside the GLB or in files that it names relative to its folder. Worlds need them inside.

`--lods` lists each level as a screen size and a triangle ratio. `0.25:0.45` draws 45% of the triangles when the model is smaller than 25% of the view height.

`model cook`, `character cook` and `animation cook` take several files or folders, cook them in parallel into the folder given by `--out`, and go on when one fails. They keep a `.smoke-cook.json` file beside the cooked ones and skip a file while its sources, the options, the command and the cooked file stay the same. Pass `--force` to cook it anyway. Each file of the JSON report has the status `cooked`, `unchanged`, `failed` or `unsupported`.

Brushed metal and hair take their stretched highlights from `KHR_materials_anisotropy`, without its texture and with the rotation reduced to along or across the tangent. Skin, wax and thin cloth take their scattered light from `KHR_materials_diffuse_transmission` or, in full, from the material extra `"smokeSubsurface": { "strength": 0.5, "color": [1, 0.4, 0.3], "wrap": 0.5 }`. Leaves need the extra `"smokeFoliageCard": true` to glow against the sun.

`world cook` stores the textures that its models share once, in `textures` next to `assets`. Keep both folders together.

`animation check` reports the worst value of each check with its clip, joint, time and limit. Give it the speed at which the game plays an in-place walk. Without it the planted feet slide, and `groundVelocity` in the report holds the speed that fits. Add `--no-loop` for actions.

Run `dotnet smoke <group> --help` for its commands. Every command exits with 0 on success, 1 when the input does not pass, 2 for invalid arguments or input, 3 for operational failures and 4 for valid input that the engine does not support, such as a JPEG texture. A batch whose files fail for different reasons exits with 1. `--out` is always what a command makes and `--report` its JSON report.

`world simulate` walks a character through a cooked world and reports where it stops. Pass the route of a game with `--route`. Each point is a semantic ID or a position, `from` defaults to the end of the leg before it, and `region` is needed only in worlds with several.

```json
{ "legs": [{ "from": "spawn.player", "to": [12, 0, -4] }, { "name": "pharmacy", "to": "pharmacy.door" }] }
```

After publishing a changed world, `world cook` removes the cooked files that neither this cook nor the previous one uses. Pass `--keep-unused` when a game stays open across several cooks.
