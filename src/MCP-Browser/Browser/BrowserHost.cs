using MCP_Browser.Core;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MCP_Browser.Browser
{
    /// <summary>Raised when the user closes the browser window while a tool call is using it.</summary>
    public class BrowserWindowClosedException : Exception
    {
        public BrowserWindowClosedException(string windowName = null)
            : base(string.IsNullOrEmpty(windowName) || string.Equals(windowName, BrowserHost.DefaultWindowName, StringComparison.OrdinalIgnoreCase)
                ? "The user closed the browser window while this action was running. Call the tool again - the window is reopened automatically."
                : $"The browser window '{windowName}' was closed while this action was running. Call the tool again to reopen it.") { }
    }

    /// <summary>Raised when a target DOM element cannot be found.</summary>
    public class ElementNotFoundException : Exception
    {
        public ElementNotFoundException(string message) : base(message) { }
    }

    /// <summary>Raised when a target element remains disabled after waiting.</summary>
    public class ElementDisabledException : Exception
    {
        public ElementDisabledException(string message) : base(message) { }
    }

    /// <summary>A CSS selector matched more than one element, so acting on it would be a guess.</summary>
    public class AmbiguousElementException : Exception
    {
        public AmbiguousElementException(string message) : base(message) { }
    }

    /// <summary>
    /// Owns the browser's UI thread, the shared CoreWebView2Environment, and
    /// the lifetime of one or more named browser windows.
    ///
    /// Lifecycle
    ///  - Start() spins up a dedicated STA thread running a WinForms message loop
    ///    with NO window. The process therefore starts invisible.
    ///  - Tool calls target "default" unless a "window" name is supplied.
    ///  - Each named window has its own BrowserForm, tab list, and SemaphoreSlim
    ///    gate, so concurrent tool calls targeting different windows run in parallel
    ///    while calls targeting the same window are serialized cleanly.
    ///  - Named windows default to sharing the main WebView2 profile (cookies/logins),
    ///    or can be opened with private=true (InPrivate with an isolated ProfileName).
    ///
    /// This file holds the lifecycle and multi-window tab management; the page
    /// operations the tools call are in BrowserHost.Operations.cs, diagnostics
    /// capture in BrowserHost.Diagnostics.cs.
    /// </summary>
    public partial class BrowserHost
    {
        public const string DefaultWindowName = "default";

        private const int InitTimeoutMs = 60000;
        private const int RestoreTimeoutMs = 15000;

        // Ambient target window for the current async/thread execution context.
        private static readonly AsyncLocal<string> _ambientWindow = new AsyncLocal<string>();
        // Tracks the window whose Gate is already held by the current async flow (e.g. browser_batch).
        private static readonly AsyncLocal<BrowserWindow> _heldGate = new AsyncLocal<BrowserWindow>();

        public static string CurrentWindowName =>
            string.IsNullOrWhiteSpace(_ambientWindow.Value) ? DefaultWindowName : _ambientWindow.Value;

        public static string NormalizeWindowName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return DefaultWindowName;
            return name.Trim();
        }

        public static bool IsDefaultWindow(string name)
        {
            return string.Equals(NormalizeWindowName(name), DefaultWindowName, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Scopes all BrowserHost calls in the current async flow to the given window name.</summary>
        public static IDisposable UseWindow(string windowName)
        {
            string prev = _ambientWindow.Value;
            _ambientWindow.Value = NormalizeWindowName(windowName);
            return new WindowScope(prev);
        }

        private sealed class WindowScope : IDisposable
        {
            private readonly string _previous;
            public WindowScope(string previous) { _previous = previous; }
            public void Dispose() { _ambientWindow.Value = _previous; }
        }

        // ---- UI thread plumbing ----------------------------------------------
        private Thread _uiThread;
        private Control _invoker;                       // hidden; marshals calls onto the UI thread
        private readonly ManualResetEventSlim _uiReady = new ManualResetEventSlim(false);

        // ---- Shared WebView2 environment (touched on UI thread only) ---------
        private CoreWebView2Environment _env;
        private Task<CoreWebView2Environment> _envTask;

        // ---- Multi-window registry -------------------------------------------
        private readonly object _windowsLock = new object();
        private readonly Dictionary<string, BrowserWindow> _windows =
            new Dictionary<string, BrowserWindow>(StringComparer.OrdinalIgnoreCase);
        private int _cascadeCounter;

        private BrowserWindow GetExistingWindow(string name)
        {
            string key = NormalizeWindowName(name);
            lock (_windowsLock)
            {
                _windows.TryGetValue(key, out BrowserWindow win);
                return win;
            }
        }

        private BrowserWindow GetOrCreateWindow(string name, bool isPrivate)
        {
            string key = NormalizeWindowName(name);
            lock (_windowsLock)
            {
                if (!_windows.TryGetValue(key, out BrowserWindow win))
                {
                    win = new BrowserWindow(key, isPrivate);
                    _windows[key] = win;
                }
                return win;
            }
        }

        // Shorthand properties for BrowserHost.Operations.cs and BrowserHost.Diagnostics.cs
        // (always evaluated inside the active window's AsyncLocal scope on the UI thread).
        private BrowserWindow CurrentWin => GetExistingWindow(CurrentWindowName);
        private bool HasWindow => CurrentWin != null && CurrentWin.HasWindow;
        private BrowserForm _form => CurrentWin.Form;
        private List<BrowserTab> _tabs => CurrentWin.Tabs;
        private int _activeIndex
        {
            get => CurrentWin.ActiveIndex;
            set => CurrentWin.ActiveIndex = value;
        }
        private BrowserTab ActiveTab => CurrentWin.ActiveTab;
        private WebView2 _webView => CurrentWin.WebView;
        private CoreWebView2 _core => CurrentWin.Core;

        // ---- Process-level lifecycle ----------------------------------------

        /// <summary>Starts the UI thread. No window is created.</summary>
        public void Start()
        {
            _uiThread = new Thread(UiThreadMain) { IsBackground = true, Name = "browser-ui" };
            _uiThread.SetApartmentState(ApartmentState.STA);
            _uiThread.Start();
            _uiReady.Wait();
        }

        private void UiThreadMain()
        {
            // A stray exception in a UI event handler must not pop a crash dialog
            // or take the MCP server down with it.
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) => Diag.Log("UI thread exception: " + e.Exception);

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            _invoker = new Control();
            _invoker.CreateControl();
            var forceHandle = _invoker.Handle;

            Diag.Log("UI thread ready (no window yet)");
            _uiReady.Set();

            // No main form: the loop outlives every browser window.
            Application.Run();
        }

        /// <summary>Closes all open windows (if any) and stops the UI thread.</summary>
        public void Shutdown()
        {
            try
            {
                _invoker.Invoke(new Action(() =>
                {
                    List<BrowserWindow> all;
                    lock (_windowsLock)
                        all = _windows.Values.ToList();

                    foreach (BrowserWindow win in all)
                    {
                        win.ExplicitlyClosed = true;
                        win.SavedUrls.Clear();
                        if (win.Form != null && !win.Form.IsDisposed)
                        {
                            try { win.Form.Close(); } catch { }
                        }
                    }
                    Application.ExitThread();
                }));
            }
            catch { }
        }

        // ---- UI-thread marshaling -------------------------------------------

        /// <summary>
        /// Acquires the per-window gate for the current ambient window and holds it
        /// until disposed (used by browser_batch so all steps run atomically on the
        /// window). Nested RunOnUi calls on the same async flow reuse the held gate.
        /// </summary>
        public IDisposable LockCurrentWindow()
        {
            string winName = CurrentWindowName;
            BrowserWindow win = AcquireWindowGate(winName, out bool acquired);
            if (!acquired)
                return new NoopDisposable();

            BrowserWindow prev = _heldGate.Value;
            _heldGate.Value = win;
            return new GateReleaseScope(win, prev);
        }

        private sealed class NoopDisposable : IDisposable { public void Dispose() { } }

        private sealed class GateReleaseScope : IDisposable
        {
            private readonly BrowserWindow _win;
            private readonly BrowserWindow _prev;
            public GateReleaseScope(BrowserWindow win, BrowserWindow prev) { _win = win; _prev = prev; }
            public void Dispose()
            {
                _heldGate.Value = _prev;
                _win.Gate.Release();
            }
        }

        private BrowserWindow AcquireWindowGate(string winName, out bool acquired)
        {
            BrowserWindow held = _heldGate.Value;
            if (held != null && string.Equals(held.Name, winName, StringComparison.OrdinalIgnoreCase))
            {
                bool stillCurrent;
                lock (_windowsLock)
                    stillCurrent = _windows.TryGetValue(winName, out BrowserWindow current) && ReferenceEquals(current, held);
                if (stillCurrent)
                {
                    acquired = false;
                    return held;
                }
            }

            while (true)
            {
                BrowserWindow candidate = GetOrCreateWindow(winName, isPrivate: false);
                candidate.Gate.Wait();

                bool stillCurrent;
                lock (_windowsLock)
                    stillCurrent = _windows.TryGetValue(winName, out BrowserWindow current) && ReferenceEquals(current, candidate);

                if (stillCurrent)
                {
                    acquired = true;
                    return candidate;
                }

                // The window was closed and removed from _windows while we waited; retry with a fresh entry.
                candidate.Gate.Release();
            }
        }

        /// <summary>
        /// Runs a browser operation on the UI thread for the current ambient window
        /// and blocks until it finishes. Guarantees a live, initialised browser window
        /// first - creating one when none exists yet or the user has closed it.
        /// </summary>
        public T RunOnUi<T>(Func<Task<T>> func)
        {
            string winName = CurrentWindowName;
            BrowserWindow win = AcquireWindowGate(winName, out bool acquired);
            try
            {
                var task = (Task<T>)_invoker.Invoke(new Func<Task<T>>(() => RunWithWindowAsync(win, func)));
                return task.GetAwaiter().GetResult();
            }
            finally
            {
                if (acquired)
                    win.Gate.Release();
            }
        }

        public void RunOnUi(Func<Task> func)
        {
            RunOnUi(async () => { await func(); return true; });
        }

        /// <summary>Runs on the UI thread WITHOUT opening a window.</summary>
        private T InvokeUi<T>(Func<T> func)
        {
            string winName = CurrentWindowName;
            return (T)_invoker.Invoke(new Func<T>(() =>
            {
                using (UseWindow(winName))
                    return func();
            }));
        }

        private async Task<T> RunWithWindowAsync<T>(BrowserWindow win, Func<Task<T>> func)
        {
            using (UseWindow(win.Name))
            {
                Task closed = await EnsureWindowAsync(win);

                Task<T> work;
                try
                {
                    work = func();
                }
                catch (Exception) when (closed.IsCompleted)
                {
                    throw new BrowserWindowClosedException(win.Name);
                }

                // WebView2 calls that are in flight when the window is destroyed may
                // never complete; racing them against the close keeps the server alive.
                if (await Task.WhenAny(work, closed) != work)
                {
                    var ignored = work.ContinueWith(t => { var e = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                    throw new BrowserWindowClosedException(win.Name);
                }

                try
                {
                    return await work;
                }
                catch (Exception) when (closed.IsCompleted)
                {
                    throw new BrowserWindowClosedException(win.Name);
                }
            }
        }

        // ---- Shared WebView2 environment -------------------------------------

        private Task<CoreWebView2Environment> EnsureEnvironmentAsync()
        {
            if (_env != null)
                return Task.FromResult(_env);

            if (_envTask == null || _envTask.IsFaulted || _envTask.IsCanceled)
                _envTask = CreateEnvironmentCoreAsync();

            return _envTask;
        }

        private async Task<CoreWebView2Environment> CreateEnvironmentCoreAsync()
        {
            Diag.Log("CreateEnvironmentCoreAsync: userDataFolder=" + McpConfig.UserDataFolder);
            _env = await CoreWebView2Environment.CreateAsync(null, McpConfig.UserDataFolder, null);
            return _env;
        }

        private static string SanitizeProfileName(string windowName)
        {
            var sb = new StringBuilder("mcp_");
            foreach (char c in windowName)
            {
                if (char.IsLetterOrDigit(c) || c == '-' || c == '_')
                    sb.Append(c);
                else
                    sb.Append('_');
            }
            return sb.ToString();
        }

        // ---- Window lifecycle ------------------------------------------------

        /// <summary>
        /// Makes sure the given browser window exists and its WebView2 is ready.
        /// Returns a task that completes when THAT window is closed.
        /// </summary>
        private async Task<Task> EnsureWindowAsync(BrowserWindow win)
        {
            bool created = false;
            if (win.Form == null || win.Form.IsDisposed)
            {
                CreateWindow(win);
                created = true;
            }

            BrowserForm form = win.Form;
            Task closed = win.ClosedTcs.Task;
            Task init = win.InitTask;

            Task first = await Task.WhenAny(init, closed, Task.Delay(InitTimeoutMs));

            // A failed start-up closes its own window; report the real cause
            // rather than blaming the user for the close.
            if (win.InitFailure != null && init.IsCompleted)
            {
                Exception failure = win.InitFailure;
                throw new InvalidOperationException("The browser could not start: " + failure.Message, failure);
            }
            if (first == closed)
                throw new BrowserWindowClosedException(win.Name);
            if (first != init)
                throw new TimeoutException("WebView2 did not initialize within 60 s. Is the Microsoft Edge WebView2 Runtime installed?");
            await init;     // surfaces an initialisation failure

            // A freshly opened window was already raised in CreateWindow().
            if (!created && McpConfig.BringToFrontOnEveryCall)
                NativeMethods.ForceForeground(form);

            return closed;
        }

        private void CreateWindow(BrowserWindow win)
        {
            Diag.Log($"CreateWindow: name={win.Name}, private={win.IsPrivate}");
            win.Tabs.Clear();
            win.ActiveIndex = 0;
            win.ClosedTcs = new TaskCompletionSource<bool>();
            win.InitFailure = null;
            win.ExplicitlyClosed = false;

            int cascade = IsDefaultWindow(win.Name) ? 0 : Interlocked.Increment(ref _cascadeCounter);
            var form = new BrowserForm(win.Name, win.IsPrivate, cascade);

            form.NavigateRequested += url => { if (win.HasWindow) TryUi(() => win.Core.Navigate(url)); };
            form.BackRequested += () => { if (win.HasWindow && win.Core.CanGoBack) TryUi(() => win.Core.GoBack()); };
            form.ForwardRequested += () => { if (win.HasWindow && win.Core.CanGoForward) TryUi(() => win.Core.GoForward()); };
            form.ReloadRequested += () => { if (win.HasWindow) TryUi(() => win.Core.Reload()); };
            form.TabSelected += index => { if (win.HasWindow && index >= 0 && index < win.Tabs.Count) SetActiveTab(win, index); };
            form.TabCloseRequested += index =>
            {
                if (!win.HasWindow || win.Tabs.Count <= 1) return;
                int target = index < 0 ? win.ActiveIndex : index;
                if (target >= 0 && target < win.Tabs.Count) RemoveTab(win, target);
            };
            form.NewTabRequested += async () =>
            {
                if (!win.HasWindow) return;
                try
                {
                    BrowserTab t = await AddTabAsync(win);
                    SetActiveTab(win, win.Tabs.IndexOf(t));
                }
                catch (Exception ex) { Diag.Log("NewTabRequested failed: " + ex.Message); }
            };
            form.FormClosed += (s, e) => OnWindowClosed(win, form);

            win.Form = form;
            form.Show();

            // The AI just asked for the browser: put it in front of the user.
            NativeMethods.ForceForeground(form);

            win.InitTask = InitWindowAsync(win, form);
        }

        private async Task InitWindowAsync(BrowserWindow win, BrowserForm form)
        {
            try
            {
                await EnsureEnvironmentAsync();

                await AddTabAsync(win);
                SetActiveTab(win, 0);

                await RestoreSavedTabsAsync(win);
                Diag.Log($"InitWindowAsync: ready (window={win.Name}, private={win.IsPrivate})");
            }
            catch (Exception ex)
            {
                Diag.Log($"InitWindowAsync ({win.Name}): EXCEPTION " + ex);
                // Leave nothing half-built behind: the next call starts clean.
                if (win.Form == form && !form.IsDisposed)
                {
                    win.InitFailure = ex;
                    win.SavedUrls.Clear();
                    form.Close();
                }
                throw;
            }
        }

        /// <summary>Reopens the pages that were showing when the user closed the window.</summary>
        private async Task RestoreSavedTabsAsync(BrowserWindow win)
        {
            List<string> urls = win.SavedUrls;
            int active = win.SavedActiveIndex;
            win.SavedUrls = new List<string>();

            if (!McpConfig.RestoreTabsOnReopen || !urls.Any(UrlUtil.IsRestorable))
                return;

            for (int i = 0; i < urls.Count; i++)
            {
                BrowserTab tab = i == 0 ? win.Tabs[0] : await AddTabAsync(win);
                if (!UrlUtil.IsRestorable(urls[i])) continue;
                try
                {
                    string url = urls[i];
                    await RunNavigationAsync(tab.Core, () => tab.Core.Navigate(url), "restore", RestoreTimeoutMs);
                }
                catch (Exception ex)
                {
                    Diag.Log("Restore of " + urls[i] + " failed: " + ex.Message);
                }
            }

            SetActiveTab(win, Math.Max(0, Math.Min(active, win.Tabs.Count - 1)));
        }

        private void OnWindowClosed(BrowserWindow win, BrowserForm form)
        {
            if (win.Form != form) return;
            Diag.Log($"Window '{win.Name}' closed (explicit={win.ExplicitlyClosed}); process stays alive");

            if (win.ExplicitlyClosed)
            {
                win.SavedUrls.Clear();
                win.SavedActiveIndex = 0;
            }
            else
            {
                win.SavedUrls = win.Tabs.Select(t => t.LastUrl).ToList();
                win.SavedActiveIndex = win.ActiveIndex;
            }

            win.Tabs.Clear();
            win.ActiveIndex = 0;
            win.Form = null;
            win.ClosedTcs.TrySetResult(true);

            if (win.ExplicitlyClosed && !IsDefaultWindow(win.Name))
            {
                lock (_windowsLock)
                    _windows.Remove(win.Name);
            }
        }

        private static void TryUi(Action act)
        {
            try { act(); }
            catch (Exception ex) { Diag.Log("UI action failed: " + ex.Message); }
        }

        // ---- Window management (the open/close/list/show/hide tools) ---------

        /// <summary>
        /// Explicitly opens a named browser window (shared cookies by default, or
        /// isolated InPrivate profile when isPrivate=true).
        /// </summary>
        public string OpenWindow(string windowName, bool isPrivate)
        {
            string key = NormalizeWindowName(windowName);
            if (isPrivate && IsDefaultWindow(key))
                throw new ArgumentException("The default window cannot be private. Provide a custom window name for a private window.");

            BrowserWindow win;
            bool alreadyOpen;
            lock (_windowsLock)
            {
                if (_windows.TryGetValue(key, out win))
                {
                    alreadyOpen = win.Form != null && !win.Form.IsDisposed;
                    if (alreadyOpen && win.IsPrivate != isPrivate)
                        throw new ArgumentException(
                            $"Window '{key}' is already open as {(win.IsPrivate ? "private" : "shared")}. " +
                            "Close it first with browser_close_window or choose a different window name.");
                    if (!alreadyOpen)
                        win.IsPrivate = isPrivate;
                }
                else
                {
                    win = new BrowserWindow(key, isPrivate);
                    _windows[key] = win;
                    alreadyOpen = false;
                }
            }

            win.Gate.Wait();
            try
            {
                var task = (Task<string>)_invoker.Invoke(new Func<Task<string>>(() => OpenWindowCoreAsync(win, alreadyOpen)));
                return task.GetAwaiter().GetResult();
            }
            finally
            {
                win.Gate.Release();
            }
        }

        private async Task<string> OpenWindowCoreAsync(BrowserWindow win, bool alreadyOpen)
        {
            using (UseWindow(win.Name))
            {
                await EnsureWindowAsync(win);
                NativeMethods.ForceForeground(win.Form);
                string mode = win.IsPrivate ? "private (isolated cookies)" : "shared cookies";
                return alreadyOpen
                    ? $"Window '{win.Name}' is already open ({mode}) and brought to front."
                    : $"Opened browser window '{win.Name}' ({mode}). Pass window=\"{win.Name}\" to subsequent tool calls to target it.";
            }
        }

        /// <summary>
        /// Closes the specified window immediately (even if a call is waiting on it)
        /// and discards its saved tabs. Never opens a window.
        /// </summary>
        public string CloseWindow(string windowName)
        {
            string key = NormalizeWindowName(windowName);
            BrowserWindow win = GetExistingWindow(key);
            if (win == null)
                return $"Browser window '{key}' is not open; nothing to close.";

            return (string)_invoker.Invoke(new Func<string>(() =>
            {
                if (win.Form == null || win.Form.IsDisposed)
                {
                    if (!IsDefaultWindow(key))
                    {
                        lock (_windowsLock)
                        {
                            if (_windows.TryGetValue(key, out BrowserWindow current) && ReferenceEquals(current, win))
                                _windows.Remove(key);
                        }
                    }
                    return $"Browser window '{key}' is not open; nothing to close.";
                }

                win.ExplicitlyClosed = true;
                win.SavedUrls.Clear();
                win.Form.Close();
                return $"Closed browser window '{key}'.";
            }));
        }

        /// <summary>Lists all currently open browser windows as JSON.</summary>
        public string ListWindows()
        {
            return (string)_invoker.Invoke(new Func<string>(() =>
            {
                List<BrowserWindow> snapshot;
                lock (_windowsLock)
                    snapshot = _windows.Values.ToList();

                var arr = new JArray();
                foreach (BrowserWindow win in snapshot)
                {
                    if (win.Form == null || win.Form.IsDisposed) continue;
                    string url = "";
                    string title = "";
                    if (win.HasWindow)
                    {
                        try { url = win.ActiveTab.Core?.Source ?? win.ActiveTab.LastUrl ?? ""; } catch { }
                        try { title = win.ActiveTab.Core?.DocumentTitle ?? ""; } catch { }
                    }
                    arr.Add(new JObject
                    {
                        ["name"] = win.Name,
                        ["is_default"] = IsDefaultWindow(win.Name),
                        ["private"] = win.IsPrivate,
                        ["minimized"] = win.Form.WindowState == FormWindowState.Minimized,
                        ["tab_count"] = win.Tabs.Count,
                        ["active_url"] = url,
                        ["active_title"] = title
                    });
                }
                return arr.ToString(Formatting.Indented);
            }));
        }

        /// <summary>Restores, raises and focuses the current window. Call inside RunOnUi.</summary>
        public Task<string> ShowWindowAsync()
        {
            BrowserWindow win = CurrentWin;
            NativeMethods.ForceForeground(win.Form);
            if (!NativeMethods.IsShown(win.Form))
                return Task.FromResult($"Tried to show browser window '{win.Name}', but Windows still reports it as hidden or minimized. " +
                                       "The page keeps working; ask the user to restart the AI client if they need to see it.");
            return Task.FromResult($"Browser window '{win.Name}' is open, in front and focused.");
        }

        /// <summary>Minimizes the current window to the taskbar. Never opens one.</summary>
        public string MinimizeWindow()
        {
            return InvokeUi(() =>
            {
                BrowserWindow win = CurrentWin;
                if (win == null || win.Form == null || win.Form.IsDisposed)
                    return $"Browser window '{CurrentWindowName}' is not open; nothing to hide.";
                win.Form.WindowState = FormWindowState.Minimized;
                return $"Browser window '{win.Name}' minimized to the taskbar. It keeps working; a screenshot restores it.";
            });
        }

        // ---- Tabs ------------------------------------------------------------

        private Task<BrowserTab> AddTabAsync() => AddTabAsync(CurrentWin);
        private void SetActiveTab(int index) => SetActiveTab(CurrentWin, index);
        private void RemoveTab(int index) => RemoveTab(CurrentWin, index);

        private async Task<BrowserTab> AddTabAsync(BrowserWindow win)
        {
            BrowserForm form = win.Form;
            var tab = new BrowserTab
            {
                Id = win.NextTabId++,
                View = new WebView2 { Dock = DockStyle.Fill }
            };

            // The control must be visible while its handle is created, otherwise
            // EnsureCoreWebView2Async has no window to attach to. SetActiveTab
            // fixes up visibility once initialisation has completed.
            form.Content.Controls.Add(tab.View);

            if (win.IsPrivate)
            {
                var options = _env.CreateCoreWebView2ControllerOptions();
                options.IsInPrivateModeEnabled = true;
                options.ProfileName = SanitizeProfileName(win.Name);
                await tab.View.EnsureCoreWebView2Async(_env, options);
            }
            else
            {
                await tab.View.EnsureCoreWebView2Async(_env);
            }

            tab.Core = tab.View.CoreWebView2;
            tab.LastUrl = tab.Core.Source ?? "";

            var settings = tab.Core.Settings;
            settings.AreDefaultContextMenusEnabled = true;
            settings.IsStatusBarEnabled = false;

            tab.Core.SourceChanged += (s, e) =>
            {
                tab.LastUrl = tab.Core.Source ?? "";
                UpdateToolbar(win);
                UpdateTabBar(win);
            };
            tab.Core.DocumentTitleChanged += (s, e) => UpdateTabBar(win);
            tab.Core.HistoryChanged += (s, e) => UpdateToolbar(win);

            // A new top-level navigation starts a fresh diagnostic window, so
            // captured console/network entries always describe the current page.
            tab.Core.NavigationStarting += (s, e) =>
            {
                tab.ClearLogs();
                tab.ForgetRequests();
            };

            // window.open / target=_blank would otherwise spawn a detached popup
            // window that no tool can see or drive. Host it as a tab instead.
            tab.Core.NewWindowRequested += (s, e) => OnNewWindowRequested(win, e);
            tab.Core.WindowCloseRequested += (s, e) => OnTabAskedToClose(win, tab);

            // Downloads are saved silently into McpConfig.DownloadFolder and reported
            // back to the agent: a Save dialog would wait for a human who may not be there.
            DownloadTracker.Attach(tab.Core, win.Name);

            if (McpConfig.AutoAcceptDialogs)
            {
                settings.AreDefaultScriptDialogsEnabled = false;
                tab.Core.ScriptDialogOpening += (s, e) => OnScriptDialog(tab, e);
            }

            await EnableDiagnosticsAsync(tab);

            win.Tabs.Add(tab);
            UpdateTabBar(win);
            return tab;
        }

        private async void OnNewWindowRequested(BrowserWindow win, CoreWebView2NewWindowRequestedEventArgs e)
        {
            CoreWebView2Deferral deferral = e.GetDeferral();
            try
            {
                BrowserTab tab = await AddTabAsync(win);
                e.NewWindow = tab.Core;     // keeps window.opener and the pending request intact
                e.Handled = true;
                SetActiveTab(win, win.Tabs.IndexOf(tab));
                Diag.Log($"Popup hosted as tab {tab.Id} in window '{win.Name}'");
            }
            catch (Exception ex)
            {
                Diag.Log("NewWindowRequested failed: " + ex.Message);
            }
            finally
            {
                deferral.Complete();
            }
        }

        private void OnTabAskedToClose(BrowserWindow win, BrowserTab tab)
        {
            int index = win.Tabs.IndexOf(tab);
            if (index < 0 || win.Tabs.Count <= 1) return;
            RemoveTab(win, index);
        }

        private void OnScriptDialog(BrowserTab tab, CoreWebView2ScriptDialogOpeningEventArgs e)
        {
            string kind = e.Kind.ToString().ToLowerInvariant();
            tab.Add(new LogEntry
            {
                Kind = "console",
                Level = "info",
                Text = $"[dialog:{kind}] {e.Message} (auto-accepted)",
                Url = e.Uri,
                TimeUtc = DateTime.UtcNow
            });

            if (e.Kind == CoreWebView2ScriptDialogKind.Prompt)
                e.ResultText = e.DefaultText;
            e.Accept();
        }

        private void SetActiveTab(BrowserWindow win, int index)
        {
            win.ActiveIndex = index;
            for (int i = 0; i < win.Tabs.Count; i++)
                win.Tabs[i].View.Visible = (i == index);

            win.Tabs[index].View.BringToFront();
            UpdateToolbar(win);
            UpdateTabBar(win);
        }

        private void UpdateTabBar(BrowserWindow win)
        {
            if (win.Form == null || win.Form.IsDisposed) return;
            var items = new List<TabStripItem>(win.Tabs.Count);
            foreach (BrowserTab t in win.Tabs)
            {
                string url = t.LastUrl ?? "";
                string title = "";
                try { title = t.Core?.DocumentTitle ?? ""; } catch { }
                if (string.IsNullOrWhiteSpace(title))
                {
                    if (!string.IsNullOrWhiteSpace(url) && url != "about:blank")
                    {
                        try { title = new Uri(url).Host; } catch { }
                        if (string.IsNullOrWhiteSpace(title)) title = url;
                    }
                    else
                    {
                        title = "New Tab";
                    }
                }
                items.Add(new TabStripItem { Id = t.Id, Title = title, Url = url });
            }
            win.Form.UpdateTabs(items, win.ActiveIndex);
        }

        private void UpdateToolbar(BrowserWindow win)
        {
            if (!win.HasWindow) return;
            CoreWebView2 core = win.ActiveTab.Core;
            if (core == null) return;
            try { win.Form.SetNavigationState(core.Source, core.CanGoBack, core.CanGoForward); }
            catch { }
        }

        private void RemoveTab(BrowserWindow win, int index)
        {
            BrowserTab tab = win.Tabs[index];
            win.Tabs.RemoveAt(index);

            try
            {
                win.Form.Content.Controls.Remove(tab.View);
                tab.View.Dispose();
            }
            catch (Exception ex)
            {
                Diag.Log("RemoveTab dispose failed: " + ex.Message);
            }

            if (win.ActiveIndex >= win.Tabs.Count) win.ActiveIndex = win.Tabs.Count - 1;
            else if (win.ActiveIndex > index) win.ActiveIndex--;
            SetActiveTab(win, win.ActiveIndex);
        }
    }
}
