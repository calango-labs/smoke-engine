# Agent tasks

Measures how well a coding agent builds and repairs small games with only the Smoke packages. Use it to compare the packages before and after a change to their API, documentation or diagnostics. It does not measure engine speed.

The script does not start an agent or depend on one. It prepares a workspace, checks the result and records the outcome. The tasks use engine primitives and contain no game assets.

| Task | Goal | Start |
| --- | --- | --- |
| [01-minimal-game](tasks/01-minimal-game/prompt.md) | Build a game with movement, collectibles, a win and a restart. An easy control | Empty program |
| [02-character-collision](tasks/02-character-collision/prompt.md) | Add a character that walks, jumps and collides with the level | Level without physics |
| [03-pause-menu](tasks/03-pause-menu/prompt.md) | Add a pause menu for mouse and keyboard | Working game |
| [04-unreachable-button](tasks/04-unreachable-button/prompt.md) | Repair a menu whose button cannot be used in small windows | Game with a defect |
| [05-body-through-wall](tasks/05-body-through-wall/prompt.md) | Repair bodies that pass through walls | Game with a defect |

## Run a task

Use PowerShell 7 from the engine root. Choose a new folder outside the repository for each run.

```powershell
./tools/Benchmarks/AgentTasks/agent-tasks.ps1 prepare -Task 01-minimal-game -Run ../agent-runs/minimal-1
# Start the agent in ../agent-runs/minimal-1/work and ask it to complete TASK.md.
./tools/Benchmarks/AgentTasks/agent-tasks.ps1 check -Run ../agent-runs/minimal-1
```

`prepare` packs the current checkout under a version of its own, so a cached or published package is never used by mistake. Restored packages stay in the run folder. To use the same packages in several runs, pass the first run's `feed` folder as `-Packages`.

The game is a single file, `work/game.cs`, with no project. `check` copies the workspace, adds the hidden headless tests and runs them against the copy. It exits with 0 when they pass, 1 when they do not and 2 when the command itself fails. An antivirus that blocks the test program also gives 2, and no result is recorded.

Each check is added to `run.json` with its outcome, the failed tests and the number of builds of `game.cs` the agent started, including those started by `dotnet run`. Builds that stop during restore are not counted. Record the agent, model, time, tokens and any human help next to it.

## Compare two versions

Keep the prompt, model and tools the same and run each task at least three times per version. Agents vary between runs, so treat small differences as noise. Give the agent no access to the engine repository or its instructions. If it read either, discard the run.

## Add a task

Each folder under `tasks` has four files: `prompt.md`, the starting game in `start.cs`, a game that solves it in `solution.cs` and the hidden tests in `check.cs`, which reference the game with `#:ref game.cs`. State in the prompt every public name the tests use. When the start already has a game, it must build with the tests and fail by assertion.

Confirm that the tests reject every start and accept every solution. Add `-Task` to check only one.

```powershell
./tools/Benchmarks/AgentTasks/agent-tasks.ps1 self-test -Run ../agent-runs/self-test
```
