# Software Factory (`rtkelly-labs/factory`)

Standalone ADR 0031 software factory: deterministic work-item state machines, SQLite event ledger & lease store, trust-zone bot fleet doctor, rootless Podman sandbox adapter, Beads working memory (`rtkelly-labs/estate-memory`), and GitHub App installation token CLI.

Extracted from `rtkelly13/rig` so the factory host, bot definitions, and GitHub App identity tooling evolve independently from personal workstation utilities.

## Commands

```bash
dotnet build factory.slnx -m:2
dotnet test --solution factory.slnx
dotnet format factory.slnx --verify-no-changes

dotnet run --project src/Factory.Cli -- doctor
dotnet run --project src/Factory.Cli -- bots doctor
dotnet run --project src/Factory.Cli -- bots diagram --check
dotnet run --project src/Factory.Cli -- bots run shepherd --target rtkelly-labs/Diffra@pr/42 --dry-run
dotnet run --project src/Factory.Cli -- gh --account rtkelly-labs -- repo list rtkelly-labs
```

## Architecture

- [ADR 0031: Software factory state machines](docs/adr/0031-software-factory-state-machines.md)
- [Factory docs](docs/factory/README.md) — [machines](docs/factory/machines.md), [events & effects](docs/factory/events-and-effects.md), [overnight lane](docs/factory/overnight.md), [loops](docs/factory/loops.md)
- `config/bots.json` — declarative bot fleet definitions (zone, scope, schedule, closed effect sets, thresholds)
- `config/automations/` — scheduled automation prompts for overnight exploration, morning sync, and weekly host hygiene
