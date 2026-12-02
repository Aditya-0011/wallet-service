# Wallet service

The backend for a personal income and expense tracker.

[![.NET Version](https://img.shields.io/badge/.NET-10.0-512BD4?style=flat-square&logo=dotnet)](https://dotnet.microsoft.com/)
[![gRPC](https://img.shields.io/badge/gRPC-API-244c5a?style=flat-square&logo=grpc)](https://grpc.io/)
[![PostgreSQL](https://img.shields.io/badge/Database-PostgreSQL-4169E1?style=flat-square&logo=postgresql)](https://www.postgresql.org/)

## Overview

The wallet service is the backend for a personal income and expense tracker, not an accounting or double-entry bookkeeping system. It records each user's income and expenses in categories, keeps running totals (all time, this month, this week), remembers every edit, and exports transactions. It orchestrates complex financial operations purely through locked-down PostgreSQL stored procedures to guarantee ACID compliance and absolute consistency.

## Architecture

This section explains the technologies and physical layout of the service.

- **Framework**: Built on .NET 10 Web SDK with `Grpc.AspNetCore` for the RPC server
- **Database driver**: Direct PostgreSQL interactions via `Npgsql` and `Dapper`
- **Validation**: Incoming RPC requests are validated using `ProtoValidate`, except category requests, which use the custom `CategoryValidator` (name up to 100 characters, icon up to 20 emoji characters, matching the database columns)
- **Logging**: Idiomatic structured logging via ASP.NET Core ILogger

### Project structure

- `Services/`: gRPC service implementations (`Category`, `Transaction`, `User`, and `UserData` for the gateway-only purge and orphan listing)
- `Db/`: Database connection and pooling configurations
- `Models/`: Internal data models
- `Extensions/`: Date and decimal helpers
- `Utils/`: Source-generated JSON serializer context
- `Observability/`: Prometheus gRPC interceptor and the loopback `/metrics` endpoint
- `Validation/`: Category request validation (plugged into `Contracts.Grpcx`, which provides server setup, interceptors and health checks)
- `Sql/`: Schema definitions, stored procedures, and role grants
- `Program.cs`: Application entrypoint and dependency wiring
- `wallet.csproj`: Dependency management

## Features

This section outlines the capabilities of the wallet service.

- **High-performance API**: Concurrent gRPC server built with modern .NET.
- **Automated validation**: Real-time payload validation via a gRPC interceptor to reject invalid requests early.
- **Relational integrity**: Uses PostgreSQL stored procedures to safely handle complex financial writes and consistency checks.
- **User purge**: `UserDataService.PurgeUser` deletes all of a user's categories, transactions, update history and totals, and `ListUserIds` feeds the Console orphan report. Both are called only by the gateway.
- **Graceful shutdown**: Safely drains active connections and closes database pools on OS signals.
- **Transaction listing**: Filters by type, category and an optional start and/or end date (each applied on its own). `sort_by` (`created_at` or `updated_at`) and `sort_direction` (`asc` or `desc`) are optional; when they are absent or unspecified the list is ordered by `created_at` descending.
- **Export**: Writes an `.xlsx` workbook (transactions plus edit history) for a date range of at most 366 days.
- **Categories**: A category can always be renamed or given a new icon. Changing its type is refused while any transaction or edit-history row uses it. Deleting is refused while transactions use it, but allowed when only edit history refers to it; that history then shows "Deleted category".

## Database security

- Operates strictly under its own isolated `wallet` schema of the shared `infra` database
- Connects using the `wallet_service` database role, which does **not** have direct `INSERT`, `UPDATE`, or `DELETE` permissions on tables
- All complex writes and balance updates are handled safely via strictly defined database functions
- `CHECK` constraints keep amounts above zero and category types at 1 (income) or 2 (expense); there are no foreign keys, linked rows are handled inside the functions

### Database setup

Run the files in `Sql/` as the schema owner, in this order:

1. `master.sql`: creates the `wallet_service` role and the `wallet` schema. Replace the placeholder password before running it, or change it afterwards with `alter role wallet_service with password '...'`
2. `user.sql`
3. `category.sql`
4. `transaction.sql`

`edit_category` reads `wallet.transaction` and `wallet.transaction_update` at runtime, so all four files must be applied before the service starts. Re-running a file is safe: tables and indexes use `if not exists` and functions are re-created.

`wallet.reconcile_user(user_id)` recomputes a user's all-time, month and week totals from `wallet.transaction` and returns whether they had drifted. It is not granted to `wallet_service`; run it by hand as the schema owner.

## Getting started

This section explains how to run the wallet service locally.

### Prerequisites

- .NET 10 SDK
- PostgreSQL 18+ database instance
- Protocol buffer compilation tools if modifying definitions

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

## Deployment

The service is containerized and leverages a manually triggered GitHub Actions workflow (`.github/workflows/main.yml`, `workflow_dispatch`) for builds and deployment to a remote VM using Podman. The container runs with `--restart always`, so the rootless `podman-restart` user service (with linger enabled, see `DEPLOYMENT.md`) brings it back after a reboot.
