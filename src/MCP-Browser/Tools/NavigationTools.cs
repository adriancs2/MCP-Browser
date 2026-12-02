using MCP_Browser.Browser;
using MCP_Browser.Core;
using Newtonsoft.Json.Linq;
using System;

namespace MCP_Browser.Tools
{
    public class NavigateTool : BrowserTool
    {
        public NavigateTool(BrowserHost host) : base(host) { }

        public override string Name => "browser_navigate";
        public override string Description =>
            "Navigate the browser to a URL (a GET request). Accepts a bare host, an explicit scheme, and an optional port " +
            "(e.g. 'example.com', 'https://example.com/path', 'localhost:8080'). The browser session (cookies, storage) " +
            "persists across all tool calls. Returns the final URL, HTTP status, and page title.";

        public override ToolParamList Params => new ToolParamList()
            .String("url", "URL to navigate to. If no scheme is given, https:// is assumed (http:// for localhost / private IPs).", required: true)
            .Int("timeout_ms", "Max milliseconds to wait for navigation to complete. Default: configured navigation timeout.")
            .Bool("clear_cache", "When true, perform a full hard cache/site-data nuke (on-disk HTTP cache + in-memory cache + cookies + all site storage; logs out every site) BEFORE navigating. Saved passwords/autofill/history are kept. Default: false.", defaultValue: false);

        public override ToolResult Execute(JObject args)
        {
            string url = args.Value<string>("url");
            if (string.IsNullOrWhiteSpace(url))
                return ToolResult.Error("INVALID_PARAMS", "Missing 'url' parameter");

            url = UrlUtil.Normalize(url);

            int timeout = args.Value<int?>("timeout_ms") ?? McpConfig.NavigationTimeoutMs;
            bool clearCache = args.Value<bool?>("clear_cache") ?? false;
            string capturedUrl = url;
            string result = Host.RunOnUi(async () =>
            {
                string prefix = "";
                if (clearCache)
                    prefix = await Host.ClearCacheAsync() + "\n";
                return prefix + await Host.NavigateAsync(capturedUrl, timeout);
            });
            return ToolResult.Success(result);
        }
    }

    public class ClearCacheTool : BrowserTool
    {
        public ClearCacheTool(BrowserHost host) : base(host) { }

        public override string Name => "browser_clear_cache";
        public override string Description =>
            "Full hard cache/site-data nuke: wipes the on-disk HTTP cache and ALL site data (cookies, local/session " +
            "storage, IndexedDB, Cache Storage), then drops the in-memory HTTP cache and cookies. This logs out every " +
            "site and forces all resources to be re-fetched. Saved passwords, autofill, history and settings are kept. " +
            "Use when you need a guaranteed-fresh browser state.";

        public override ToolParamList Params => new ToolParamList();

        public override ToolResult Execute(JObject args)
        {
            string result = Host.RunOnUi(() => Host.ClearCacheAsync());
            return ToolResult.Success(result);
        }
    }

    public class ScrollTool : BrowserTool
    {
        public ScrollTool(BrowserHost host) : base(host) { }

        public override string Name => "browser_scroll";
        public override string Description =>
            "Scroll the current page. Use direction 'down'/'up' to scroll by a pixel amount, or 'top'/'bottom' to jump to the page edges. " +
            "Useful before taking another screenshot to reveal more content.";

        public override ToolParamList Params => new ToolParamList()
            .StringEnum("direction", "Scroll direction.", new[] { "down", "up", "top", "bottom" }, defaultValue: "down")
            .Int("amount", "Pixels to scroll for up/down. Default: 600.", defaultValue: 600);

        public override ToolResult Execute(JObject args)
        {
            string dir = (args.Value<string>("direction") ?? "down").ToLowerInvariant();
            int amount = args.Value<int?>("amount") ?? 600;

            string result;
            switch (dir)
            {
                case "up":
                    result = Host.RunOnUi(() => Host.ScrollByAsync(0, -Math.Abs(amount)));
                    break;
                case "top":
                    result = Host.RunOnUi(() => Host.ScrollToAsync(0, 0));
                    break;
                case "bottom":
                    result = Host.RunOnUi(() => Host.ExecuteScriptAsync(
                        "(function(){window.scrollTo(0,document.body.scrollHeight);return JSON.stringify({x:window.scrollX,y:window.scrollY});})()"));
                    break;
                default:
                    result = Host.RunOnUi(() => Host.ScrollByAsync(0, Math.Abs(amount)));
                    break;
            }
            return ToolResult.Success("Scrolled " + dir + ". Position: " + result);
        }
    }

    public class SetViewportTool : BrowserTool
    {
        public SetViewportTool(BrowserHost host) : base(host) { }

        public override string Name => "browser_set_viewport";
        public override string Description =>
            "Set the virtual browser viewport (resolution) in CSS pixels via CDP Emulation.setDeviceMetricsOverride. " +
            "Supports exact resolutions (e.g. 1080x1920 or 1024x1024) even when they exceed physical monitor height. " +
            "Affects subsequent screenshots and page layout.";

        public override ToolParamList Params => new ToolParamList()
            .Int("width", "Viewport width in pixels.", required: true)
            .Int("height", "Viewport height in pixels.", required: true)
            .Number("device_scale_factor", "Device pixel ratio override (0 = keep default, 1 = 1:1 CSS pixels). Default: 1.", defaultValue: 1)
            .Bool("mobile", "Emulate mobile viewport metrics. Default: false.", defaultValue: false);

        public override ToolResult Execute(JObject args)
        {
            int w = args.Value<int?>("width") ?? 0;
            int h = args.Value<int?>("height") ?? 0;
            if (w < 100 || h < 100 || w > 8000 || h > 8000)
                return ToolResult.Error("INVALID_PARAMS", "width/height must be between 100 and 8000.");

            double dpr = args.Value<double?>("device_scale_factor") ?? 1.0;
            if (dpr < 0 || dpr > 5.0)
                return ToolResult.Error("INVALID_PARAMS", "device_scale_factor must be between 0 and 5.0.");

            bool mobile = args.Value<bool?>("mobile") ?? false;

            string inner = Host.RunOnUi(() => Host.SetViewportAsync(w, h, dpr, mobile));
            return ToolResult.Success($"Viewport set to {w}x{h}. Inner size: {inner}");
        }
    }

    public class WaitForTool : BrowserTool
    {
        public WaitForTool(BrowserHost host) : base(host) { }

        public override string Name => "browser_wait_for";
        public override string Description =>
            "Wait for a condition instead of sleeping a fixed time. Give 'text' (visible page text, case-insensitive substring, e.g. \"Change saved\"), " +
            "'selector', or both (an element matching the selector whose text contains 'text'). Set gone=true to wait for it to DISAPPEAR " +
            "(e.g. a spinner). Or set idle=true alone to wait until the page has loaded, the DOM has stopped changing and no new network " +
            "requests are starting. Polls every 150 ms and returns as soon as the condition holds.";

        public override ToolParamList Params => new ToolParamList()
            .String("selector", "CSS selector to wait for.")
            .String("text", "Visible text to wait for (case-insensitive substring).")
            .Bool("gone", "Wait for the selector/text to disappear instead of appear. Default: false.", defaultValue: false)
            .Bool("idle", "Wait for DOM + network idle (ignores selector/text). Default: false.", defaultValue: false)
            .Int("quiet_ms", "For idle: how long the page must stay quiet. Default: 500.", defaultValue: 500)
            .Int("timeout_ms", "Max milliseconds to wait. Default: 10000.", defaultValue: 10000);

        public override ToolResult Execute(JObject args)
        {
            string selector = args.Value<string>("selector");
            string text = args.Value<string>("text");
            bool gone = args.Value<bool?>("gone") ?? false;
            bool idle = args.Value<bool?>("idle") ?? false;
            int timeout = args.Value<int?>("timeout_ms") ?? 10000;

            if (idle)
            {
                int quiet = args.Value<int?>("quiet_ms") ?? 500;
                long ms = Host.RunOnUi(() => Host.WaitForIdleAsync(quiet, timeout));
                return ms >= 0
                    ? ToolResult.Success($"Page idle after {ms} ms (loaded, no DOM changes or new requests for {quiet} ms).")
                    : ToolResult.Error("TIMEOUT", $"Page did not become idle within {timeout} ms (it may poll or animate continuously; wait for text/selector instead).");
            }

            if (string.IsNullOrWhiteSpace(selector) && string.IsNullOrWhiteSpace(text))
                return ToolResult.Error("INVALID_PARAMS", "Provide 'selector', 'text', or idle=true.");

            string what = string.IsNullOrWhiteSpace(selector) ? $"text \"{text}\""
                        : string.IsNullOrWhiteSpace(text) ? $"selector '{selector}'"
                        : $"selector '{selector}' containing \"{text}\"";

            var sw = System.Diagnostics.Stopwatch.StartNew();
            bool ok = Host.RunOnUi(() => Host.WaitForConditionAsync(selector, text, gone, timeout));
            return ok
                ? ToolResult.Success($"{what} is {(gone ? "gone" : "present")} (after {sw.ElapsedMilliseconds} ms).")
                : ToolResult.Error("TIMEOUT", $"{what} did not {(gone ? "disappear" : "appear")} within {timeout} ms.");
        }
    }
}
