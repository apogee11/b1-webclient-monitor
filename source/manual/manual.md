# B1 Web Client Monitor: installation manual

Run every command in **Windows PowerShell 5.1 as administrator**, in a desktop or RDP session.

# 1. Architecture

<figure>
<svg viewBox="0 0 760 290" xmlns="http://www.w3.org/2000/svg" style="width:100%;max-width:175mm;font-family:Segoe UI,Arial,sans-serif" role="img" aria-label="Architecture: each SAP server runs its own detector. All detectors send data over HTTPS to the one central server.">
  <defs><marker id="ar" markerWidth="10" markerHeight="8" refX="9" refY="4" orient="auto"><path d="M0,0 L10,4 L0,8 z" fill="#1d2733"/></marker></defs>
  <rect x="8" y="10" width="440" height="270" rx="8" fill="#eef4fb" stroke="#0a5cad" stroke-width="1.5"/>
  <text x="228" y="34" text-anchor="middle" font-size="14" font-weight="600">SAP servers</text>

  <rect x="24" y="48" width="408" height="106" rx="6" fill="#fff" stroke="#8a97a6"/>
  <text x="228" y="68" text-anchor="middle" font-size="13" font-weight="600">Web Client server</text>
  <rect x="40" y="82" width="170" height="56" rx="5" fill="#f6f8fb" stroke="#8a97a6"/>
  <text x="125" y="107" text-anchor="middle" font-size="12">SAP Web Client</text>
  <text x="125" y="124" text-anchor="middle" font-size="11" fill="#5a6775">gate, tcli, auth...</text>
  <rect x="246" y="82" width="170" height="56" rx="5" fill="#fff" stroke="#0a5cad" stroke-width="1.5"/>
  <text x="331" y="116" text-anchor="middle" font-size="13" font-weight="600">Detector</text>
  <path d="M246,110 L212,110" stroke="#1d2733" stroke-width="1.5" marker-end="url(#ar)" fill="none"/>

  <rect x="24" y="166" width="408" height="106" rx="6" fill="#fff" stroke="#8a97a6"/>
  <text x="228" y="186" text-anchor="middle" font-size="13" font-weight="600">Service Layer server</text>
  <rect x="40" y="200" width="170" height="56" rx="5" fill="#f6f8fb" stroke="#8a97a6"/>
  <text x="125" y="233" text-anchor="middle" font-size="12">SAP Service Layer</text>
  <rect x="246" y="200" width="170" height="56" rx="5" fill="#fff" stroke="#0a5cad" stroke-width="1.5"/>
  <text x="331" y="234" text-anchor="middle" font-size="13" font-weight="600">Detector</text>
  <path d="M246,228 L212,228" stroke="#1d2733" stroke-width="1.5" marker-end="url(#ar)" fill="none"/>

  <rect x="570" y="60" width="182" height="190" rx="8" fill="#eaf6ee" stroke="#1d6b34" stroke-width="1.5"/>
  <text x="661" y="84" text-anchor="middle" font-size="14" font-weight="600">Central server</text>
  <rect x="586" y="100" width="150" height="40" rx="5" fill="#fff" stroke="#8a97a6"/>
  <text x="661" y="125" text-anchor="middle" font-size="12">Backend</text>
  <rect x="586" y="150" width="150" height="40" rx="5" fill="#fff" stroke="#8a97a6"/>
  <text x="661" y="175" text-anchor="middle" font-size="12">Web UI</text>
  <rect x="586" y="200" width="150" height="40" rx="5" fill="#fff" stroke="#8a97a6"/>
  <text x="661" y="225" text-anchor="middle" font-size="12">History</text>

  <path d="M416,110 L520,110 L520,140 L570,140" stroke="#1d2733" stroke-width="1.8" marker-end="url(#ar)" fill="none"/>
  <path d="M416,228 L520,228 L520,180 L570,180" stroke="#1d2733" stroke-width="1.8" marker-end="url(#ar)" fill="none"/>
  <text x="494" y="100" text-anchor="middle" font-size="11" font-weight="600">HTTPS 8899</text>
  <text x="494" y="248" text-anchor="middle" font-size="11" font-weight="600">HTTPS 8899</text>
</svg>
<figcaption>Each SAP server has its own detector. All detectors send to the one central server.</figcaption>
</figure>

Install **one central server** and **one detector on each SAP server**. The central server can be one of the SAP servers. Detectors only read: nothing in SAP changes and nothing connects into the SAP servers.

<div class="sin-corte">

| Port | Direction | Use |
|---|---|---|
| 8899/TCP (default, you can change it) | SAP servers and browsers to the central server | HTTPS: detector data and web UI. **IT must allow this inbound.** |
| 8901/TCP | Local on each SAP server | Detector local API. Listens on 127.0.0.1 only. Nothing to open. |

</div>

## The two folders

| Folder | Holds | Size |
|---|---|---|
| **Install folder** | Program files. | About 100 MB. |
| **Data folder** | History, configuration, certificate, logs. | **Grows.** Use a disk with several GB free. |

The central server keeps **30 days** of history, up to **1024 MB**, and deletes the oldest first. Change this in the web UI, under Settings. The detector's data folder is much smaller.

# 2. Install the central server

**[On the central server]** In the repository folder:

```powershell
.\installer\seidor-sbo-webclient-monitor-central-server.ps1
```

<figure><img src="img-en/central-installer.png" alt="Central server: settings" style="max-width:72%"><figcaption>Central server: settings.</figcaption></figure>

| Field | What to enter |
|---|---|
| **Name of this machine** | Keep the computer name unless the SAP servers cannot resolve it. |
| **HTTPS port** | Keep 8899 unless another program uses it. |
| **Install folder**, **Data folder** | See section 1. |

Fix anything shown in red, click **Install**, then **Next**.

On the result page, click **Copy** to copy the address (for example `SERVER:8899`). Each detector installer asks for it. Click **Next**.

<figure><img src="img-en/central-installed.png" alt="Central server: result" style="max-width:72%"><figcaption>Central server: result.</figcaption></figure>

Browsers need the server certificate. The proposed file is `B1Monitor-<computer name>.cer` on the desktop. Click **Save certificate**.

<figure><img src="img-en/central-certificate.png" alt="Central server: certificate" style="max-width:72%"><figcaption>Central server: certificate.</figcaption></figure>

The last page shows how to import the certificate and the address for the detectors. Click **Finish**.

<figure><img src="img-en/central-finish.png" alt="Central server: setup complete" style="max-width:72%"><figcaption>Central server: setup complete.</figcaption></figure>

A copy of the certificate stays on the central server: `C:\Program Files\Seidor\B1WebClientMonitor\Certificate\central-server.cer`. Unattended install (`-Silencioso`): add `-ArchivoCertificado <file>.cer`.

<div class="aviso">

If a reinstall changes the certificate, the installer warns you. Reinstall every detector and import the new `.cer` on every computer that opens the web UI.

</div>

## Trust the certificate

Do this as administrator on **every computer that opens the web UI**. Copy the `.cer` file there first. The screenshots are from a Spanish Windows.

<div class="sin-corte">

**1.** Double-click the `.cer` file and click **Install Certificate...**.

<figure><img src="img-en/import-1-certificate.png" alt="Certificate window" style="width:55mm"><figcaption>Certificate window.</figcaption></figure>

</div>

<div class="sin-corte">

**2.** Choose **Local Machine** and click **Next**. Accept the administrator prompt if Windows shows one.

<figure><img src="img-en/import-2-store-location.png" alt="Store location" style="width:72mm"><figcaption>Store location.</figcaption></figure>

</div>

<div class="sin-corte">

**3.** Choose **Place all certificates in the following store**, click **Browse...**, select **Trusted Root Certification Authorities** and click **OK**.

<figure><img src="img-en/import-3-select-store.png" alt="Select certificate store" style="width:40mm"><figcaption>Select certificate store.</figcaption></figure>

</div>

<div class="sin-corte">

**4.** Check that the store is shown and click **Next**.

<figure><img src="img-en/import-4-store-chosen.png" alt="Store chosen" style="width:72mm"><figcaption>Store chosen.</figcaption></figure>

</div>

<div class="sin-corte">

**5.** Click **Finish**.

<figure><img src="img-en/import-5-finish.png" alt="Finish the import" style="width:72mm"><figcaption>Finish the import.</figcaption></figure>

</div>

<div class="sin-corte">

**6.** The message **The import was successful** appears. Click **OK**.

<figure><img src="img-en/import-6-success.png" alt="Import successful" style="width:44mm"><figcaption>Import successful.</figcaption></figure>

</div>

Restart the browser and open `https://<server name>:8899/`.

# 3. Install the detector on each SAP server

**[On each SAP server]** In the repository folder:

```powershell
.\installer\seidor-sbo-webclient-monitor-services.ps1
```

<figure><img src="img-en/detector-installer.png" alt="Detector: connection" style="max-width:72%"><figcaption>Detector: connection.</figcaption></figure>

| Field | What to enter |
|---|---|
| **Central server address** | The address copied from the central server install (`SERVER:8899`). |
| **Name of this detector** | Name shown in the web UI. Different on each server. |

Click **Test connection**, then **Next**.

<div class="sin-corte">

<figure><img src="img-en/detector-services.png" alt="Detector: folders and services" style="max-width:72%"><figcaption>Detector: folders and services.</figcaption></figure>

</div>

| Field | What to enter |
|---|---|
| **Web Client logs folder** | Change it only if the Web Client is installed elsewhere. |
| **Install folder**, **Data folder** | See section 1. |
| **Local API port** | Keep 8901 unless another program uses it. |

Untick the services that do not run on this server: a ticked service that is not running is reported as down. Click **Install**, then **Next**.

<figure><img src="img-en/detector-installed.png" alt="Detector: result" style="max-width:72%"><figcaption>Detector: result.</figcaption></figure>

# 4. Verify

From the repository folder on each machine:

```powershell
.\installer\verify-install.ps1
```

The last line must read `RESULT: PASSED`. A "No sniffer" warning is normal.

Open `https://<server name>:8899/`. Each SAP server must appear as a detector. On a certificate warning, check that you imported the certificate (section 2) and used the server name.

# 5. Uninstall

Remove the detectors first, the central server last. Run each uninstaller from its install folder and click **Uninstall**.

Tick the delete box only to erase the data (history, certificate, logs). **This cannot be undone.**

<div class="sin-corte">

**[On each SAP server]**

```powershell
cd "C:\Program Files\Seidor\B1WebClientMonitor\Detector"
.\seidor-sbo-webclient-monitor-services-uninstall.ps1
```

</div>

<figure><div style="display:flex;gap:3mm;justify-content:center;align-items:flex-start"><img src="img-en/detector-uninstall.png" alt="Detector uninstall window" style="width:49%"><img src="img-en/central-uninstall.png" alt="Central server uninstall window" style="width:49%"></div><figcaption>Uninstall windows: detector (left) and central server (right).</figcaption></figure>

**[On the central server]**

```powershell
cd "C:\Program Files\Seidor\B1WebClientMonitor\ServidorCentral"
.\seidor-sbo-webclient-monitor-central-server-uninstall.ps1
```
