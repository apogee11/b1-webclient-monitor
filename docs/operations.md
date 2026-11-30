# Operations guide

Installation itself is covered by the [installation manual](Installation-Manual.pdf).

In this guide `<inst>` is the install folder (default `C:\Program Files\Seidor\B1WebClientMonitor\{ServidorCentral|Detector}`). The product has no `.exe` of its own: each assembly is run with the bundled Microsoft runtime.

```powershell
& "<inst>\runtime\dotnet.exe" "<inst>\app\B1Monitor.Backend.dll" <subcommand> ...      # or B1Monitor.Detector.dll
```

## What gets installed

| Part | Scheduled task | Account |
|---|---|---|
| Central server (`B1Monitor.Backend.dll`, ASP.NET Core, no IIS, web UI in `app\dist\`) | `SeidorB1MonitorBackend` | `NT AUTHORITY\LOCAL SERVICE` |
| Detector (`B1Monitor.Detector.dll`) | `SeidorB1MonitorDetector` | `LOCAL SERVICE` by default (reads the Web Client logs); `SYSTEM` with `-ConSniffer` (opens raw sockets) |

- Each detector pushes events over outbound HTTPS to the central server. SAP servers need no inbound port.
- Tasks start with the machine (30 s delay) and have no time limit. A trigger repeating every 2 minutes restarts a process that died. `Stop-ScheduledTask` is therefore temporary; use `Disable-ScheduledTask` or uninstall to stop for good.
- State: `Get-ScheduledTask SeidorB1Monitor* | Get-ScheduledTaskInfo`.
- API documentation: `https://<central server>:8899/api/docs`.

## Signatures and antivirus

The package contains only managed assemblies plus Microsoft's .NET runtime; the only `.exe` is `runtime\dotnet.exe`, and every native binary has a valid Microsoft signature. SQLite is Windows' own `winsqlite3.dll`. The `.ps1` scripts and the product's managed `.dll` files are **not signed**.

- Downloaded files may be blocked: `Get-ChildItem -Recurse . | Unblock-File`.
- Run scripts directly from PowerShell: `.\<script>.ps1`.
- A behavioural antivirus may flag a `dotnet.exe` running from `Program Files\Seidor`, or raw sockets (only with `-ConSniffer`). `verify-install.ps1` checks the runtime signatures.
- The installers only register the scheduled task; they create no firewall rule. Task names and folders are validated, so an SAP task or service is never touched.

## Installer options

Both installers open a window. They also run unattended (`-Silencioso`), accept answer files (`-Respuestas`), and the detector takes `-Backend https://server:port`. `Get-Help .\installer\<script>.ps1 -Full` lists every parameter and exit code.

## Updating

There is no live update: reinstall with `-Reinstalar`, which keeps the data.

1. Back up the data folders (see Backups). There is no automatic rollback.
2. `git pull`, then update the **central server first**: `...-central-server.ps1 -Reinstalar` (same `-Respuestas` / `-ClaveAlta` as before, if used). Database, settings and certificate are reused.
3. Then **each detector**: `...-services.ps1 -Backend https://server:port -Reinstalar`. Its token is kept.
4. Run `verify-install.ps1` and check that the detectors show as online.

The central server accepts detectors of the current and previous version, so not everything has to be updated at once.

## Detector registration

**Shared key** (default, for test environments): fixed, reusable, no expiry. The central installer registers it and the detector installer presents it. The default is in `installer\comun.ps1`; change it with `-ClaveAlta` on both installers. It is not a strong secret: anyone with network access to the port who knows it can register a detector. Reinstalling a detector with the same name rotates its token.

**One-time codes** (production), on the central server as administrator:

```powershell
& "<inst>\runtime\dotnet.exe" "<inst>\app\B1Monitor.Backend.dll" cadena --respuestas "<inst>\respuestas-instalacion.ini"
```

Options: `--ttl 24h|90m|7d|<seconds>` (10 minutes to 7 days), `--etiqueta <text>`, `--host <name>`, `--reemplazar`, `--json`. Use the resulting string in the detector installer with `-Cadena 'b1monitor://...'` or `-ArchivoCadena`, and treat it as a secret.

## Changing the central server address

1. If the port or public name changes, reinstall the central server keeping the data. A new name must be in the certificate (see below).
2. On each detector: `-Reinstalar -Backend https://<new name>:<port>`. The token is reused.

## Replacing a detector token

- With the shared key: register again with the same name.
- With one-time codes: `cadena --respuestas <ini> --reemplazar`.
- Then uninstall the detector deleting its data (`-BorrarDatos`) and reinstall it.
- To remove a detector for good, revoke it (see Security).

## Trusting the certificate in browsers

The central server always creates its own self-signed certificate; you cannot supply another one. To remove the browser warning, import its public part (`.cer`, no private key) on each computer that opens the web UI: double-click it, **Install Certificate**, **Local Machine**, store **Trusted Root Certification Authorities**. Or, as administrator: `Import-Certificate -FilePath <file>.cer -CertStoreLocation Cert:\LocalMachine\Root`.

Get the file from:

- the last step of the installer wizard (or `-ArchivoCertificado <file>.cer` when unattended);
- later, the copy on the central server: `C:\Program Files\Seidor\B1WebClientMonitor\Certificate\central-server.cer` (removed on uninstall, restored on reinstall);
- or, as administrator: `& "<inst>\runtime\dotnet.exe" "<inst>\app\B1Monitor.Backend.dll" cert --respuestas "<inst>\respuestas-instalacion.ini" --exportar C:\path\file.cer`.

The certificate covers the machine name, its full name, `localhost`, the IP addresses the machine had when it was created and the name entered in the installer. Use one of those in the browser.

## Renewing the certificate

The self-signed certificate lasts 5 years.

```powershell
& "<inst>\runtime\dotnet.exe" "<inst>\app\B1Monitor.Backend.dll" cert --renovar --respuestas "<inst>\respuestas-instalacion.ini"   # as administrator
Stop-ScheduledTask SeidorB1MonitorBackend; Start-ScheduledTask SeidorB1MonitorBackend
```

The fingerprint changes, so every detector must be reinstalled with `-Reinstalar -Backend https://server:port` to pin the new one, and browsers must import the new certificate (export it again with the `--exportar` command above, which also refreshes the copy if you give its path).

Reinstalling the central server with a name the certificate does not cover, or over a certificate that was not self-signed (older versions), also creates a new certificate, with the same consequences; the installer warns when that happens. A certificate in `tls\` not owned by Administrators, SYSTEM, LOCAL SERVICE or the account running the program is deleted and replaced.

## Settings

In the UI under **Settings**, or `GET/PUT /api/settings` (`PUT` needs the header `X-Monitor: 1`): central server name (shown as the page title and in alert emails), `retention_seconds` (default 30 days), `purge_interval_seconds` (60), `max_db_mb` (1024; 0 = no limit), server aliases and email alerts. They are stored in `runtime_settings.json`; alert settings are in `avisos.json`.

`config.json` changes need the task restarted. Main keys: `listen_host`, `listen_port`, `data_dir`, `public_host`, `ui_dist`, `tls.enabled`, `tls.dir`, `tls.names`, `tls.ips`.

## Security

- **TLS**: self-signed ECDSA P-256 certificate in `<data>\tls\servidor.pfx`; its password is protected with machine DPAPI and the folder is restricted by ACL. TLS 1.2 or later. Detectors accept only that certificate (pinned SHA-256 fingerprint). The detector installer reads the fingerprint on first use, so install from a trusted network.
- **Registration**: each detector gets its own token; only its hash is stored. Failed attempts are rate limited.
- **Revoke** a detector: `DELETE /api/detectors/<name>` from the central server itself, with header `X-Monitor: 1`.
- **No user authentication**: anyone who can reach the port can read the history. Restrict it with the firewall. Settings, alerts and history deletion only require the header `X-Monitor: 1`, so anyone who can reach the port can change them. Issuing codes and revoking detectors are accepted only from the central server itself.
- **Stored data**: event summaries only, never headers or bodies. Sensitive URL parameters and session ids are masked.
- **Alert email**: the SMTP password is stored encrypted (machine DPAPI). Host, user, sender and recipients are plain text in the data folder.

## Backups

Disable and stop the task first, and never copy while the process is writing.

- Central server (`C:\ProgramData\Seidor\B1WebClientMonitor\ServidorCentral`): `monitor.sqlite` (and `-wal` / `-shm`), `runtime_settings.json`, `avisos.json`, `topology.json` if present, `config.json`, `tls\`. `tls\` holds the private key: restrict access to the copy.
- Detector (`C:\ProgramData\Seidor\B1WebClientMonitor\Detector`): `config.json`, `detector.token` (secret), `detector.sqlite`.

## Troubleshooting

| Symptom | Cause and fix |
|---|---|
| The script requires administrator rights | Open PowerShell with "Run as administrator". |
| Script execution disabled, or unknown publisher | Run `Set-ExecutionPolicy -Scope Process Bypass` (that window only) and `Unblock-File`. |
| "Install" button stays disabled | Read the red message next to the field: port in use, protected or overlapping folder, task already installed. |
| Already installed | Repeat with `-Reinstalar` (keeps data) or run the uninstall script. |
| Port in use | Choose another port or stop the owner (`Get-NetTCPConnection -LocalPort 8899`). |
| Detector: server does not respond | Check name, port, DNS, the firewall rule on the central server and the pinned fingerprint (`-Reinstalar -Backend ...` reads it again). |
| Registration key not valid | `-ClaveAlta` must match on both installers. |
| Detector name in use (409) | One-time codes only: choose another `-Nombre` or use `--reemplazar`. |
| Detectors stop sending after renewing the certificate | Expected: reinstall them with `-Reinstalar -Backend ...`. |
| Detector installed but no data | Run the detector's `status` subcommand (last send, queue, drops); check the Web Client log folder and service ports. |
| Central server task does not start | Read `<data>\arranque-error.log` and `Get-ScheduledTaskInfo` (`LastTaskResult`). `LOCAL SERVICE` must read `<inst>` and `<data>\tls` and write `<data>`. |
| SQLite older than 3.24 | Install Windows updates. |

## Limits

- TLS traffic is not decrypted and SQL Server is not monitored.
- Ingest requests: 8 MiB maximum. Live clients: 64 at once.
- A 7-day database at about 50 events per second takes several GB; see `max_db_mb`.
- Stopping a task ends the process without a clean shutdown; no confirmed data is lost.
