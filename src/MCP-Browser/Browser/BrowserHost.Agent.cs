using Microsoft.Web.WebView2.Core;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;

namespace MCP_Browser.Browser
{
    // Agent-ergonomics operations: post-action change reports, smart waits,
    // main-content text and dialog-aware control listings.
    public partial class BrowserHost
    {
        /// <summary>
        /// Runs an action and reports what it changed on the page: URL/title, viewport,
        /// newly shown dialogs (title + buttons), toast/snackbar/alert text and validation
        /// errors. Waits for the page to settle (no DOM mutations for quietMs, capped at
        /// maxSettleMs) before reading, so a "Saved" toast that appears ~300 ms after the
        /// click is still caught.
        /// </summary>
        public async Task<string> ObserveAsync(Func<Task<string>> action, int maxSettleMs = 2500, int quietMs = 450)
        {
            CoreWebView2 core = _core;
            bool started = false;
            try { await core.ExecuteScriptAsync(AgentScripts.ObserverStartJs); started = true; }
            catch { /* page not scriptable (e.g. about:blank during load) - still run the action */ }

            string result = await action();
            if (maxSettleMs <= 0) return result;

            var sw = Stopwatch.StartNew();
            await Task.Delay(Math.Min(150, maxSettleMs));
            int lastRes = -1;
            while (sw.ElapsedMilliseconds < maxSettleMs)
            {
                try
                {
                    var q = JObject.Parse(PageScripts.DecodeJsString(await _core.ExecuteScriptAsync(AgentScripts.ObserverQuietJs)));
                    bool gone = q["gone"]?.Value<bool>() ?? false;
                    string rs = q["rs"]?.Value<string>() ?? "";
                    int res = q["r"]?.Value<int>() ?? 0;
                    long quiet = q["q"]?.Value<long>() ?? 0;
                    if (gone && rs == "complete") break;                       // a new document loaded
                    if (!gone && quiet >= quietMs && res == lastRes) break;   // DOM and network both quiet
                    lastRes = res;
                }
                catch { /* mid-navigation; keep waiting */ }
                await Task.Delay(120);
            }

            string summary;
            try
            {
                var rep = JObject.Parse(PageScripts.DecodeJsString(await _core.ExecuteScriptAsync(AgentScripts.ObserverReportJs)));
                summary = FormatChangeReport(rep, started, _core != core);
            }
            catch (Exception ex)
            {
                summary = "Changes: (could not read page state: " + ex.Message + ")";
            }
            return result + "\n" + summary;
        }

        private static string FormatChangeReport(JObject r, bool observerStarted, bool tabSwitched)
        {
            var lines = new List<string>();
            bool newDoc = r["new_document"]?.Value<bool>() ?? false;

            if (tabSwitched) lines.Add($"A new tab became active: {r["url"]}");
            if (newDoc && observerStarted) lines.Add($"Page navigated: {r["url"]} (title: \"{r["title"]}\")");
            else if (r["url_changed"]?.Value<bool>() ?? false) lines.Add($"URL changed: {r["url"]}");
            if (!newDoc && (r["title_changed"]?.Value<bool>() ?? false)) lines.Add($"Title changed: \"{r["title"]}\"");

            foreach (var d in (r["dialogs"] as JArray) ?? new JArray())
            {
                var btns = ((d["buttons"] as JArray) ?? new JArray()).Select(b => (string)b).ToList();
                string title = string.IsNullOrEmpty((string)d["title"]) ? "untitled" : (string)d["title"];
                lines.Add($"Dialog shown ({d["ref"]}): \"{title}\"" +
                          (btns.Count > 0 ? " - buttons: [" + string.Join("] [", btns) + "]" : "") +
                          $"\n    text: {d["text"]}");
            }
            foreach (var n in (r["notices"] as JArray) ?? new JArray())
                lines.Add($"{Capitalize((string)n["kind"])}: \"{n["text"]}\"");
            foreach (var e in (r["errors"] as JArray) ?? new JArray())
                lines.Add($"Validation error: \"{e}\"");
            if (r["viewport_changed"]?.Value<bool>() ?? false)
                lines.Add($"Viewport changed to {r["w"]}x{r["h"]}.");

            if (lines.Count == 0)
            {
                int dom = r["dom_changes"]?.Value<int>() ?? 0;
                return dom > 0
                    ? $"Changes: no navigation, dialog or notice detected ({dom} DOM updates)."
                    : "Changes: none detected - the action may have had no effect.";
            }
            return "Changes:\n  " + string.Join("\n  ", lines);
        }

        private static string Capitalize(string s) =>
            string.IsNullOrEmpty(s) ? "Notice" : char.ToUpperInvariant(s[0]) + s.Substring(1);

        // ---- Waits -------------------------------------------------------------

        /// <summary>
        /// Waits for a selector and/or text to appear (or, with gone=true, to disappear).
        /// Returns true when the condition was met within the timeout.
        /// </summary>
        public async Task<bool> WaitForConditionAsync(string selector, string text, bool gone, int timeoutMs)
        {
            string js = AgentScripts.BuildPresenceJs(selector, text);
            var sw = Stopwatch.StartNew();
            do
            {
                string r = "";
                try { r = PageScripts.DecodeJsString(await _core.ExecuteScriptAsync(js)); } catch { }
                if (r == "1" && !gone) return true;
                if (r == "0" && gone) return true;
                await Task.Delay(150);
            }
            while (sw.ElapsedMilliseconds < timeoutMs);
            return false;
        }

        /// <summary>
        /// Waits until the document is loaded, the DOM has not mutated for quietMs, and no
        /// new network resources have started in that window. Returns elapsed ms, or -1 on timeout.
        /// </summary>
        public async Task<long> WaitForIdleAsync(int quietMs, int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            int lastRes = -1;
            long stableSince = -1;
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                try
                {
                    var p = JObject.Parse(PageScripts.DecodeJsString(await _core.ExecuteScriptAsync(AgentScripts.IdleProbeJs)));
                    int res = p["r"]?.Value<int>() ?? 0;
                    int pending = p["p"]?.Value<int>() ?? 0;
                    long q = p["q"]?.Value<long>() ?? 0;
                    bool loaded = (p["rs"]?.Value<string>() ?? "") == "complete";

                    if (loaded && pending == 0 && res == lastRes && q >= quietMs)
                    {
                        if (stableSince < 0) stableSince = sw.ElapsedMilliseconds;
                        if (sw.ElapsedMilliseconds - stableSince >= 0) return sw.ElapsedMilliseconds;
                    }
                    else stableSince = -1;
                    lastRes = res;
                }
                catch { stableSince = -1; }
                await Task.Delay(120);
            }
            return -1;
        }

        // ---- Reading -------------------------------------------------------------

        public async Task<string> GetMainTextAsync()
        {
            return PageScripts.DecodeJsString(await _core.ExecuteScriptAsync(AgentScripts.MainTextJs));
        }

        public async Task<string> GetInputsAsync(string container, bool includeHidden)
        {
            return PageScripts.DecodeJsString(await _core.ExecuteScriptAsync(AgentScripts.BuildInputsJs(container, includeHidden)));
        }

        /// <summary>Current viewport as "WxH", for appending to results.</summary>
        public async Task<string> GetViewportSizeAsync()
        {
            try
            {
                var v = JObject.Parse(PageScripts.DecodeJsString(
                    await _core.ExecuteScriptAsync("JSON.stringify({w:innerWidth,h:innerHeight})")));
                return $"{v["w"]}x{v["h"]}";
            }
            catch { return "unknown"; }
        }
    }
}
