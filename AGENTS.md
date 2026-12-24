# Naming conventions

Use uppercase D when 2D or 3D denotes dimensionality in C# identifiers and file names. Keep the D uppercase in camelCase as well.

For example, declare `Camera3D` in `Camera3D.cs`, use `camera3D` for a local variable and `_camera3D` for a private field. Use the same pattern for `Texture2D` and `texture2D`.

Preserve established numeric type names such as `Vector3`. Use uppercase `UI` in identifiers and file names.

# Project boundaries

Use direct namespaces such as `Smoke.Hosting` and `Smoke.Input` in the `Smoke.GameFramework` assembly. Keep the engine, samples and tools independent of game repositories, production content and Python. Run `dotnet test smoke.slnx -c Release` before submitting changes.

# Design principles

Simplify whenever possible. Breaking changes are acceptable when they reduce API surface, remove compatibility shims, or make contracts clearer.

Keep the engine and game framework independent of game-specific rules, balancing, art direction, content taxonomies and production workflows. Provide reusable capabilities and let games define their own policies. Prefer removing unnecessary abstractions over making them configurable.
