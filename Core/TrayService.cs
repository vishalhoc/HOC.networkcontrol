using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.UI.Dispatching;

namespace WinNetControl.Core;

public enum TrayCommand
{
    ToggleVisibility,
    ShowDashboard,
    ShowConnections,
    ShowMonitoring,
    ShowFirewall,
    ShowWfpFilters,
    ShowInternetFix,
    ShowOptimizer,
    ToggleSpeedWidget,
    ToggleBlockNew,
    ToggleMinimizeToTrayOnClose,
    ToggleStartWithWindows,
    ToggleKillSwitch,
    FlushDns,
    RefreshConnections,
    RestoreInternet,
    ExitApp
}

public enum TrayBalloonIcon { None, Info, Warning, Error }

public sealed class TrayMenuState
{
    public bool   IsWindowVisible       { get; set; } = true;
    public bool   BlockNewApps          { get; set; }
    public bool   MinimizeToTrayOnClose { get; set; } = true;
    public bool   StartWithWindows      { get; set; }
    public bool   KillSwitchActive      { get; set; }
    public string SpeedHeader           { get; set; } = "WinNetControl";
    public string DefaultAdapterName    { get; set; } = "Automatic";
    public System.Collections.Generic.List<string> ActiveAdapters { get; set; } = new();
}

/// <summary>
/// Full native Win32 system-tray icon with:
/// - Real app icon (Assets\AppIcon.ico) + TaskbarCreated auto-recovery
/// - Live speed tooltip (refreshed every 2 s)
/// - Left-click / double-click restore &amp; toggle
/// - Rich right-click options menu (live checkmarks, quick navigation, controls, quick fixes, Exit)
/// - Balloon notifications
/// Zero external library dependencies.
/// </summary>
public sealed class TrayService : IDisposable
{
    // ── Win32 Structs & Delegates ─────────────────────────────────────────────
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public uint   cbSize;
        public nint   hWnd;
        public uint   uID;
        public uint   uFlags;
        public uint   uCallbackMessage;
        public nint   hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint   dwState;
        public uint   dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint   uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint   dwInfoFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    private delegate nint SUBCLASSPROC(nint hWnd, uint uMsg, nint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData);

    // ── Win32 Imports ─────────────────────────────────────────────────────────
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(uint dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint LoadImage(nint hInst, string lpszName, uint uType, int cx, int cy, uint fuLoad);

    [DllImport("user32.dll")]
    private static extern nint LoadIcon(nint hInstance, nint lpIconName);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint hIcon);

    [DllImport("kernel32.dll")]
    private static extern nint GetModuleHandle(string? lpModuleName);

    [DllImport("comctl32.dll")]
    private static extern bool SetWindowSubclass(nint hWnd, SUBCLASSPROC pfnSubclass, nuint uIdSubclass, nuint dwRefData);

    [DllImport("comctl32.dll")]
    private static extern bool RemoveWindowSubclass(nint hWnd, SUBCLASSPROC pfnSubclass, nuint uIdSubclass);

    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(nint hWnd, uint uMsg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern nint CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenu(nint hMenu, uint uFlags, nuint uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(nint hMenu);

    [DllImport("user32.dll")]
    private static extern int TrackPopupMenu(nint hMenu, uint uFlags, int x, int y, int nReserved, nint hWnd, nint prcRect);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(nint hWnd, uint Msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool SetMenuDefaultItem(nint hMenu, uint uItem, uint fByPos);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string lpString);

    // ── Constants ─────────────────────────────────────────────────────────────
    private const uint NIM_ADD    = 0;
    private const uint NIM_MODIFY = 1;
    private const uint NIM_DELETE = 2;

    private const uint NIF_MESSAGE = 0x01;
    private const uint NIF_ICON    = 0x02;
    private const uint NIF_TIP     = 0x04;
    private const uint NIF_INFO    = 0x10;

    private const uint NIIF_NONE    = 0x00;
    private const uint NIIF_INFO    = 0x01;
    private const uint NIIF_WARNING = 0x02;
    private const uint NIIF_ERROR   = 0x03;
    private const uint NIIF_NOSOUND = 0x10;
    private const uint NIIF_RESPECT_QUIET_TIME = 0x80;

    private const uint IDI_APP      = 32512;
    private const uint IMAGE_ICON   = 1;
    private const uint LR_LOADFROMFILE = 0x0010;
    private const uint LR_DEFAULTSIZE  = 0x0040;

    private const uint WM_NULL          = 0x0000;
    private const uint WM_LBUTTONUP     = 0x0202;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_RBUTTONUP     = 0x0205;
    private const uint WM_CONTEXTMENU   = 0x007B;
    private const uint NIN_BALLOONUSERCLICK = 0x0405;
    private const uint WM_TRAYICON      = 0x8000 + 0x123;

    private const uint MF_STRING    = 0x0000;
    private const uint MF_GRAYED    = 0x0001;
    private const uint MF_CHECKED   = 0x0008;
    private const uint MF_POPUP     = 0x0010;
    private const uint MF_SEPARATOR = 0x0800;

    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint TPM_RETURNCMD   = 0x0100;
    private const uint TPM_BOTTOMALIGN = 0x0020;

    private const nuint SubclassId = 0x574E43; // "WNC"

    // Menu command IDs
    private const nuint CMD_HEADER         = 1000;
    private const nuint CMD_TOGGLE_VIS     = 1001;
    private const nuint CMD_WIDGET         = 1002;
    private const nuint CMD_NAV_DASHBOARD  = 1010;
    private const nuint CMD_NAV_CONNS      = 1011;
    private const nuint CMD_NAV_MONITOR    = 1012;
    private const nuint CMD_NAV_FIREWALL   = 1013;
    private const nuint CMD_NAV_WFP        = 1014;
    private const nuint CMD_NAV_FIX        = 1015;
    private const nuint CMD_NAV_OPTIMIZER  = 1016;
    private const nuint CMD_BLOCK_NEW      = 1020;
    private const nuint CMD_MIN_TO_TRAY    = 1021;
    private const nuint CMD_AUTO_START     = 1022;
    private const nuint CMD_KILL_SWITCH    = 1023;
    private const nuint CMD_FLUSH_DNS      = 1030;
    private const nuint CMD_REFRESH_CONNS  = 1031;
    private const nuint CMD_RESTORE_INET   = 1032;
    private const nuint CMD_ADAPTER_AUTO   = 1100;
    private const nuint CMD_ADAPTER_BASE   = 1101;
    private const nuint CMD_EXIT           = 1099;

    // ── Fields ────────────────────────────────────────────────────────────────
    private NOTIFYICONDATA _nid;
    private bool _added;
    private bool _ownsIcon;
    private readonly nint _hWnd;
    private readonly nint _hIcon;
    private readonly uint _taskbarCreatedMsg;
    private readonly uint _showWindowMsg;
    private readonly Timer _updateTimer;
    private readonly DispatcherQueue _dq;
    private readonly SUBCLASSPROC _subclassProc; // keep rooted so GC cannot collect!

    private Func<string>? _tooltipProvider;
    private Func<TrayMenuState>? _stateProvider;
    private Action<TrayCommand>? _commandHandler;
    private Action<string?>? _balloonClickHandler;
    private Action? _restoreWindowHandler;
    private Action<string>? _defaultAdapterSelectedHandler;
    private string? _lastBalloonAppName;

    public TrayService(nint mainHwnd, DispatcherQueue dq)
    {
        _hWnd = mainHwnd;
        _dq   = dq;
        _taskbarCreatedMsg = RegisterWindowMessage("TaskbarCreated");
        _showWindowMsg     = RegisterWindowMessage("WinNetControl_ShowMainWindow");

        _hIcon = LoadAppIcon(out _ownsIcon);

        _nid = new NOTIFYICONDATA
        {
            cbSize           = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd             = mainHwnd,
            uID              = 1,
            uFlags           = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = WM_TRAYICON,
            hIcon            = _hIcon,
            szTip            = "WinNetControl",
            szInfo           = "",
            szInfoTitle      = "",
        };

        _subclassProc = SubclassCallback;
        SetWindowSubclass(_hWnd, _subclassProc, SubclassId, 0);

        AddIcon();

        // Refresh live speed tooltip every 2 seconds
        _updateTimer = new Timer(_ => UpdateTooltip(), null, 2000, 2000);
    }

    public void SetTooltipProvider(Func<string> provider) => _tooltipProvider = provider;
    public void SetStateProvider(Func<TrayMenuState> provider) => _stateProvider = provider;
    public void SetCommandHandler(Action<TrayCommand> handler) => _commandHandler = handler;
    public void SetBalloonClickHandler(Action<string?> handler) => _balloonClickHandler = handler;
    public void SetRestoreWindowHandler(Action handler) => _restoreWindowHandler = handler;
    public void SetDefaultAdapterSelectedHandler(Action<string> handler) => _defaultAdapterSelectedHandler = handler;

    public void ShowBalloon(string title, string message, bool isWarning = false)
        => ShowBalloon(title, message, isWarning ? TrayBalloonIcon.Warning : TrayBalloonIcon.Info, silent: !isWarning, appName: null);

    public void ShowBalloon(string title, string message, TrayBalloonIcon icon, bool silent = false, string? appName = null)
    {
        if (!_added) return;
        try
        {
            _lastBalloonAppName = string.IsNullOrWhiteSpace(appName) ? null : appName;
            uint flags = icon switch
            {
                TrayBalloonIcon.Warning => NIIF_WARNING,
                TrayBalloonIcon.Error   => NIIF_ERROR,
                TrayBalloonIcon.None    => NIIF_NONE,
                _                       => NIIF_INFO
            };
            if (silent) flags |= NIIF_NOSOUND;
            flags |= NIIF_RESPECT_QUIET_TIME;

            _nid.uFlags      = NIF_INFO;
            _nid.szInfoTitle = string.IsNullOrEmpty(title) ? "WinNetControl" : (title.Length > 63 ? title[..63] : title);
            _nid.szInfo      = message.Length > 255 ? message[..255] : message;
            _nid.dwInfoFlags = flags;
            Shell_NotifyIcon(NIM_MODIFY, ref _nid);
        }
        catch { }
    }

    private void AddIcon()
    {
        _nid.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
        _nid.hIcon  = _hIcon;
        Shell_NotifyIcon(NIM_ADD, ref _nid);
        _added = true;
    }

    private static nint LoadAppIcon(out bool ownsIcon)
    {
        try
        {
            string icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
            if (File.Exists(icoPath))
            {
                nint h = LoadImage(0, icoPath, IMAGE_ICON, 0, 0, LR_LOADFROMFILE | LR_DEFAULTSIZE);
                if (h != 0) { ownsIcon = true; return h; }
            }
        }
        catch { }
        ownsIcon = false;
        return LoadIcon(GetModuleHandle(null), (nint)IDI_APP);
    }

    private void UpdateTooltip()
    {
        if (!_added) return;
        try
        {
            string tip = _tooltipProvider?.Invoke() ?? "WinNetControl";
            if (tip.Length > 127) tip = tip[..127];
            _nid.szTip  = tip;
            _nid.uFlags = NIF_TIP;
            Shell_NotifyIcon(NIM_MODIFY, ref _nid);
        }
        catch { }
    }

    private nint SubclassCallback(nint hWnd, uint uMsg, nint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData)
    {
        if (uMsg == _taskbarCreatedMsg && _taskbarCreatedMsg != 0)
        {
            AddIcon();
            return 0;
        }

        if (uMsg == _showWindowMsg && _showWindowMsg != 0)
        {
            _dq.TryEnqueue(() => _restoreWindowHandler?.Invoke());
            return 0;
        }

        if (uMsg == WM_TRAYICON)
        {
            uint mouseMsg = (uint)(lParam.ToInt64() & 0xFFFF);
            if (mouseMsg is WM_LBUTTONUP or WM_LBUTTONDBLCLK)
            {
                DispatchCommand(TrayCommand.ToggleVisibility);
                return 0;
            }
            if (mouseMsg is WM_RBUTTONUP or WM_CONTEXTMENU)
            {
                _dq.TryEnqueue(ShowContextMenu);
                return 0;
            }
            if (mouseMsg == NIN_BALLOONUSERCLICK)
            {
                string? targetApp = _lastBalloonAppName;
                _dq.TryEnqueue(() => _balloonClickHandler?.Invoke(targetApp));
                return 0;
            }
        }

        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    private void ShowContextMenu()
    {
        var state = _stateProvider?.Invoke() ?? new TrayMenuState();

        nint menu = CreatePopupMenu();
        nint navSub = CreatePopupMenu();
        nint nicSub = CreatePopupMenu();
        if (menu == 0) return;

        try
        {
            // Live speed header
            AppendMenu(menu, MF_STRING | MF_GRAYED, CMD_HEADER, state.SpeedHeader);
            AppendMenu(menu, MF_SEPARATOR, 0, null);

            // Primary window controls
            AppendMenu(menu, MF_STRING, CMD_TOGGLE_VIS, state.IsWindowVisible ? "Hide to Tray" : "Open WinNetControl");
            SetMenuDefaultItem(menu, (uint)CMD_TOGGLE_VIS, 0);
            AppendMenu(menu, MF_STRING, CMD_WIDGET, "Toggle Speed Widget");
            AppendMenu(menu, MF_SEPARATOR, 0, null);

            // Quick Navigate submenu
            AppendMenu(navSub, MF_STRING, CMD_NAV_DASHBOARD, "Dashboard");
            AppendMenu(navSub, MF_STRING, CMD_NAV_CONNS,     "Connections");
            AppendMenu(navSub, MF_STRING, CMD_NAV_MONITOR,   "Monitoring");
            AppendMenu(navSub, MF_STRING, CMD_NAV_FIREWALL,  "Firewall Rules");
            AppendMenu(navSub, MF_STRING, CMD_NAV_WFP,       "WFP Filters");
            AppendMenu(navSub, MF_STRING, CMD_NAV_FIX,       "Internet Fix & Repair");
            AppendMenu(navSub, MF_STRING, CMD_NAV_OPTIMIZER, "Network Optimizer");
            AppendMenu(menu, MF_POPUP, (nuint)navSub, "Quick Open");

            // Global Default Network Adapter submenu
            bool isAuto = string.IsNullOrWhiteSpace(state.DefaultAdapterName)
                       || state.DefaultAdapterName.Equals("Automatic", StringComparison.OrdinalIgnoreCase);
            AppendMenu(nicSub, MF_STRING | (isAuto ? MF_CHECKED : 0), CMD_ADAPTER_AUTO, "Automatic (Windows Default)");
            for (int i = 0; i < state.ActiveAdapters.Count && i < 20; i++)
            {
                string nicName = state.ActiveAdapters[i];
                bool isCur = !isAuto && string.Equals(state.DefaultAdapterName, nicName, StringComparison.OrdinalIgnoreCase);
                AppendMenu(nicSub, MF_STRING | (isCur ? MF_CHECKED : 0), CMD_ADAPTER_BASE + (nuint)i, nicName);
            }
            AppendMenu(menu, MF_POPUP, (nuint)nicSub, "Default Adapter");
            AppendMenu(menu, MF_SEPARATOR, 0, null);

            // Live option toggles with checkmarks
            AppendMenu(menu, MF_STRING | (state.BlockNewApps ? MF_CHECKED : 0), CMD_BLOCK_NEW, "Block New Apps");
            AppendMenu(menu, MF_STRING | (state.MinimizeToTrayOnClose ? MF_CHECKED : 0), CMD_MIN_TO_TRAY, "Minimize to Tray on Close");
            AppendMenu(menu, MF_STRING | (state.StartWithWindows ? MF_CHECKED : 0), CMD_AUTO_START, "Start with Windows");
            AppendMenu(menu, MF_STRING | (state.KillSwitchActive ? MF_CHECKED : 0), CMD_KILL_SWITCH, "Emergency Kill Switch");
            AppendMenu(menu, MF_SEPARATOR, 0, null);

            // Quick network actions
            AppendMenu(menu, MF_STRING, CMD_FLUSH_DNS,     "Flush DNS Cache");
            AppendMenu(menu, MF_STRING, CMD_REFRESH_CONNS, "Refresh Connections");
            AppendMenu(menu, MF_STRING, CMD_RESTORE_INET,  "Restore Internet (Kill Switch Off)");
            AppendMenu(menu, MF_SEPARATOR, 0, null);

            // Exit
            AppendMenu(menu, MF_STRING, CMD_EXIT, "Exit WinNetControl");

            GetCursorPos(out var pt);
            SetForegroundWindow(_hWnd);
            int cmd = TrackPopupMenu(menu, TPM_RIGHTBUTTON | TPM_RETURNCMD | TPM_BOTTOMALIGN, pt.X, pt.Y, 0, _hWnd, 0);
            PostMessage(_hWnd, WM_NULL, 0, 0);

            TrayCommand? mapped = (nuint)cmd switch
            {
                CMD_TOGGLE_VIS    => TrayCommand.ToggleVisibility,
                CMD_WIDGET        => TrayCommand.ToggleSpeedWidget,
                CMD_NAV_DASHBOARD => TrayCommand.ShowDashboard,
                CMD_NAV_CONNS     => TrayCommand.ShowConnections,
                CMD_NAV_MONITOR   => TrayCommand.ShowMonitoring,
                CMD_NAV_FIREWALL  => TrayCommand.ShowFirewall,
                CMD_NAV_WFP       => TrayCommand.ShowWfpFilters,
                CMD_NAV_FIX       => TrayCommand.ShowInternetFix,
                CMD_NAV_OPTIMIZER => TrayCommand.ShowOptimizer,
                CMD_BLOCK_NEW     => TrayCommand.ToggleBlockNew,
                CMD_MIN_TO_TRAY   => TrayCommand.ToggleMinimizeToTrayOnClose,
                CMD_AUTO_START    => TrayCommand.ToggleStartWithWindows,
                CMD_KILL_SWITCH   => TrayCommand.ToggleKillSwitch,
                CMD_FLUSH_DNS     => TrayCommand.FlushDns,
                CMD_REFRESH_CONNS => TrayCommand.RefreshConnections,
                CMD_RESTORE_INET  => TrayCommand.RestoreInternet,
                CMD_EXIT          => TrayCommand.ExitApp,
                _                 => null
            };

            if ((nuint)cmd == CMD_ADAPTER_AUTO)
            {
                _dq.TryEnqueue(() => _defaultAdapterSelectedHandler?.Invoke("Automatic"));
                return;
            }
            if ((nuint)cmd >= CMD_ADAPTER_BASE && (nuint)cmd < CMD_ADAPTER_BASE + 20)
            {
                int idx = (int)((nuint)cmd - CMD_ADAPTER_BASE);
                if (idx >= 0 && idx < state.ActiveAdapters.Count)
                {
                    string picked = state.ActiveAdapters[idx];
                    _dq.TryEnqueue(() => _defaultAdapterSelectedHandler?.Invoke(picked));
                    return;
                }
            }

            if (mapped.HasValue)
                DispatchCommand(mapped.Value);
        }
        finally
        {
            if (nicSub != 0) DestroyMenu(nicSub);
            if (navSub != 0) DestroyMenu(navSub);
            DestroyMenu(menu);
        }
    }

    private void DispatchCommand(TrayCommand cmd)
        => _dq.TryEnqueue(() => _commandHandler?.Invoke(cmd));

    public void Dispose()
    {
        _updateTimer.Dispose();
        try { RemoveWindowSubclass(_hWnd, _subclassProc, SubclassId); } catch { }
        if (_added)
        {
            try { Shell_NotifyIcon(NIM_DELETE, ref _nid); } catch { }
            _added = false;
        }
        if (_ownsIcon && _hIcon != 0)
        {
            try { DestroyIcon(_hIcon); } catch { }
        }
    }
}
