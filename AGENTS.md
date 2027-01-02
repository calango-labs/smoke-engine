# Working on Smoke Engine

Smoke is a modular C# engine. Keep the workflow editor-free and the engine and tools independent of game repositories and production content.

## Design for 3D games

Smoke targets 3D games exclusively. Native support for 2D games is out of scope. Keep 2D drawing for UI, HUDs and menus. Avoid generalizing 3D APIs solely to accommodate 2D games.

Keep optional features independent so each game pays only for what it uses. For example, a game that uses physics without vehicles should be able to omit vehicle impact processing.

- Keep dependencies on optional features out of core execution paths so Native AOT can trim unused implementations.
- Allocate feature-specific state and schedule frame or simulation work only when the game uses the feature.
- When assessing an optional feature, check coupling, memory use and CPU time with the feature disabled. Verify code removal in a published Native AOT build before claiming it.

## Choose where the change belongs

Before adding an API, trace one existing caller to its implementation and tests. Check the project's references before introducing a dependency. Use the minimal example in README.md and integration tests under tests/Integration for technical contracts. Official examples live in https://github.com/calango-labs/smoke-samples and are optional for engine work.

- Put reusable algorithms and data in the subsystem that owns them. Keep subsystem code usable without starting a game.
- Put portable gameplay features such as scenes, input and UI in Smoke.GameFramework. Preserve headless use. Keep window creation and concrete graphics backends out of this assembly.
- Put the Game lifecycle and game-facing window integration in Smoke. Smoke.Runtime connects the lower-level engine services to platform and graphics backends.
- Keep shared graphics contracts in Smoke.Graphics.Abstractions and Vulkan details in Smoke.Graphics.Vulkan. Keep native platform calls in the corresponding platform backend.
- Keep application rules and tuning in consumer repositories.

## Design the smallest useful API

- Ask what a second game with different rules would reuse. Leave balancing, art direction, content taxonomies and production workflows to the game.
- Expose a mechanism when callers need one. For example, HumanoidRigProfile lets callers map authored joint names. Keep a particular character's naming conventions in the caller.
- Prefer removing unnecessary abstractions over adding configuration. Start with an internal implementation until a caller needs a public contract.
- Breaking changes are welcome when they simplify the API or clarify a contract. Update callers and tests together. Remove obsolete paths instead of keeping forwarding aliases.
- Do not change the root README.md unless the user directly asks for it. Report the snippets that a change leaves outdated.

## Preserve runtime contracts

- Check which thread owns a resource and who releases it. Game.RunAsync loads on a worker thread. Honor cancellation during loading, keep renderer calls in ConfigureRenderer and Draw, and mutate windows on their owning thread.
- For per-frame or fixed-step changes, check for new allocations and blocking work. Preserve the distinction between frame updates and simulation steps, especially when consuming input.
- Preserve Native AOT and trimming compatibility. Follow Directory.Build.props and the affected project settings. Address analyzer warnings at their source.

## Naming conventions

Use direct namespaces such as Smoke.Hosting and Smoke.Input in the Smoke.GameFramework assembly.

Use uppercase D for dimensionality in C# identifiers and file names, including camelCase. Declare Camera3D in Camera3D.cs, use camera3D for a local and _camera3D for a private field. Apply the same rule to Texture2D and texture2D. Preserve numeric type names such as Vector3. Use uppercase UI in identifiers and file names.

## Review changes

Read [.github/copilot-instructions.md](.github/copilot-instructions.md) and the applicable [module instructions](.github/instructions) when reviewing changes. Keep the generated CodeRabbit configuration synchronized with `./.github/scripts/review-guidance.ps1`. Follow [verification](docs/verification.md) for base comparisons and optional feature budgets.

## Verify the change

- For behavior changes, add or update a focused test under tests/Integration. Search by behavior as well as project name. Smoke.Platform.Tests covers game lifecycle, scenes, windows and input. Prefer headless tests when the behavior permits.
- While working and before submitting changes, run only the tests affected by the change. Filter by the classes that cover the changed code and its direct callers.
- CI has no GPU. Run the affected tests in the VisualVulkan category locally.
- Leave the full suite to CI on the pull request. Before publishing a version, run it from the repository root with the SDK specified in global.json.

```sh
dotnet test smoke.slnx -c Release
```

- For visible changes follow docs/verification.md, including the optional external consumer check when available.
- Report what you verified, any failures and any checks you could not run. Distinguish automated test results from visual checks and Native AOT publishing.
