# drive

A small hot and cold file sync service. A large folder tree lives in Azure Blob Storage; only the part you
are working on is on disk. Files are placeholders until something opens them, opening one pulls its whole
project down, and new or changed files upload on their own. One machine at a time holds the right to write a
file, and only the chunks that changed are uploaded.

Status: early scaffold. The contracts, the local orchestration and the CI skeleton are in place; the API,
sync engine and macOS integration are being built on top of them. See [docs/architecture.md](docs/architecture.md).

To use it on a Mac, see [docs/setup.md](docs/setup.md). To run your own server, see [docs/deploy.md](docs/deploy.md).

## Layout

- `src/Drive.Contracts`: the `/v1` API contract shared by every component
- `src/Drive.Api`, `src/Drive.Api.Migrator`: the service and its database migrator
- `src/Drive.Sync*`: the sync engine and its adapters
- `src/Drive.Cli`: the `drive` binary (CLI and background service), published with Native AOT
- `src/Drive.AppHost`, `src/Drive.ServiceDefaults`: local orchestration with Aspire
- `tests/`: API, sync engine and end-to-end tests

## Run it locally

You need the .NET 11 SDK, the [Aspire CLI](https://aspire.dev) and Docker.

```sh
dotnet build Drive.slnx
dotnet test Drive.slnx
aspire run
```

`aspire run` starts SQL Server and Azurite as persistent containers, runs the migrator, starts the API on
`http://localhost:5290` and two daemons, `device-a` and `device-b`, each with its own state directory and sync
folder under `.dev/`. The API answers `GET /health`.

## Build the CLI

```sh
dotnet publish src/Drive.Cli -c Release -r osx-arm64
./src/Drive.Cli/bin/Release/net11.0/osx-arm64/publish/drive --version
```
