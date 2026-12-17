# ShopManager .NET migration

The .NET 10 Windows master and WPF desktop are being migrated on `rewrite/shopmanager-dotnet`. The original Python implementation and `main` branch remain intact until migration acceptance.

## Runtime and data compatibility

- Uses the existing Windows database: `%APPDATA%\\ShopManager\\shopmanager.sqlite3`.
- Android remains Java and continues to use the existing pairing, token, snapshot, and operation API contract.
- Do not run the Python and .NET master services against the same live database at the same time.
- The LAN service listens on port 8765. Use a trusted private LAN only; TLS is required before exposing it outside that boundary.

## Implemented in .NET

- .NET 10 LAN master API, SQLite schema initialization, legacy-column migrations, pairing, hashed device tokens, idempotent operations, and audit records.
- Android-compatible customer, item, repair, stock receipt, status, payment, and snapshot operations.
- Loopback-only Windows master operations for intake, inventory consumption, financial totals, customer/job maintenance, settings, password management, and device administration.
- Verified database backup and restore, pre-restore safety backup, daily backup worker, and 30-backup retention.
- WPF desktop dashboard and customer, inventory, repair, invoice, reporting, settings, backup, and paired-device screens.
- Repair intake checklist, device catalog selection, intake PDF/HTML/PNG archive, invoice and report PDF/HTML export, and local app-password protection compatible with the Python PBKDF2 format.
- Currency and the three legacy desktop themes (navy neon, simple dark, light) are stored in the shared settings table.
- Windows CI builds server and WPF, runs API smoke tests, publishes a self-contained x64 package, compiles the Inno Setup installer, and uploads the artifact.

## Acceptance gates before removing Python

1. Complete a side-by-side workflow audit against every Python desktop action and resolve remaining behavioral differences.
2. Integrate Kaliia account sign-in/session refresh and server-authoritative entitlement checks. The entitlement client must not be treated as complete until every write path is enforced.
3. Validate Android compatibility on physical devices over LAN, including retries, duplicate operations, revoked devices, and offline/reconnect behavior.
4. Test schema migration and restore against copies of real-world databases, including rollback and active-client scenarios.
5. Validate installer first install, upgrade, repair, uninstall, and preservation of user data.
6. Complete manual usability and regression testing on supported Windows versions.

Python files, Python dependencies, and the Python test workflow must remain until all acceptance gates pass. The PR must remain a draft until then.
