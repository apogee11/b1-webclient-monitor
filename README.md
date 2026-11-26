# B1 Web Client Monitor

Passive, read-only monitor for the SAP Business One Web Client. One **detector** runs on each SAP server; a **central server** collects their data, stores it and serves the web UI. Nothing in SAP is modified.

## Install

Full guide with screenshots: [installation manual (PDF)](docs/installation-manual/Manual-Installation-B1Monitor.pdf).

The repository includes a ready-made build, so the servers need only Git: no .NET SDK, no Node.js, no internet access. Run in Windows PowerShell 5.1 **as administrator**, from the repository folder.

```powershell
# 1. On the central server
powershell -ExecutionPolicy Bypass -File .\installer\seidor-sbo-webclient-monitor-backend.ps1

# 2. On each SAP server
powershell -ExecutionPolicy Bypass -File .\installer\seidor-sbo-webclient-monitor-services.ps1

# 3. On each machine
powershell -ExecutionPolicy Bypass -File .\installer\verify-install.ps1
```

Then open `https://<central server>:8899/`.

Day-to-day operation (updates, certificates, backups, security, troubleshooting): [docs/operations.md](docs/operations.md).

## Repository layout

| Folder | Contents |
|---|---|
| `installer/` | Install, uninstall and verification scripts. This is what IT runs. |
| `release/` | Ready-made build used by the installers. |
| `docs/` | Installation manual and operations guide. |
| `src/` | Source code: central server and detector (.NET 10), web UI (`src/web`, SAPUI5). |
| `tests/` | Automated tests. |
| `build/` | Scripts to compile, test and regenerate `release/`. |

## Development

Needs the .NET 10 SDK and Node.js 22.

```powershell
.\build\build.ps1              # compile
.\build\test.ps1               # tests (-Real: install tests, administrator)
.\build\build-release.ps1      # regenerate release\ (commit it after changing code)
cd src\web; npm ci; npm test   # web UI tests
```
