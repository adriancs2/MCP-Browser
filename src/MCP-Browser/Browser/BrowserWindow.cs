using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace MCP_Browser.Browser
{
    /// <summary>
    /// Holds the per-window state for one named browser window instance.
    /// All UI fields are touched on BrowserHost's STA UI thread only; Gate
    /// serializes concurrent tool calls targeting this same window while
    /// allowing calls targeting different windows to run in parallel.
    /// </summary>
    internal class BrowserWindow
    {
        public string Name { get; }
        public bool IsPrivate { get; set; }

        /// <summary>Serializes operations targeting this window.</summary>
        public SemaphoreSlim Gate { get; } = new SemaphoreSlim(1, 1);

        // ---- Window state (touched on the UI thread only) --------------------
        public BrowserForm Form;
        public Task InitTask;
        public Exception InitFailure;
        public TaskCompletionSource<bool> ClosedTcs;
        public readonly List<BrowserTab> Tabs = new List<BrowserTab>();
        public int ActiveIndex;
        public int NextTabId = 1;

        // Pages to reopen when the window comes back after the user closed it.
        public List<string> SavedUrls = new List<string>();
        public int SavedActiveIndex;

        // Set when closed via browser_close_window so saved tabs are discarded.
        public bool ExplicitlyClosed;

        public BrowserWindow(string name, bool isPrivate)
        {
            Name = name;
            IsPrivate = isPrivate;
        }

        public bool HasWindow => Form != null && !Form.IsDisposed && Tabs.Count > 0;
        public BrowserTab ActiveTab => Tabs[ActiveIndex];
        public WebView2 WebView => ActiveTab.View;
        public CoreWebView2 Core => ActiveTab.Core;
    }
}
