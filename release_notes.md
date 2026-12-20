# WinNetControl v3.5.0

A feature and stability release focused on per-app/system adapter routing, permanent QoS priorities, multi-adapter LAN scanning, a calmer per-app connection inspector, and HTTP Inspector / startup fixes.

## What's New 🚀

- **Per-App & Global Network Adapter Routing**
  - Choose a preferred network adapter (Ethernet, Wi-Fi, USB tethering, etc.) **per app** inside the App Detail dialog with **Apply** and **Relaunch on Adapter**.
  - Set a **global default network adapter** from the system tray **Default Adapter ▸** submenu (adjusts interface metrics or restores Automatic).
  - Replaced firewall-only blocking (which caused `ERR_NETWORK_ACCESS_DENIED` in browsers) with a local **bound HTTP/HTTPS `CONNECT` tunnel proxy** (`AdapterProxyService`) that binds outbound sockets via both `Bind(adapterIPv4)` and `IP_UNICAST_IF`.
  - Automatically clears stale `WinNetControl_NicLock_*` rules and restarts saved bound proxies on startup, displaying `"{Adapter} ⇄"` instead of `"Loopback"` for proxied apps.

- **Permanent Per-App & Per-Connection QoS Priority**
  - Set **High (DSCP 46)**, **Standard (DSCP 16)**, or **Low (DSCP 8)** QoS priority or **Remove QoS Policy** from both the app context menu and each individual connection row.
  - Policies are written to **both** `-PolicyStore ActiveStore` (immediate effect) and `-PolicyStore localhost` (OS persistence), and saved in `AppConfig.QosPolicies` to be re-applied automatically on startup across Windows restarts (including Home editions).

- **Multi-Adapter LAN Scanner**
  - Select **All Connected Adapters** or any individual active IPv4 adapter with a refresh button.
  - Supports single or comma-separated CIDRs with safe prefix clamping (`< /23` → `/24`) to prevent hangs on broad virtual subnets.
  - Displays a dedicated **Adapter** badge column on every discovered device row.

- **Per-App Connection Inspector & Clickable Notifications**
  - Redesigned expanded connection inspector card with summary pills (`PID`, `Internet`, `Local`, `Listen`, `Blocked`, `Closing`), **Freeze/Resume**, **Details**, **Copy All**, **Folder**, **Clear Closed**, widened local IP column, and hover-freeze to stop rows jumping while reading or right-clicking.
  - Clicking a native Windows balloon notification now opens that app's **App Detail dialog** directly (`NIN_BALLOONUSERCLICK`).

## Fixes & Stability 🛠️
- **HTTP Inspector & internet recovery:** Moved proxy port from `8080` to `8899`, loopback-bound listener, added root certificate trust check (pass-through when untrusted), thread-safe target tracking, automatic proxy stop & system proxy cleanup when closing or disabling the last app, and cleared legacy `:8080` / `:8899` settings on startup/exit. Fixed the **HTTP Inspector** button navigation and removed unpackaged `ApplicationData.Current` crash in `OnHttpCaptureToggled`.
- **Lag, flickering & UI thread fixes:** Cached scope brushes, single-pass `RefreshConnectionStats()` notifications, kept open sockets at full opacity (`0.52` only when disconnected), calm append + quantized ~20s sort, IPv6 `LastIndexOf(':')` fix, and marshaled `svchost` metadata updates onto the UI thread (`COMException 0x8001010E`).
- **GeoIP cleanup:** Removed regional-indicator flag emojis that rendered as duplicated letters on Windows (`"IN IN"`, `"US US"`), fixed `"172.2"` private IP prefix detection, and removed duplicate background lookups.
- **Single-instance tray restore & WFP crash fix:** Launching the app when already running in the tray now broadcasts `WinNetControl_ShowMainWindow` to bring it forward. Added null guards in `WfpFiltersPage` to prevent `NullReferenceException` during initialization.
