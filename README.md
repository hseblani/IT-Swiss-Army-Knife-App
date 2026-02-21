# IT Swiss-Army Knife App

Windows desktop application rewrite of the PowerShell-based **IT Swiss-Army Knife** toolkit.

## Goals

- Provide a clean Windows UI for daily IT operations.
- Reuse the existing operational module model from the script-based project.
- Keep module execution auditable and safe with clear output and logs.

## Repository Layout

- `src/ITSwissArmyKnife.App` WPF shell application (UI).
- `src/ITSwissArmyKnife.Core` shared domain/services.
- `tests/ITSwissArmyKnife.Core.Tests` unit tests for core behavior.
- `docs/` architecture and migration notes.

## Local Development

1. Install .NET SDK 8.x.
2. Build:
   `dotnet build ITSwissArmyKnife.App.sln`
3. Test:
   `dotnet test ITSwissArmyKnife.App.sln`
4. Run app:
   `dotnet run --project src/ITSwissArmyKnife.App/ITSwissArmyKnife.App.csproj`

## Branching and Commits

- Default branch: `main`
- Feature branches: `feature/<short-name>`
- Fix branches: `fix/<short-name>`
- Commit style: imperative, concise, scoped when useful (`Add module catalog loader`)

## Status

Initial professional scaffold is ready. Next step is implementing module discovery/execution flow and migrating modules from the PowerShell project.
