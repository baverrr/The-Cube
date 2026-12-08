using System.IO;
using System.Windows;
using System.Windows.Threading;
using TheCube.App.Interop;
using TheCube.Core;

namespace TheCube.App;

/// <summary>
/// Tray app: owns the settings, the virtual desktop connection, hotkeys, screen edges, the taskbar pager and the cube.
/// Runs until "Quit The Cube" in the tray menu.
/// </summary>
public partial class App : Application
{
    public static string SettingsDirectory { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "The Cube");

    public static string SettingsPath => Path.Combine(SettingsDirectory, "settings.json");

    private const string MutexName = @"Local\TheCube.SingleInstance";
    private const string ShowEventName = @"Local\TheCube.Show";

    private Mutex? _singleInstance;
    private EventWaitHandle? _showEvent;
    private bool _settingsUnreadable; // settings.json exists but couldn't be read: nothing replaces it unbacked
    private RegisteredWaitHandle? _showWait;
    private HotkeyManager? _hotkeys;
    private KeyboardHook? _keyboardHook;
    private readonly RestartBudget _hookRestarts = new(3, TimeSpan.FromHours(1)); // automatic hook restarts
    private EdgeWatcher? _edges;
    private PagerManager? _pager;
    private TrayIcon? _tray;
    private SettingsWindow? _settingsWindow;
    private DiagnosticsWindow? _diagnosticsWindow;
    private bool _hotkeysSuspended;

    internal CubeSettings Settings { get; private set; } = new();
    internal IVirtualDesktopService? Desktops { get; private set; }
    internal DesktopImageProvider? Images { get; private set; }
    internal CubeSession? Cube { get; private set; }

    /// <summary>Hotkeys that couldn't be set up at all.</summary>
    internal List<string> HotkeyProblems { get; } = [];

    /// <summary>Hotkeys handled by the keyboard-hook fallback because Windows wouldn't register them.</summary>
    internal List<string> HookedHotkeys { get; } = [];

    internal string? StartupError { get; private set; }
    internal int DesktopsAdded { get; private set; }

    /// <summary>Raised on the UI thread for anything worth showing in the status line.</summary>
    internal event Action<string>? Status;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            WriteErrorLog("unobserved task error", e.Exception);
            e.SetObserved();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => WriteErrorLog("fatal error", e.ExceptionObject as Exception);

        _singleInstance = new Mutex(initiallyOwned: true, MutexName, out var first);
        if (!first)
        {
            // Already running: ask that copy to show its settings, then leave.
            try
            {
                using var show = EventWaitHandle.OpenExisting(ShowEventName);
                show.Set();
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                // The other copy is still starting up.
            }

            Shutdown();
            return;
        }

        // Created now so a second launch can signal it; listened to once start-up (and any first-run
        // question) is done, so Settings can't open on half-made state.
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);

        var firstRun = !File.Exists(SettingsPath);
        try
        {
            Settings = CubeSettings.Load(SettingsPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            // Without the user's saved choices, change nothing on the system: no extra desktops, no start-up entry.
            StartupError = $"Couldn't read {SettingsPath}: {ex.Message}. Using the defaults, without adding desktops or changing Start with Windows.";
            // Start with Windows as the Run key has it now, so a later save keeps it instead of writing "off".
            Settings = new CubeSettings { EnsureDesktopCount = 0, StartWithWindows = TheCube.App.StartWithWindows.IsEnabled() };
            _settingsUnreadable = true;
            firstRun = false;
        }

        if (firstRun)
        {
            AskBeforeChangingTheSystem(); // before anything below changes the system
            try
            {
                Settings.Save(SettingsPath); // so the answer sticks, and there's a file to edit
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                StartupError = $"Couldn't save {SettingsPath}: {ex.Message}. Your choice applies until The Cube quits.";
            }
        }

        try
        {
            var windowsDesktops = WindowsVirtualDesktops.Create();
            Desktops = windowsDesktops;
            Images = new DesktopImageProvider(windowsDesktops);
        }
        catch (VirtualDesktopsUnsupportedException ex)
        {
            StartupError = ex.Message;
        }

        if (Desktops is not null)
        {
            try
            {
                DesktopsAdded = DesktopActions.EnsureCount(Desktops, Settings.EnsureDesktopCount);
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidCastException)
            {
                // Not fatal: the cube still works with the desktops there are.
                StartupError = "Couldn't add virtual desktops: " + ex.Message;
            }
        }

        var (build, revision) = NativeMethods.GetWindowsBuild();
        EventLog.Write($"started: The Cube {typeof(App).Assembly.GetName().Version} on Windows build {build}.{revision}, " +
                       $"interfaces={Desktops?.BackendName ?? "none"}, error={StartupError ?? "none"}");

        Cube = new CubeSession(this);
        _edges = new EdgeWatcher(() =>
        {
            if (Cube?.IsOpen == false)
            {
                Cube.Toggle();
            }
        });
        _edges.Configure(Settings.BorderActivate);
        _pager = new PagerManager(this);
        _pager.Configure(Settings.ShowPager);
        RegisterHotkeys();
        if (!_settingsUnreadable)
        {
            TryApplyStartWithWindows(); // unreadable: the user's choice is unknown, so the Run key stays as it is
        }

        _tray = new TrayIcon(this);
        _showWait = ThreadPool.RegisterWaitForSingleObject(_showEvent, (_, _) => Dispatcher.BeginInvoke(ShowSettings), null, Timeout.Infinite, executeOnlyOnce: false);
        EventLog.Write($"ready {(DateTime.Now - System.Diagnostics.Process.GetCurrentProcess().StartTime).TotalMilliseconds:0} ms after launch");

        var background = e.Args.Contains(StartWithWindows.BackgroundArgument);
        if (StartupError is not null || HotkeyProblems.Count > 0)
        {
            ShowDiagnostics(); // something needs the user's attention
        }
        else if (!background)
        {
            var hotkey = string.IsNullOrWhiteSpace(Settings.ToggleCubeHotkey) ? "the tray icon" : Settings.ToggleCubeHotkey;
            _tray.ShowBalloon("The Cube is running", $"Press {hotkey} to open the cube. Right-click the tray icon for settings.");
        }

        // When the UI is first idle, do the first open's slow one-time setup out of sight.
        _ = Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                if (Cube is { IsOpen: false } cube)
                {
                    await cube.WarmUpAsync(); // logs its own failures
                }
                else
                {
                    EventLog.Write($"warm-up skipped: {(Cube is null ? "no cube session" : "the cube is already open")}");
                }
            }
            catch (Exception ex)
            {
                EventLog.Write("warm-up failed: " + ex); // the task is discarded, so nothing else would see this
            }
        }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    /// <summary>
    /// First run only: say what The Cube is about to change (desktops, start-up entry) and let the user
    /// decline, before anything is changed. Both can be changed later in Settings.
    /// </summary>
    private void AskBeforeChangingTheSystem()
    {
        var changes = new List<string>();
        if (Settings.EnsureDesktopCount > 0)
        {
            changes.Add($"• add Windows virtual desktops until you have {Settings.EnsureDesktopCount}");
        }

        if (Settings.StartWithWindows)
        {
            changes.Add("• start automatically when you sign in to Windows");
        }

        if (changes.Count == 0)
        {
            return;
        }

        var answer = MessageBox.Show(
            "Welcome to The Cube.\n\nTo work like the Plasma desktop cube, it would like to:\n\n" + string.Join("\n", changes) +
            "\n\nYou can change both later in Settings (tray icon → Settings…).\n\nAllow these changes?",
            "The Cube — first run", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes);
        if (answer != MessageBoxResult.Yes)
        {
            Settings.EnsureDesktopCount = 0;
            Settings.StartWithWindows = false;
        }

        EventLog.Write($"first run: system changes {(answer == MessageBoxResult.Yes ? "allowed" : "declined")}");
    }

    /// <summary>Apply edited settings: save, re-register hotkeys, update edges, the pager and start-up, and add desktops if needed. Returns an error to show, or null.</summary>
    internal string? ApplySettings(CubeSettings settings, bool withHotkeyProblems = true)
    {
        // Unreadable settings: StartWithWindows is only the default, not the user's choice. Touch the Run key
        // only when this save changes it (the tray toggle, or the box in the window).
        var keepRunKey = _settingsUnreadable && settings.StartWithWindows == Settings.StartWithWindows;
        try
        {
            if (_settingsUnreadable && File.Exists(SettingsPath))
            {
                // The file that couldn't be read is the user's work (a typo, say): keep it before replacing it.
                File.Copy(SettingsPath, SettingsPath + ".unreadable", overwrite: true);
                ReportStatus($"Kept the settings file that couldn't be read as {Path.GetFileName(SettingsPath)}.unreadable");
            }

            settings.Save(SettingsPath);
            _settingsUnreadable = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"Couldn't save {SettingsPath}: {ex.Message}";
        }

        // A copy: the settings window keeps editing its own object, and kept cube windows rely on Settings being
        // replaced (never edited in place) whenever it changes.
        Settings = settings.Clone();
        Cube?.SettingsChanged(); // kept cube windows were made with the old settings
        RegisterHotkeys();
        _edges?.Configure(Settings.BorderActivate);
        _pager?.Configure(Settings.ShowPager);
        var startupError = keepRunKey ? null : TryApplyStartWithWindows();
        if (Desktops is not null)
        {
            try
            {
                DesktopActions.EnsureCount(Desktops, Settings.EnsureDesktopCount);
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidCastException)
            {
                ReportStatus("Couldn't add desktops: " + ex.Message);
            }
        }

        _tray?.Refresh();
        var problems = new List<string>();
        if (startupError is not null)
        {
            problems.Add(startupError);
        }

        if (withHotkeyProblems && HotkeyProblems.Count > 0)
        {
            problems.Add("Some shortcuts couldn't be set up:\n\n" + string.Join("\n", HotkeyProblems));
        }

        return problems.Count > 0 ? string.Join("\n\n", problems) : null;
    }

    internal void SetStartWithWindows(bool enabled)
    {
        var updated = Settings.Clone();
        updated.StartWithWindows = enabled;
        // Not the hotkey problems: they have nothing to do with this click.
        if (ApplySettings(updated, withHotkeyProblems: false) is { } error)
        {
            ReportFailure(error); // a tray click: show it, not only log it
        }
    }

    /// <summary>Returns the error (also logged), or null.</summary>
    private string? TryApplyStartWithWindows()
    {
        try
        {
            StartWithWindows.Apply(Settings.StartWithWindows);
            return null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            var error = "Couldn't change Start with Windows: " + ex.Message;
            ReportStatus(error);
            return error;
        }
    }

    /// <summary>Turn all shortcuts off while the user records a new one in the settings window.</summary>
    internal void SuspendHotkeys(bool suspend)
    {
        if (suspend == _hotkeysSuspended)
        {
            return;
        }

        _hotkeysSuspended = suspend;
        if (suspend)
        {
            UnregisterHotkeys();
        }
        else
        {
            RegisterHotkeys();
        }
    }

    /// <summary>
    /// Turn the shortcuts off. The keyboard hook itself stays installed with no hotkeys, so a hotkey press it hid
    /// still gets its release hidden; a new hook would let that release through without its press.
    /// </summary>
    private void UnregisterHotkeys()
    {
        _hotkeys?.Dispose();
        _hotkeys = null;
        _keyboardHook?.Clear();
    }

    private void RegisterHotkeys()
    {
        UnregisterHotkeys();
        HotkeyProblems.Clear();
        HookedHotkeys.Clear();
        if (_hotkeysSuspended)
        {
            return;
        }

        _hotkeys = new HotkeyManager();
        if (_keyboardHook is not { IsUsable: true })
        {
            _keyboardHook?.Dispose();
            _keyboardHook = new KeyboardHook(Dispatcher, OnKeyboardHookStopped);
        }
        else
        {
            _keyboardHook.Reinstall(); // in case Windows removed it for answering too slowly
        }

        var hook = _keyboardHook;

        void Add(string text, Action action)
        {
            if (string.IsNullOrWhiteSpace(text) || _hotkeys.Register(text, action) is not { } problem)
            {
                return;
            }

            // Windows (or another app) owns it: take it with the keyboard hook instead.
            if (Hotkey.TryParse(text, out var hotkey) && hook.Add(hotkey, action))
            {
                HookedHotkeys.Add(hotkey.ToString());
            }
            else
            {
                HotkeyProblems.Add(hook.LastError is { } error ? $"{problem}; the keyboard-hook fallback isn't working either ({error})" : problem);
            }
        }

        Add(Settings.ToggleCubeHotkey, () =>
        {
            EventLog.Write($"hotkey {Settings.ToggleCubeHotkey}");
            Cube?.Toggle(closeIfOpening: true);
        });
        for (var i = 0; i < Settings.SwitchToDesktopHotkeys.Count; i++)
        {
            var index = i;
            Add(Settings.SwitchToDesktopHotkeys[i], () => SwitchFromHotkey(index));
        }

        EventLog.Write($"hotkeys: via keyboard hook=[{string.Join(", ", HookedHotkeys)}] problems=[{string.Join(" | ", HotkeyProblems)}]");
    }

    /// <summary>
    /// The keyboard hook's thread stopped on its own: set the hotkeys up again, at most 3 times an hour, and tell the
    /// user if any hotkey depended on it.
    /// </summary>
    private void OnKeyboardHookStopped(string reason)
    {
        if (HookedHotkeys.Count == 0)
        {
            return; // nothing depended on it; the next RegisterHotkeys makes a new one if needed
        }

        var hooked = string.Join(", ", HookedHotkeys);

        if (!_hookRestarts.TryRestart(TimeSpan.FromMilliseconds(Environment.TickCount64)))
        {
            // Saving the shortcuts or restarting The Cube still makes a new hook; only the automatic retry stops.
            ReportFailure($"The keyboard hook keeps stopping ({reason}), so {hooked} won't work until the shortcuts are saved again or The Cube is restarted.");
            HotkeyProblems.AddRange(HookedHotkeys.Select(h => $"{h}: the keyboard hook keeps stopping ({reason})"));
            HookedHotkeys.Clear();
            return;
        }

        ReportFailure($"The keyboard hook stopped ({reason}); setting up {hooked} again.");
        RegisterHotkeys();
    }

    /// <summary>Log a status message and show it in the Diagnostics window if that's open.</summary>
    internal void ReportStatus(string message)
    {
        EventLog.Write("status: " + message);
        Status?.Invoke(message);
    }

    /// <summary>Report a failure the user caused directly (a hotkey or pager click): log it and show a tray balloon.</summary>
    internal void ReportFailure(string message)
    {
        ReportStatus(message);
        _tray?.ShowBalloon("The Cube", message);
    }

    private void SwitchFromHotkey(int index)
    {
        if (Desktops is null || Cube?.IsOpen == true)
        {
            return;
        }

        try
        {
            if (DesktopActions.SwitchTo(Desktops, index, animate: true))
            {
                EventLog.Write($"hotkey: switched to desktop {index + 1}");
                ReportStatus($"Switched to desktop {index + 1}");
            }
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidCastException)
        {
            ReportFailure("Couldn't switch desktop: " + ex.Message);
        }
    }

    internal void ShowSettings()
    {
        if (_settingsWindow is { IsLoaded: true })
        {
            _settingsWindow.Activate();
            return;
        }

        _settingsWindow = new SettingsWindow(this);
        _settingsWindow.Closed += (_, _) =>
        {
            SuspendHotkeys(false);
            _settingsWindow = null;
        };
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    internal void ShowDiagnostics()
    {
        if (_diagnosticsWindow is { IsLoaded: true })
        {
            _diagnosticsWindow.Activate();
            return;
        }

        _diagnosticsWindow = new DiagnosticsWindow(this);
        _diagnosticsWindow.Closed += (_, _) => _diagnosticsWindow = null;
        _diagnosticsWindow.Show();
        _diagnosticsWindow.Activate();
    }

    private bool _showingError;
    private DateTime _lastErrorBox = DateTime.MinValue;

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        WriteErrorLog("unhandled error", e.Exception);

        // A failing timer would otherwise stack up a new box every tick (the box runs a nested message loop).
        if (_showingError || DateTime.UtcNow - _lastErrorBox < TimeSpan.FromSeconds(30))
        {
            return;
        }

        _showingError = true;
        try
        {
            MessageBox.Show(e.Exception.Message + "\n\nDetails were written to error.log in " + SettingsDirectory,
                "The Cube — unexpected error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _showingError = false;
            _lastErrorBox = DateTime.UtcNow;
        }
    }

    private static void WriteErrorLog(string what, Exception? ex)
    {
        try
        {
            Directory.CreateDirectory(SettingsDirectory);
            File.AppendAllText(Path.Combine(SettingsDirectory, "error.log"), EventLog.WithoutProfile($"{DateTime.Now:u} {what}: {ex}\n\n"));
        }
        catch (Exception logEx) when (logEx is IOException or UnauthorizedAccessException)
        {
            // Nowhere to log.
        }

        EventLog.Write($"{what}: {ex?.GetType().Name}: {ex?.Message}");
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        _edges?.Dispose();
        _pager?.Dispose();
        UnregisterHotkeys();
        _keyboardHook?.Dispose();
        _keyboardHook = null;
        try
        {
            Cube?.Shutdown();
        }
        catch (Exception ex)
        {
            EventLog.Write("exit: closing kept cube windows failed: " + ex); // carry on releasing the rest
        }

        _showWait?.Unregister(null);
        _showEvent?.Dispose();
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}
