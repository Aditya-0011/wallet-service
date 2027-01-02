# Wallet service

The backend for a personal income and expense tracker.

[![.NET Version](https://img.shields.io/badge/.NET-10.0-512BD4?style=flat-square&logo=dotnet)](https://dotnet.microsoft.com/)
[![gRPC](https://img.shields.io/badge/gRPC-API-244c5a?style=flat-square&logo=grpc)](https://grpc.io/)
[![PostgreSQL](https://img.shields.io/badge/Database-PostgreSQL-4169E1?style=flat-square&logo=postgresql)](https://www.postgresql.org/)

## Overview

The wallet service is the backend for a personal income and expense tracker, not an accounting or double-entry bookkeeping system. It records each user's income and expenses in categories, keeps running totals (all time, this month, this week), remembers every edit, and exports transactions. It orchestrates complex financial operations purely through locked-down PostgreSQL stored procedures to guarantee ACID compliance and absolute consistency.

## Architecture

This section explains the technologies and physical layout of the wallet service.

- **Framework**: Built on .NET 10 Web SDK with `Grpc.AspNetCore` for the RPC server
- **Database driver**: Direct PostgreSQL interactions via `Npgsql` and `Dapper`
- **Validation**: Incoming RPC requests are validated using `ProtoValidate`, except category requests, which use the custom `CategoryValidator` (name up to 100 characters, icon up to 20 emoji characters, matching the database columns)
- **Logging**: Idiomatic structured logging via ASP.NET Core ILogger

### Project structure

- `Services/`: gRPC service implementations (`Category`, `Transaction`, `User`, and `UserData` for the gateway-only purge and orphan listing)
- `Db/`: Database connection and pooling configurations
- `Models/`: Internal data models
- `Extensions/`: Date and decimal helpers
- `Utils/`: Stream that sends exports in 64 KB chunks
- `Observability/`: Prometheus gRPC interceptor and the loopback `/metrics` endpoint
- `Validation/`: Category request validation (plugged into `InfraCommon.Grpcx`, which provides server setup, interceptors and health checks)
- `Sql/`: Schema definitions, stored procedures, and role grants
- `Tests/`: Integration tests for the stored functions and handlers (xUnit), left out of the service build and the container image
- `Program.cs`: Application entrypoint and dependency wiring
- `wallet.csproj`: Dependency management

## Features

This section outlines the capabilities of the wallet service.

- **High-performance API**: Concurrent gRPC server built with modern .NET.
- **Automated validation**: Real-time payload validation via a gRPC interceptor to reject invalid requests early.
- **Relational integrity**: Uses PostgreSQL stored procedures to safely handle complex financial writes and consistency checks.
- **User purge**: `UserDataService.PurgeUser` deletes all of a user's categories, transactions, update history and totals, and `ListUserIds` feeds the Console orphan report. Both are called only by the gateway.
- **Graceful shutdown**: Safely drains active connections and closes database pools on OS signals.
- **Transaction listing**: Filters by type, category and an optional start and/or end date (each applied on its own). `sort_by` (`created_at` or `updated_at`) and `sort_direction` (`asc` or `desc`) are optional; when they are absent or unspecified the list is ordered by `created_at` descending. When there are more rows, the response has a `next_cursor`; send it back as `after` to get the next page. Page numbers still work.
- **Export**: Writes an `.xlsx` workbook (transactions plus edit history) for a date range of at most 366 days. `StreamTransactionsExport` sends it in chunks while it is being written, and a download the client cancels ends as `Cancelled`. The older `ExportTransactions` call is no longer implemented.
- **Categories**: A category can always be renamed or given a new icon. Changing its type is refused while any transaction or edit-history row uses it. Deleting is refused while transactions use it, but allowed when only edit history refers to it; that history then shows "Deleted category".

## Database security

- Operates strictly under the `wallet` schema of the shared `infra` database
- Connects using the `wallet_service` database role, which does **not** have direct `INSERT`, `UPDATE`, or `DELETE` permissions on tables
- All writes go through `security definer` database functions that return an `outcode`
- No foreign keys; the functions check and clean up linked rows
- `CHECK` constraints keep amounts above zero and category types at 1 (income) or 2 (expense)

## Getting started

This section explains how to run the wallet service locally.

### Prerequisites

- .NET 10 SDK
- PostgreSQL 18+ database instance
- Protocol buffer compilation tools if modifying definitions

### Database setup

The scripts in `Sql/` assume a PostgreSQL 18 database named `infra`. Create the database, then run the scripts as the database owner in this order:

```bash
createdb infra
for f in master user category transaction; do
  psql -d infra -v ON_ERROR_STOP=1 -1 -f Sql/$f.sql
done
```

They set up a new server. Re-running them is safe (tables and indexes use `if not exists`, and functions and grants are re-created), but it doesn't change existing tables: an existing database is changed only through one-off scripts.

The `wallet_service` role is created with a placeholder password, so set a real one with `alter role wallet_service password '…';`.

`wallet.reconcile_user(user_id)` recomputes a user's all-time, month and week totals from `wallet.transaction` and returns whether they had drifted. It is not granted to `wallet_service`; run it by hand as the schema owner.

### Configuration

Export these variables directly in your shell environment (see `.env.sample`; production passes the same keys with `--env-file`):

| Variable | Description | Required |
| :--- | :--- | :---: |
| `POSTGRES_URL` | Connection string for the PostgreSQL database. A `postgres://` URL accepts the query parameters `sslmode` (`disable`, `allow`, `prefer`, `require`, `verify-ca`, `verify-full`), `sslrootcert`, `sslcert`, `sslkey`, `channel_binding`, `application_name`, `connect_timeout` and `options`; any other parameter or value stops startup | **Yes** |
| `PORT` | The port on which the gRPC server will listen (Default: `7297`) | No |
| `INTERNAL_BIND_IP` | Private IP to listen on (the address the gateway dials). No default | **Yes** |
| `INTERNAL_AUTH_TOKEN` | Shared secret (32+ chars) the gateway must send as `authorization: Bearer <token>`. Same value on every service and the gateway | **Yes** |
| `INTERNAL_TLS_CERT` / `INTERNAL_TLS_KEY` | PEM certificate and key; enables TLS on the gRPC listener when both are set | No |
| `RPC_TIMEOUT_MS` | Upper bound per RPC (default `5000`). A shorter deadline sent by the gateway wins | No |
| `METRICS_ADDR` | `ip:port` of the separate plain-HTTP Kestrel endpoint that serves Prometheus `/metrics` (gRPC counts and latency by service, method and code, plus process and .NET metrics), scraped by the local Alloy. The gRPC port never serves it. Default `127.0.0.1:9297`; keep it on loopback, it has no authentication | No |

### Running locally

Run the service using the .NET CLI:

```bash
dotnet run
```

To watch for file changes and automatically rebuild and restart the server:

```bash
dotnet watch run
```

## Testing

The stored functions have integration tests in `Tests/`. They call the real handlers as the restricted `wallet_service` role, so a missing grant fails them too. They need a disposable PostgreSQL 18 database named `infra` and a superuser connection string, and they drop and re-create the `wallet` schema:

```bash
WALLET_TEST_POSTGRES_URL="postgres://postgres:<password>@127.0.0.1:5432/infra?sslmode=disable" dotnet run --project Tests
```

Never point them at a real database. Without the variable they are skipped.

## Deployment

The deploy workflow first runs the tests (`.github/workflows/test.yml`) against a fresh PostgreSQL 18 and stops if they fail. They don't run on pushes.

The service is containerized and deployed by a manually triggered GitHub Actions workflow (`.github/workflows/main.yml`, `workflow_dispatch`), which builds the image and runs it with Podman on the applications box. The deploy step asks [SIDS](https://github.com/Aditya-0011/SIDS) on the server to start the new image, using a token GitHub creates for that run, so there are no deploy secrets. SIDS checks that `/version` reports the new commit and puts the old container back if it doesn't. To go back to an older version, run the workflow with its full commit in the version field. The container runs with `--restart always`, so the rootless `podman-restart` user service brings it back after a reboot. That needs a one-time setup on the box: `sudo loginctl enable-linger <user>` and `systemctl --user enable --now podman-restart.service`.
