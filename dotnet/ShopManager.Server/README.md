# ShopManager .NET server

Initial migration stage: .NET 10 LAN master API with the existing SQLite database location and compatible core schema.

Implemented in this stage:
- health check
- device pairing and hashed per-device tokens
- authenticated snapshot read model
- idempotent customer, payment and status operations

Not yet migrated: Windows desktop UI, inventory/item/job creation operations, intake PDF/PNG, invoices, licensing, backup/restore and device administration. The Python application remains the production fallback. Do not run both master services against the same live database until concurrency and backup tests are complete.

Requires .NET 10 SDK. Run:
dotnet run --project dotnet/ShopManager.Server/ShopManager.Server.csproj
