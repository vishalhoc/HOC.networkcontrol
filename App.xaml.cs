using Microsoft.UI.Xaml;
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace WinNetControl;

/// <summary>
/// Provides application-specific behavior to supplement the default Application class.
/// </summary>
public partial class App : Application
{
    /// <summary>
    /// The main application window. Use <c>App.Window</c> from any class that needs
    /// the window reference (for dialogs, pickers, interop, etc.).
    /// </summary>
    public static Window Window { get; private set; } = null!;

    /// <summary>
    /// Strongly-typed accessor for the main window.
    /// IMP#25: replaces the fragile <c>App.MainWindow is MainWindow mw</c> cast
    /// pattern used throughout the codebase. Returns null before the window
    /// is created (during startup) so callers can do null-conditional calls.
    /// </summary>
    public static MainWindow? MainWindow => Window as MainWindow;

    /// <summary>
    /// The UI thread dispatcher. Use <c>App.DispatcherQueue</c> to marshal calls
    /// to the UI thread. Fully qualified to avoid CS0104 ambiguity with
    /// <see cref="Windows.System.DispatcherQueue"/>.
    /// </summary>
    public static Microsoft.UI.Dispatching.DispatcherQueue DispatcherQueue { get; private set; } = null!;

    /// <summary>
    /// The native window handle (HWND). Use for file pickers,
    /// <c>DataTransferManager</c>, and any WinRT interop that requires
    /// <c>InitializeWithWindow</c>.
    /// </summary>
    public static nint WindowHandle => WinRT.Interop.WindowNative.GetWindowHandle(Window);

    private static readonly string CrashLog = Path.Combine(
        AppDomain.CurrentDomain.BaseDirectory, "WinNetControl_crash.log");

    // ── Single-instance enforcement ──────────────────────────────────────────
    private static Mutex? _instanceMutex;

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hWnd, int nCmdShow);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindow(string? lpClassName, string lpWindowName);
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(uint dwProcessId);
    private const int SW_RESTORE = 9;
    private const int SW_SHOW    = 5;
    private const uint ASFW_ANY  = 0xFFFFFFFF;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string lpString);
    [DllImport("user32.dll")]
    private static extern bool PostMessage(nint hWnd, uint Msg, nint wParam, nint lParam);
    private static readonly nint HWND_BROADCAST = new(0xFFFF);

    /// <summary>Returns false if another instance is already running (signals it to restore &amp; exits).</summary>
    public static bool EnsureSingleInstance()
    {
        _instanceMutex = new Mutex(true, "WinNetControl_SingleInstance_v2", out bool createdNew);
        if (!createdNew)
        {
            // Ask the running (possibly tray-hidden) instance to restore itself
            uint showMsg = RegisterWindowMessage("WinNetControl_ShowMainWindow");
            if (showMsg != 0)
                PostMessage(HWND_BROADCAST, showMsg, 0, 0);

            // Also try direct foreground fallback if visible
            var ver = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
            string title = ver != null ? $"WinNetControl v{ver.Major}.{ver.Minor}.{ver.Build}" : "WinNetControl";
            nint hwnd = FindWindow(null, title);
            if (hwnd == nint.Zero)
            {
                foreach (var p in System.Diagnostics.Process.GetProcessesByName("WinNetControl"))
                {
                    if (p.MainWindowHandle != nint.Zero) { hwnd = p.MainWindowHandle; break; }
                }
            }
            if (hwnd != nint.Zero)
            {
                ShowWindow(hwnd, SW_RESTORE);
                SetForegroundWindow(hwnd);
            }
            return false;  // signal: do not continue
        }
        return true;
    }

    /// <inheritdoc />
    public App()
    {
        // Global unhandled exception handlers
        this.UnhandledException += (s, e) =>
        {
            e.Handled = true;
            LogCrash("UnhandledException", e.Exception);
        };

        AppDomain.CurrentDomain.UnhandledException += (s, e) =>
        {
            if (e.ExceptionObject is Exception ex)
                LogCrash("AppDomain", ex);
        };

        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (s, e) =>
        {
            e.SetObserved();
            LogCrash("UnobservedTask", e.Exception);
        };

        InitializeComponent();
    }

    /// <summary>
    /// Invoked when the application is launched.
    /// </summary>
    /// <param name="args">Details about the launch request and process.</param>
    protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        var trace = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "startup_trace.log");
        void T(string s) { try { File.AppendAllText(trace, $"[{DateTime.Now:HH:mm:ss.fff}] {s}\n"); } catch { } }

        T("OnLaunched entered");

        if (!EnsureSingleInstance())
        {
            T("EnsureSingleInstance returned FALSE → calling Exit()");
            this.Exit();
            return;
        }

        T("Single instance OK");
        DispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();

        try
        {
            T("Creating MainWindow...");
            Window = new MainWindow();
            T("MainWindow created OK");

            Window.Closed += (s, e) =>
            {
                try { if (Window is MainWindow mw) mw.ViewModel?.ProxyService?.Stop(); } catch { }
                finally { Core.HttpProxyService.ForceRestoreSystemProxy(); }
            };

            T("Calling Window.Activate()...");
            Window.Activate();
            T("Activate() returned — dispatching ForceWindowVisible");

            DispatcherQueue.TryEnqueue(
                Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                ForceWindowVisible);

            T("OnLaunched completed successfully");
        }
        catch (Exception ex)
        {
            T($"EXCEPTION: {ex}");
            LogCrash("OnLaunched", ex);
        }
    }

    /// <summary>
    /// Ensures the window is visible on screen and in the foreground.
    /// Must be called on the UI thread after the compositor has run its
    /// first layout pass (dispatch with Low priority).
    /// </summary>
    private static void ForceWindowVisible()
    {
        try
        {
            var hwnd   = WindowHandle;
            if (hwnd == 0) return;

            var winId  = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
            var appWin = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(winId);

            // Ensure the AppWindow presenter isn't hiding the window
            appWin.Show();

            // Win32 show + foreground — AllowSetForegroundWindow is required
            // for elevated processes to steal foreground from the desktop shell.
            AllowSetForegroundWindow(ASFW_ANY);
            ShowWindow(hwnd, SW_SHOW);
            SetForegroundWindow(hwnd);
        }
        catch { /* non-fatal — window is already shown via Activate() */ }
    }

    private static void LogCrash(string source, Exception ex)
    {
        try
        {
            File.AppendAllText(CrashLog,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{source}]\n{ex}\n\n");
        }
        catch { }
    }
}
