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
