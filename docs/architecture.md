# Architecture Notes

## Direction

This app is a Windows desktop front-end over IT operational tasks currently implemented as PowerShell scripts in the legacy repository.

## Planned Layers

- UI (`ITSwissArmyKnife.App`): navigation, inputs, execution status, logs.
- Core (`ITSwissArmyKnife.Core`): module metadata, validation, orchestration, execution contracts.
- Script adapter (future): controlled execution of existing scripts with structured parameters.

## Migration Strategy

1. Implement module manifest model and loader in Core.
2. Build UI to browse categories and modules.
3. Add safe process runner (timeout, cancellation, output streaming).
4. Migrate one category end-to-end before scaling.
