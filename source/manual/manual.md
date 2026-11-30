# B1 Web Client Monitor: installation manual

Run every command in **Windows PowerShell 5.1 as administrator**. The installers open a window, so use a desktop or RDP session.

# 1. Architecture and requirements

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

Install **one detector on each SAP server** and **one central server**. A detector reads the local Web Client logs, lists local processes and checks local ports. It connects to nothing in SAP. It sends what it sees to the central server, which stores the history and serves the web UI. Nothing connects into the SAP servers.

The central server can be a separate machine or one of the SAP servers.

<div class="sin-corte">

| Port | Direction | Use |
|---|---|---|
| 8899/TCP (default, you can change it) | SAP servers and browsers to the central server | HTTPS: detector data and web UI. **IT must allow this inbound.** |
| 8901/TCP | Local on each SAP server | Detector local API. Listens on 127.0.0.1 only. Nothing to open. |

</div>

**Requirements**

- Windows Server 2019 or later (x64), administrator rights, a desktop or RDP session.
- Git, to clone the repository.
- Nothing else. The repository holds a ready-made build, so you need no .NET SDK, no Node.js and no internet access on the servers.
- No SQL Server and no SAP user.

**Get the code.** Clone into a short path such as `C:\src`.

```powershell
cd C:\src
git clone https://github.com/apogee11/b1-webclient-monitor.git
cd b1-webclient-monitor
```

## The two folders

Each installer asks for two folders. Choose them with care.

| Folder | Holds | Size |
|---|---|---|
| **Install folder** | Program files only: the monitor and its runtime. | About 100 MB. Does not grow. |
| **Data folder** | History database, configuration, certificate, logs. | **Grows.** Put it on a disk with free space. |

The central server keeps history for **30 days** and up to **1024 MB** by default. It deletes the oldest data first. You can change both later in the monitor, under Settings. Plan for several GB free on the data disk, since logs and temporary files come on top. The detector's data folder is much smaller.

# 2. Install the central server

**[On the central server]** In the repository folder:

```powershell
powershell -ExecutionPolicy Bypass -File .\installer\seidor-sbo-webclient-monitor-backend.ps1
```

The installer opens a three-step wizard: **Settings**, **Installing**, **Result**.

<figure><img src="img-en/central-installer.png" alt="Central server installer, settings step" style="max-width:50%"><img src="img-en/central-installed.png" alt="Central server installer, result step" style="max-width:50%;margin-top:3mm"><figcaption>Central server installer: the settings (top) and the result (bottom).</figcaption></figure>

| Field | What to enter |
|---|---|
| **Name of this machine** | Keep the computer name. Use another name only if the SAP servers cannot resolve it. It goes into the certificate. |
| **HTTPS port** | Keep 8899 unless another program uses it. |
| **Install folder** | Program files. See section 1. |
| **Data folder** | History and logs. Choose a disk with free space. |
| **Certificate** | **self-signed** (default), or **my own (.pfx)**. For your own, enter the **.pfx file** and its **.pfx password**. |

Problems show in red under the field, and **Install** stays disabled until they are fixed. Click **Install**. It takes about 20 seconds. When it finishes, click **Next**. The result step says whether the install worked. Click **Copy** to copy the address (for example `SERVER:8899`): you paste it into each detector installer. Then click **Close**. If the install failed, the result step shows why; click **Back** to try again.

# 3. Install the detector on each SAP server

**[On each SAP server]** Clone the repository there too (section 1). Then, in the repository folder:

```powershell
powershell -ExecutionPolicy Bypass -File .\installer\seidor-sbo-webclient-monitor-services.ps1
```

The installer opens a four-step wizard: **Connection**, **Folders and services**, **Installing**, **Result**.

<figure><img src="img-en/detector-installer.png" alt="Detector installer, connection step" style="max-width:50%"><img src="img-en/detector-services.png" alt="Detector installer, folders and services step" style="max-width:50%;margin-top:3mm"><img src="img-en/detector-installed.png" alt="Detector installer, result step" style="max-width:50%;margin-top:3mm"><figcaption>Detector installer: connection, services and result.</figcaption></figure>

**Step 1, Connection.**

| Field | What to enter |
|---|---|
| **Central server address** | Paste the address copied at the end of the central server install (`SERVER:8899`). |
| **Name of this detector** | How this server appears on the central server. Defaults to the computer name. Use a different name on each server. |

Click **Test connection**. The result appears under the button. **Next** is enabled only when the connection works.

**Step 2, Folders and services.**

| Field | What to enter |
|---|---|
| **Web Client logs folder** | Fine as it is, unless the Web Client is installed elsewhere. |
| **Install folder** and **Data folder** | See section 1. |
| **Local API port** | Keep 8901 unless another program uses it. |

The grid lists the SAP services with their ports, and the Service Layer nodes found on this machine. The **Check** column says whether something is listening on each port. Untick the services that do not run on this server: a ticked service that is not running is reported as down. Click **Install**, then **Next** to see the result.

# 4. Verify

From the repository folder on each machine:

```powershell
powershell -ExecutionPolicy Bypass -File .\installer\verify-install.ps1
```

The last line must read `RESULT: PASSED`. On a SAP server it also checks the connection to the central server. A warning about "No sniffer" is normal.

Open `https://<central server>:8899/` from a browser. The certificate is self-signed, so the browser shows a warning: choose **Advanced**, then **Proceed**. Each SAP server must appear as a detector.

# 5. Uninstall

Remove the detectors first, the central server last. Removing a detector stops monitoring that SAP server. Removing the central server stops the web UI and the history.

Run each uninstaller from its **install folder**. It opens a window. Click **Uninstall**. Tick **Also delete the data folder** only if you want to erase the history and logs. This cannot be undone. Nothing in SAP is changed.

**[On each SAP server]**

```powershell
cd "C:\Program Files\Seidor\B1WebClientMonitor\Detector"
powershell -ExecutionPolicy Bypass -File .\seidor-sbo-webclient-monitor-services-uninstall.ps1
```

<figure><div style="display:flex;gap:3mm;justify-content:center;align-items:flex-start"><img src="img-en/detector-uninstall.png" alt="Detector uninstall window" style="width:49%"><img src="img-en/central-uninstall.png" alt="Central server uninstall window" style="width:49%"></div><figcaption>Uninstall windows: detector (left) and central server (right).</figcaption></figure>

**[On the central server]**

```powershell
cd "C:\Program Files\Seidor\B1WebClientMonitor\ServidorCentral"
powershell -ExecutionPolicy Bypass -File .\seidor-sbo-webclient-monitor-backend-uninstall.ps1
```

If you chose other folders during install, run the script from the install folder you chose.
