using MCP_Browser.Browser;
using MCP_Browser.Core;
using Newtonsoft.Json.Linq;

namespace MCP_Browser.Tools
{
    public class OpenWindowTool : BrowserTool
    {
        public OpenWindowTool(BrowserHost host) : base(host) { }

        public override string Name => "browser_open_window";
        public override string Description =>
            "Open (or focus) a named browser window with its own independent tabs. " +
            "By default (private=false), named windows share cookies and logins with the default window. " +
            "Set private=true to isolate cookies and storage in an InPrivate profile unique to this window " +
            "(cleared when closed; not allowed on the 'default' window). " +
            "Note: for shared-cookie windows, you can also just pass window='<name>' directly to any browser tool " +
            "and it will auto-create on first use.";

        public override bool SupportsWindowParam => false;

        public override ToolParamList Params => new ToolParamList()
            .String("window", "Unique name for the browser window (e.g. 'research', 'agent-2').", required: true)
            .Bool("private", "When true, isolate cookies and storage in an InPrivate profile for this window. Default: false (shares main cookies).", defaultValue: false);

        public override ToolResult Execute(JObject args)
        {
            string windowName = args.Value<string>("window");
            if (string.IsNullOrWhiteSpace(windowName))
                return ToolResult.Error("INVALID_PARAMS", "Missing 'window' parameter.");

            bool isPrivate = args.Value<bool?>("private") ?? false;
            return ToolResult.Success(Host.OpenWindow(windowName, isPrivate));
        }
    }

    public class CloseWindowTool : BrowserTool
    {
        public CloseWindowTool(BrowserHost host) : base(host) { }

        public override string Name => "browser_close_window";
        public override string Description =>
            "Close a browser window and discard its tabs. Omit 'window' (or pass 'default') to close the default window, " +
            "or pass a named window to close that specific instance. Does not open a window if it is not currently open.";

        public override ToolParamList Params => new ToolParamList();

        public override ToolResult Execute(JObject args)
        {
            string windowName = args.Value<string>("window");
            return ToolResult.Success(Host.CloseWindow(windowName));
        }
    }

    public class ListWindowsTool : BrowserTool
    {
        public ListWindowsTool(BrowserHost host) : base(host) { }

        public override string Name => "browser_list_windows";
        public override string Description =>
            "List all currently open browser windows as JSON: name, is_default, private, minimized, tab_count, active_url, and active_title.";

        public override bool SupportsWindowParam => false;

        public override ToolParamList Params => new ToolParamList();

        public override ToolResult Execute(JObject args)
        {
            return ToolResult.Success(Host.ListWindows());
        }
    }

    public class ShowWindowTool : BrowserTool
    {
        public ShowWindowTool(BrowserHost host) : base(host) { }

        public override string Name => "browser_show_window";
        public override string Description =>
            "Bring the browser window to the front and focus it - restoring it if minimized, and reopening it if the user " +
            "closed it. Use this when the user should look at the page. (The window already opens and comes to the front " +
            "by itself the first time any browser tool is used, so this is rarely needed.)";

        public override ToolParamList Params => new ToolParamList();

        public override ToolResult Execute(JObject args)
        {
            return ToolResult.Success(Host.RunOnUi(() => Host.ShowWindowAsync()));
        }
    }

    public class HideWindowTool : BrowserTool
    {
        public HideWindowTool(BrowserHost host) : base(host) { }

        public override string Name => "browser_hide_window";
        public override string Description =>
            "Minimize the browser window to the taskbar to get it out of the user's way. The page stays loaded and every " +
            "tool keeps working; browser_screenshot restores the window automatically (without stealing focus).";

        public override ToolParamList Params => new ToolParamList();

        public override ToolResult Execute(JObject args)
        {
            return ToolResult.Success(Host.MinimizeWindow());
        }
    }
}
