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
                lines.Add($"New field error: \"{e}\"");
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

        // ---- Full-page capture of app-shell pages ---------------------------------

        private const string FindInnerScrollerJs =
            "(function(){var de=document.scrollingElement||document.documentElement;if(de.scrollHeight>innerHeight+4)return '';" +
            "var best=null,area=0;document.querySelectorAll('body *').forEach(function(e){if(e.clientHeight<100||e.scrollHeight<=e.clientHeight+40)return;" +
            "var oy=getComputedStyle(e).overflowY;if(oy!=='auto'&&oy!=='scroll'&&oy!=='overlay')return;var r=e.getBoundingClientRect();" +
            "if(r.width<=0||r.height<=0)return;var a=r.width*r.height;if(a>area){area=a;best=e;}});if(!best)return '';" +
            "document.querySelectorAll('[data-mcp-scroller]').forEach(function(x){x.removeAttribute('data-mcp-scroller');});best.setAttribute('data-mcp-scroller','1');" +
            "var r=best.getBoundingClientRect();return JSON.stringify({x:r.left+best.clientLeft,y:r.top+best.clientTop,w:best.clientWidth,h:best.clientHeight," +
            "sh:best.scrollHeight,st:best.scrollTop,dpr:devicePixelRatio||1,vw:innerWidth,vh:innerHeight});})()";

        /// <summary>
        /// Many web apps (Play Console, Gmail, admin dashboards) keep the document at viewport height and
        /// scroll an inner container instead, so a document-sized capture shows only one screen. This
        /// finds the largest scrolling container, scrolls it frame by frame and stitches the frames into
        /// one tall image (chrome above/below the container is kept once). Returns null when the document
        /// itself scrolls or no inner scroller exists, so the caller can use the normal capture.
        /// </summary>
        internal async Task<byte[]> CaptureInnerScrollerAsync(CoreWebView2 core, int maxImageHeightPx = 20000)
        {
            JObject m;
            try
            {
                string raw = PageScripts.DecodeJsString(await core.ExecuteScriptAsync(FindInnerScrollerJs));
                if (string.IsNullOrEmpty(raw)) return null;
                m = JObject.Parse(raw);
            }
            catch { return null; }

            double dpr = m["dpr"].Value<double>();
            double x = m["x"].Value<double>(), y = m["y"].Value<double>(), w = m["w"].Value<double>(), h = m["h"].Value<double>();
            double sh = m["sh"].Value<double>(), st0 = m["st"].Value<double>();
            double vw = m["vw"].Value<double>(), vh = m["vh"].Value<double>();
            double extra = Math.Max(0, sh - h);
            if ((vh + extra) * dpr > maxImageHeightPx) extra = maxImageHeightPx / dpr - vh;   // cap very long pages

            const string setTop = "(function(t){var e=document.querySelector('[data-mcp-scroller]');if(!e)return -1;e.scrollTop=t;return e.scrollTop;})";
            async Task<double> ScrollTo(double t)
            {
                string r = await core.ExecuteScriptAsync(setTop + "(" + t.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")");
                await Task.Delay(250);   // lazy content / repaint
                double.TryParse(r, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v);
                return v;
            }
            async Task<System.Drawing.Bitmap> Shot()
            {
                string json = await core.CallDevToolsProtocolMethodAsync("Page.captureScreenshot", "{\"format\":\"png\"}");
                var bytes = Convert.FromBase64String(JObject.Parse(json)["data"].Value<string>());
                return new System.Drawing.Bitmap(new System.IO.MemoryStream(bytes));
            }

            var frames = new List<KeyValuePair<double, System.Drawing.Bitmap>>();
            try
            {
                double pos = 0;
                for (int i = 0; i < 60; i++)
                {
                    double actual = await ScrollTo(pos);
                    if (actual < 0) break;
                    if (frames.Count > 0 && actual <= frames[frames.Count - 1].Key) break;   // no progress
                    frames.Add(new KeyValuePair<double, System.Drawing.Bitmap>(actual, await Shot()));
                    if (actual + h >= h + extra - 1) break;      // reached the (possibly capped) end
                    pos = actual + h;
                }
                if (frames.Count == 0) return null;

                int W = (int)Math.Round(vw * dpr), H = (int)Math.Round((vh + extra) * dpr);
                int sx = (int)Math.Round(x * dpr), sy = (int)Math.Round(y * dpr), sw = (int)Math.Round(w * dpr), shh = (int)Math.Round(h * dpr);
                int bottom = sy + shh, ex = (int)Math.Round(extra * dpr);
                using (var canvas = new System.Drawing.Bitmap(W, H))
                using (var g = System.Drawing.Graphics.FromImage(canvas))
                {
                    g.Clear(System.Drawing.Color.White);
                    var f0 = frames[0].Value;
                    var unit = System.Drawing.GraphicsUnit.Pixel;
                    // everything above the bottom of the scroller, as first seen
                    g.DrawImage(f0, new System.Drawing.Rectangle(0, 0, f0.Width, Math.Min(bottom, f0.Height)),
                                new System.Drawing.Rectangle(0, 0, f0.Width, Math.Min(bottom, f0.Height)), unit);
                    // each scrolled frame's container area at its document offset
                    foreach (var fr in frames)
                    {
                        int dy = sy + (int)Math.Round(fr.Key * dpr);
                        int hh = Math.Min(shh, H - dy);
                        if (hh <= 0) continue;
                        g.DrawImage(fr.Value, new System.Drawing.Rectangle(sx, dy, sw, hh), new System.Drawing.Rectangle(sx, sy, sw, hh), unit);
                    }
                    // chrome below the scroller (e.g. a sticky bottom bar), once, at the end
                    if (bottom < f0.Height)
                        g.DrawImage(f0, new System.Drawing.Rectangle(0, bottom + ex, f0.Width, f0.Height - bottom),
                                    new System.Drawing.Rectangle(0, bottom, f0.Width, f0.Height - bottom), unit);
                    using (var ms = new System.IO.MemoryStream())
                    {
                        canvas.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                        return ms.ToArray();
                    }
                }
            }
            finally
            {
                foreach (var fr in frames) fr.Value.Dispose();
                try { await ScrollTo(st0); } catch { }
            }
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
