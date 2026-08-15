# Changelog (v3.3.1)

## 🚀 New Features & UX Improvements
- **Notification & Alerts Center**: Added a new notification bell with a flyout showing a 20-alert history.
- **Global Search**: Added a global search bar in the header (Ctrl+F) with auto-suggestions.
- **Context Menus & Actions**: Expanded right-click context menus (Block, Unblock, VT Scan, Copy, Kill, QoS) for faster management.
- **Bulk Operations**: Bulk-select checkbox with "Block/Unblock All Selected" functionality.
- **Enhanced UI Elements**: Added skeleton shimmer loading rows, empty-state illustrations, quick-filter chips, and expandable rows with inline details.
- **Data Visualization**: Added Sparkline hover tooltips (exact KB/s), color-coded traffic badges, and animated number transitions for header speed stats.
- **Customization & Accessibility**: Added an accent color picker (8 curated colors), larger text/accessibility mode toggle, and a Dark/Light theme shortcut (Ctrl+Shift+T).
- **Navigation & Layout**: Adaptive compact sidebar with status dots, pin/favourite items, and keyboard shortcut help overlay (Ctrl+/ or F1).

## 🐛 Bug Fixes
- Fixed duplicate Dashboard timer subscriptions and replaced unsubscribable lambdas with named tick handlers.
- Fixed UI thread threading issues for speed writes and `_alertedApps` access.
- Fixed non-greedy regex for IPv4/IPv6 connection rules restoration.
- Resolved tray icon auto-restore issues and prevented duplicate scans in VT scan logic.
- Fixed multiple memory and event listener leaks (e.g., `MainViewModel : IDisposable`).
- Handled silent exceptions in LAN scanning and properly displayed subnet/ping errors.

## ⚡ Performance & Under the Hood
- **AOT Optimization**: Converted all `[ObservableProperty] private` fields to `partial` property syntax for WinRT/CsWinRT AOT marshalling.
- **Connection Optimization**: Adopted a `static readonly HttpClient` to prevent per-call socket exhaustion.
- **Firewall Rules**: Implemented pagination (100/page) for faster load times and parallel batch deletion with progress tracking.
- **Smart Caching**: Added 200ms search debounce, separated sorted rules cache, and implemented a configurable VT cache TTL.
- **High DPI Support**: Upgraded to WinUI vector shapes for High DPI canvas rendering without bitmap buffers.
