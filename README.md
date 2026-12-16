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

## License

[MIT](LICENSE)
