# Home Network Dashboard (v1 prototype)

Windows app that shows every device on your home network, flags new arrivals,
and lets you give devices friendly names.

## How it works

| Layer | What | Needs |
|---|---|---|
| Local scan | Ping sweep + Windows ARP table. Finds devices on this PC's subnet/VLAN only. | Nothing; works on any router |
| Router plugin | Reads the router's client list. Sees every VLAN. | A supported router + API key |

Plugins implement `IRouterProvider` (`src/NetDash.Core/Models.cs`). v1 ships UniFi (read-only).

## Projects

- `NetDash.Core`: scanner, vendor lookup, device memory, settings, merge logic
- `NetDash.UniFi`: UniFi Network local Integration API plugin
- `NetDash.Cli`: test harness, prints one refresh as a table
- `NetDash.App`: WPF dashboard

## Build and run

```
dotnet run --project src/NetDash.App
```

## Connecting your UniFi router (API key)

The local scan works without a key. To see every device on every network (VLAN),
connect the app to your UniFi console with an API key.

### 1. Create the key on your UniFi console

1. In a browser, open your console's local address (usually `https://192.168.1.1`)
   and sign in with an **administrator** account. The key gets the same
   permissions as the account that creates it.
2. Open the **UniFi Network** app, then go to **Settings → Control Plane → Integrations**.
3. Click **Create API Key**, give it a name like `Home Network Dashboard`, and create it.
4. **Copy the key right away.** UniFi shows it only once. If you lose it, delete
   it and create a new one.

Notes:
- The key has to come from the console itself. Keys made at **unifi.ui.com**
  (Site Manager / cloud) are a different kind and won't work.
- Requires a recent UniFi Network version (9.x or newer). If you don't see
  **Integrations**, update UniFi Network and UniFi OS first.
- Menu names can change between UniFi versions. If the path above doesn't
  match, look for "Integrations" or "API" under Settings.

### 2. Add the key to the app

1. Open Home Network Dashboard and open **Router settings**.
2. **Console address**: your console's IP (for example `192.168.1.1`).
3. **API key**: paste the key you copied.
4. Click **Test connection**. When it succeeds, click **Save**.

The key is encrypted for your Windows account (DPAPI) and saved in
`%LOCALAPPDATA%\HomeNetDashboard\settings.json`. It is never stored in this repo.
**Disconnect** removes it.

### Command-line tool (NetDash.Cli)

The CLI reads the key from environment variables instead:

```powershell
$env:UNIFI_HOST = "192.168.1.1"
$env:UNIFI_API_KEY = "paste-your-key-here"
dotnet run --project src/NetDash.Cli
```

## Device maker list (one-time manual step)

IEEE's server blocks scripted downloads, so get it in a browser:

1. Open https://standards-oui.ieee.org/oui/oui.csv and save it.
2. Put it at `src/NetDash.Core/Data/oui.csv`.
3. Rebuild. It's bundled into the app automatically.

## Data

Stored in `%LOCALAPPDATA%\HomeNetDashboard\`:
- `devices.json`: remembered devices, custom names, first/last seen
- `settings.json`: UniFi address, API key (DPAPI-encrypted to your Windows account), pinned console certificate

Set `NETDASH_DATA_DIR` to use a different folder (handy for testing).
