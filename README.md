# ABMGS-GameDataLoaders

[![Build & Release](https://github.com/jun92/ABMGS-GameDataLoaders/actions/workflows/build-release.yml/badge.svg)](https://github.com/jun92/ABMGS-GameDataLoaders/actions/workflows/build-release.yml)
[![CI & Integration Tests](https://github.com/jun92/ABMGS-GameDataLoaders/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/jun92/ABMGS-GameDataLoaders/actions/workflows/ci.yml)

A .NET CLI tool that parses JSON game data files, automatically synchronizes PostgreSQL table schemas and rows in a single atomic transaction, and generates C# entity records (`.g.cs`).

## Features

- **Automatic Schema Sync**: Infers column types/nullability from JSON + `Schemas/*.json`, creates or migrates PostgreSQL tables, tracks versions in `__sync_state`, and emits `pg_notify` on updates.
- **C# Code Generation**: Generates immutable C# `record` entities and a `GameDataContext` class (`CodeOnly` mode supported without a database).

## Prerequisites

- [.NET 11 SDK](https://dotnet.microsoft.com/)
- PostgreSQL (not required when running with `CodeOnly=true`)

## Usage

### 1. Configure PostgreSQL Connection

```bash
dotnet user-secrets set "ConnectionStrings:Postgres" "Host=localhost;Port=5432;Database=game_data;Username=postgres;Password=..." \
  --project src/JsonLoader/JsonLoader.csproj
```

*(Alternatively, set the `ConnectionStrings__Postgres` environment variable.)*

### 2. Run Loader (DB Sync + C# Code Generation)

```bash
dotnet run --project src/JsonLoader/JsonLoader.csproj -- \
  --LoaderOptions:DataSourcePath=DataSources/Json \
  --LoaderOptions:CodeOutputPath=Generated
```

To generate C# code only without connecting to PostgreSQL:

```bash
dotnet run --project src/JsonLoader/JsonLoader.csproj -- \
  --LoaderOptions:DataSourcePath=DataSources/Json \
  --LoaderOptions:CodeOutputPath=Generated \
  --LoaderOptions:CodeOnly=true
```

### 3. Build & Run Integration Tests

```bash
dotnet build src/loaders.slnx
dotnet test --solution src/loaders.slnx
```

- If `ConnectionStrings:PostgresTest` (User Secrets or `ConnectionStrings__PostgresTest` env var) is configured, tests run against that PostgreSQL server and auto-create the target database if missing.
- Otherwise, tests automatically spin up a local PostgreSQL container via Docker (`Testcontainers`).

## GitHub Actions (Reusable Workflow)

Other repositories can invoke [`.github/workflows/reusable-loader.yml`](.github/workflows/reusable-loader.yml) via `workflow_call` to sync JSON game data to PostgreSQL and/or generate C# entity files (`.g.cs`) as build artifacts.

### 1. Sync JSON to PostgreSQL & Upload Generated C# Code

```yaml
jobs:
  sync-game-data:
    uses: jun92/ABMGS-GameDataLoaders/.github/workflows/reusable-loader.yml@main
    with:
      data_source_path: DataSources/Json
      code_output_path: Generated
      code_namespace: SyncnetPlatform.GameData.Entities
      # release_tag: v1.0.0   # Optional: use prebuilt release instead of building from source
      # runs_on: self-hosted  # Optional: use self-hosted runner for private VPC DB access
    secrets:
      postgres_connection_string: ${{ secrets.POSTGRES_CONNECTION_STRING }}
```

### 2. Generate C# Code Only (No DB Required) & Use in Downstream Job

```yaml
jobs:
  generate-code:
    uses: jun92/ABMGS-GameDataLoaders/.github/workflows/reusable-loader.yml@main
    with:
      data_source_path: DataSources/Json
      code_output_path: Generated
      code_only: true

  build-server:
    needs: generate-code
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
      - uses: actions/download-artifact@v4
        with:
          name: ${{ needs.generate-code.outputs.artifact_name }}
          path: src/GameData/Generated
```

### Key Inputs & Secrets

| Name | Kind | Required | Default | Description |
| :--- | :--- | :---: | :--- | :--- |
| `data_source_path` | Input | Yes | — | Path to JSON data directory in the caller repo |
| `schema_path` | Input | No | `<data_source_path>/Schemas` | Path to schema config directory |
| `code_output_path` | Input | No | `Generated` | Output path for `.g.cs` files (`""` disables codegen) |
| `code_namespace` | Input | No | `SyncnetPlatform.GameData.Entities` | Namespace for generated C# records and context |
| `context_class_name` | Input | No | `AppGameDataContext` | Generated context class name |
| `code_only` | Input | No | `false` | Generate `.g.cs` files without connecting to PostgreSQL |
| `release_tag` | Input | No | `""` | Download prebuilt release tag (e.g. `v1.0.0`) instead of building |
| `runs_on` | Input | No | `ubuntu-latest` | Runner label (e.g. `self-hosted`) |
| `upload_generated_code` | Input | No | `true` | Upload generated `.g.cs` files as a workflow artifact |
| `postgres_connection_string` | Secret | When `code_only: false` | — | Target PostgreSQL connection string |
| `loader_repo_token` | Secret | Private repo only | — | Token with read access to `jun92/ABMGS-GameDataLoaders` |

## License

[MIT](LICENSE)
