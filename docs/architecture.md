# Architecture Notes

## Direction

IT Swiss-Army Knife App is a Windows desktop application for running and managing operational modules through a single UI.

## Layers

- UI (`ITSwissArmyKnife.App`): navigation, inputs, execution status, logs, and module manager workspace.
- Core (`ITSwissArmyKnife.Core`): module metadata, validation, orchestration, and execution contracts.
- Module runtime: controlled process execution with timeout, cancellation, output streaming, and diagnostics.

## Product Shape

- Keep one Windows app with two workspaces:
- `IT Swiss-Army Knife` workspace for running operational modules.
- `Module Manager` workspace for governance tasks (catalog health, metadata editing, validation).
- Keep these as separate features/modules in code, not separate executables, to avoid duplicated shell logic and settings.

## Delivery Strategy

1. Keep module manifests and scripts in `modules/` with strict metadata validation.
2. Preserve predictable execution behavior (safe defaults, clear errors, logging).
3. Deliver packaged Windows releases with executable and modules together.
4. Evolve module quality and coverage incrementally while keeping runtime stable.
