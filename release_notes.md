# WinNetControl v3.4.0

A major release focused on professional-grade internet & network control, native Windows integration, stability, and UI/UX polish.

## What's New 🚀

- **WFP Filters Manager (`Security → WFP Filters`)**
  - Enumerates all live Windows Filtering Platform (BFE) filters via streaming `netsh wfp show state` XML with friendly Provider, Layer, SubLayer, and Field names.
  - Native `fwpuclnt.dll` snapshot-backed **Enable / Disable**, **Permanent Delete**, and **Add Custom Block/Permit Filter** controls.
  - Dynamic Provider/Layer filters, State/Action filters, pagination (`100/page`), details inspector, XML copy, JSON export, and **Re-enable All Disabled**.

- **Internet Fix & Repair Center (`Internet Fix`)**
  - Live **5-stage Connectivity Pipeline** (`Adapter → Gateway → DNS Lookup → Public IP → HTTPS Web`) with automatic diagnosis hints and before/after verification.
  - **4 smart repair modes**: Quick Internet Fix, Proxy & Kill-Switch Rescue, Restart Adapters & Services, and Deep TCP/IP Stack Repair (keeps firewall rules).
  - 13 individual one-click fix tools including DNS switching (**Cloudflare / Google / Quad9 / DHCP**), Flush/Register DNS, ARP, NetBIOS, DHCP release/renew, WinHTTP/System proxy reset, and IPv6/Teredo reset.

- **Firewall Manager — Complete Rules Control**
  - Shows **all existing Windows/system rules and WinNetControl rules** with live **Domain / Private / Public ON/OFF** status dots.
  - Per-row **Enable / Disable toggle**, **Details inspector**, multi-dimensional filters (**Origin, Direction, Action, State**), full-field search, full **Allow/Block** rule builder, and **JSON/CSV export**.

- **Network Optimizer Upgrade**
  - 4 one-click profiles (**Gaming / Low Ping**, **Max Throughput**, **Balanced**, **Restore Defaults**).
  - **Congestion Provider** (`CUBIC` / `CTCP` / `Default`), **Initial RTO & SYN Retransmits**, live status readouts, batched Nagle toggle, and **Optimal MTU Discovery** with 1-click Apply.

- **Full Native System Tray & Windows Notifications**
  - Native Win32 system tray icon with **left-click restore**, Explorer restart recovery, **close-to-tray** option, live speed header & tooltip, and rich right-click options menu (**Quick Open**, **Block New Apps**, **Minimize to Tray on Close**, **Start with Windows**, **Emergency Kill Switch**, **Flush DNS**, **Refresh**, **Restore Internet**, **Exit**).
  - Switched in-app `InfoBar` popups to **native Windows notifications** with quiet-time support and 30-second deduplication.

## Fixes & Stability 🛠️
- **Connection Manager redesign:** Aligned columns, non-clipping app names & badges, distinct HTTP Inspector/Capture icons, decluttered **More ▾** overflow menu, `Active` / `Internet` / `Local` quick chips, new sort options (`Total Speed`, `Connections`, `Blocked First`), fixed `Foreign` IP filter (`172.*` bug), and preferred real NIC names over `Loopback`.
- **Smooth connection & app list stability:** Hysteresis state machine for local/internet sockets, 3-tick process grace window, O(n) in-place diffing (`ReferenceEqualityComparer`), 1 KB/s quantized sort keys, `KeepScrollOffset`, and bare `ContentPresenter` templates.
- **Top network meter:** Removed opacity blinking strobe, fixed the health dot to reflect real connectivity / Kill Switch status, added active/idle colors, peak tooltips, and click-to-open shortcuts.
- **Eliminated blocked-app notification spam:** Guarded `ToggleSwitch.Toggled` during row virtualization, removed duplicate undo toast, baseline-seeded Dashboard alerts, and added global 30s deduplication.
- **Critical service fixes:** Fixed `ElevatedRunner` pipe deadlocks and non-netsh executable routing (`ipconfig`, `route`, `reg.exe`, `arp`), `RoutingPage` route commands, `DiagnosticsPage` cross-thread crash & off-by-one, `DnsManagerPage` UDP receive hang, `OptimizerPage` `0xffffffff` throttling bug & race condition, `FirewallService` exact `RuleExists` match, and `DashboardPage` HTTPS public IP/ISP lookup (`ipwho.is`).
