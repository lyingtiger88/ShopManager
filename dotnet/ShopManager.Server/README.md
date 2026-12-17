# ShopManager .NET server

.NET 10 migration of the ShopManager LAN master API. The service uses the same Windows data directory and SQLite filename as the Python master:

`%APPDATA%\ShopManager\shopmanager.sqlite3`

The Python implementation remains the fallback and must not be run at the same time against the live database until the migration is complete and the backup/restore procedure has been validated.

## Implemented

- `GET /health`
- `POST /pair`: per-device random token, stored as SHA-256 hash
- `GET /snapshot`: authenticated master read model
- `POST /operation`: idempotent operations for customer creation, item creation, repair creation/intake, stock receipt/consumption, job totals/status/payment, customer update/delete, and repair update/delete
- `GET /backups`: authenticated backup listing; `POST /backups`: loopback-only verified backup creation; loopback restore validates integrity and creates a safety backup first\n- Loopback-only `/local/operation`, `/local/devices`, and `/local/devices/{id}/revoke` for Windows master actions and device administration
- Pairing and operation audit records; paired-device last-seen timestamps
- Automatic verified backup if none exists, then at least once every 24 hours; retain latest 30 backups
- Initial WPF desktop shell with dashboard, customer/item/repair lists, customer selection, searchable device-catalog selection, full repair-intake checklists (including keypad and physical-condition checks), item creation, stock receipt, status/payment updates, backup listing/creation/restore, paired-device revocation, local settings, and Python-compatible PBKDF2 app-password verification\n- Windows CI restore, server build, WPF build, and runtime API smoke tests

## Still to migrate

- Windows desktop UI and its complete workflows
- Intake PDF/PNG archive and invoice generation/export
- Licensing/account session integration (the C# entitlement client is ported but not yet wired into an account/session UI)
- Device administration UI (list/revoke)
- Verified restore workflow and migration of existing databases on real customer installations
- Android end-to-end compatibility tests on a real device/network

## Development

Requires .NET 10 SDK.

```powershell
dotnet run --project dotnet/ShopManager.Server/ShopManager.Server.csproj
```

The server listens on port 8765. Pairing tokens are created at startup in `%APPDATA%\ShopManager\pairing_token.txt`. Use a trusted private LAN only; HTTPS/TLS must be added before exposing the service beyond a private network.
