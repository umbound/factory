# AGENTS.md

Standalone software factory repository (`rtkelly-labs/factory`), extracted from `rtkelly13/rig`.

## Commands

```bash
dotnet build factory.slnx -m:2 -p:FactoryStrictBuild=true
dotnet test --solution factory.slnx
dotnet format factory.slnx --verify-no-changes
dotnet run --project src/Factory.Cli -- bots doctor
dotnet run --project src/Factory.Cli -- bots diagram --check
```

## Working Rules

- Pure state machines (`src/Factory.Core/Bots/Machines/`) perform no I/O; all side effects go through explicit ports.
- GitHub calls on factory machines must authenticate through the factory GitHub App installation token (`factory gh --account <login> -- ...`), never a personal `gh auth` login.
- Never weaken trust-zone boundaries enforced by `BotFleetDoctor` (`config/bots.json`) or `PodmanShepherdSandbox` (`--network=none`, stripped credential env vars).
- Temporary files and worktrees belong under gitignored `temp/` or `.worktrees/`; local notes live in gitignored `TODO.md`.
- Squash merge only, linear history, pinned 40-character GitHub Actions SHAs, and no `.sh` or `.ps1` automation scripts.
