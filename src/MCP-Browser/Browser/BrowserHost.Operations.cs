using Microsoft.Web.WebView2.Core;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace MCP_Browser.Browser
{
    // The page operations the MCP tools call. Every method here runs on the UI
    // thread, inside BrowserHost.RunOnUi(...), against the active tab.
    public partial class BrowserHost
    {
        // ---- Tabs (tool-facing) ----------------------------------------------

        public async Task<string> NewTabAsync(string url, int timeoutMs)
        {
            BrowserTab tab = await AddTabAsync();
            int index = _tabs.IndexOf(tab);
            SetActiveTab(index);

            if (!string.IsNullOrWhiteSpace(url))
            {
                string nav = await NavigateAsync(url, timeoutMs);
                return $"Opened tab {tab.Id} (index {index}) and activated it.\n{nav}";
            }
            return $"Opened blank tab {tab.Id} (index {index}) and activated it.";
        }

        public Task<string> SwitchTabAsync(int index)
        {
            if (index < 0 || index >= _tabs.Count)
                throw new ArgumentException($"Tab index {index} is out of range (0..{_tabs.Count - 1}).");
            SetActiveTab(index);
            return Task.FromResult($"Switched to tab index {index} (id {ActiveTab.Id}): {ActiveTab.Core?.Source}");
        }

        public Task<string> CloseTabAsync(int index)
        {
            if (_tabs.Count <= 1)
                throw new ArgumentException("Cannot close the last remaining tab.");
            if (index < 0 || index >= _tabs.Count)
                throw new ArgumentException($"Tab index {index} is out of range (0..{_tabs.Count - 1}).");

            int closedId = _tabs[index].Id;
            RemoveTab(index);
            return Task.FromResult($"Closed tab id {closedId}. Active tab is now index {_activeIndex} (id {ActiveTab.Id}).");
        }

        public Task<string> ListTabsAsync()
        {
            var arr = new JArray();
            for (int i = 0; i < _tabs.Count; i++)
            {
                var t = _tabs[i];
                arr.Add(new JObject
                {
                    ["index"] = i,
                    ["id"] = t.Id,
                    ["active"] = (i == _activeIndex),
                    ["url"] = t.Core?.Source ?? "",
                    ["title"] = t.Core?.DocumentTitle ?? ""
                });
            }
            return Task.FromResult(arr.ToString(Formatting.Indented));
        }

        // ---- Navigation ------------------------------------------------------

        private class NavOutcome
        {
            public bool Success;
            public int HttpStatus;
            public bool SameDocument;
            public CoreWebView2WebErrorStatus Error;
        }

        /// <summary>
        /// Starts a navigation and waits for THAT navigation to finish.
        ///
        /// NavigationCompleted alone is not a reliable signal: if another load was
        /// still in flight, its cancellation completes first and would be mistaken
        /// for ours; and same-document moves (fragment links, history entries made
        /// with pushState) may complete without a new document at all. So the
        /// navigation id announced by NavigationStarting is matched, cancellations
        /// of superseded loads are ignored, and a same-document SourceChanged is
        /// accepted as completion when no real navigation follows it.
        /// </summary>
        private async Task<NavOutcome> RunNavigationAsync(CoreWebView2 core, Action start, string what, int timeoutMs)
        {
            var tcs = new TaskCompletionSource<NavOutcome>();
            ulong? navId = null;

            EventHandler<CoreWebView2NavigationStartingEventArgs> onStarting = (s, e) => navId = e.NavigationId;

            EventHandler<CoreWebView2NavigationCompletedEventArgs> onCompleted = (s, e) =>
            {
                if (navId.HasValue)
                {
                    if (e.NavigationId != navId.Value) return;      // an older, superseded load
                }
                else if (!e.IsSuccess && e.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled)
                {
                    return;                                         // the load we just interrupted
                }

                int status = 0;
                try { status = e.HttpStatusCode; } catch { }
                tcs.TrySetResult(new NavOutcome { Success = e.IsSuccess, HttpStatus = status, Error = e.WebErrorStatus });
            };

            EventHandler<CoreWebView2SourceChangedEventArgs> onSourceChanged = async (s, e) =>
            {
                if (e.IsNewDocument) return;
                await Task.Delay(400);
                if (!navId.HasValue)
                    tcs.TrySetResult(new NavOutcome { Success = true, SameDocument = true });
            };

            core.NavigationStarting += onStarting;
            core.NavigationCompleted += onCompleted;
            core.SourceChanged += onSourceChanged;
            try
            {
                try
                {
                    start();
                }
                catch (Exception ex)
                {
                    throw new ArgumentException($"{what} failed: {ex.Message}");
                }

                if (await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs)) != tcs.Task)
                    throw new TimeoutException($"{what} did not complete within {timeoutMs} ms. The page may still be loading; " +
                                               "use browser_wait_for or take a screenshot to check.");
                return tcs.Task.Result;
            }
            finally
            {
                try
                {
                    core.NavigationStarting -= onStarting;
                    core.NavigationCompleted -= onCompleted;
                    core.SourceChanged -= onSourceChanged;
                }
                catch { /* the tab may be gone */ }
            }
        }

        private static string DescribeNavigation(string lead, CoreWebView2 core, NavOutcome o)
        {
            string text = $"{lead} {core.Source}\nHTTP status: {o.HttpStatus}\nSuccess: {o.Success}\nTitle: {core.DocumentTitle}";
            if (o.SameDocument)
                text += "\nNote: same-document navigation (no page load).";
            else if (!o.Success && o.Error != CoreWebView2WebErrorStatus.Unknown)
                text += "\nError: " + o.Error;
            return text;
        }

        public async Task<string> NavigateAsync(string url, int timeoutMs)
        {
            CoreWebView2 core = _core;
            NavOutcome o = await RunNavigationAsync(core, () => core.Navigate(url), $"Navigation to '{url}'", timeoutMs);
            return DescribeNavigation("Navigated to", core, o);
        }

        public async Task<string> GoBackAsync(int timeoutMs)
        {
            CoreWebView2 core = _core;
            if (!core.CanGoBack)
                throw new ArgumentException("No previous page in this tab's history.");
            NavOutcome o = await RunNavigationAsync(core, () => core.GoBack(), "back", timeoutMs);
            return DescribeNavigation("Went back. Now at", core, o);
        }

        public async Task<string> GoForwardAsync(int timeoutMs)
        {
            CoreWebView2 core = _core;
            if (!core.CanGoForward)
                throw new ArgumentException("No forward page in this tab's history.");
            NavOutcome o = await RunNavigationAsync(core, () => core.GoForward(), "forward", timeoutMs);
            return DescribeNavigation("Went forward. Now at", core, o);
        }

        public async Task<string> ReloadAsync(bool ignoreCache, int timeoutMs)
        {
            CoreWebView2 core = _core;
            if (ignoreCache)
            {
                NavOutcome hard = await RunNavigationAsync(core,
                    () => { var _ = core.CallDevToolsProtocolMethodAsync("Page.reload", "{\"ignoreCache\":true}"); },
                    "reload (cache bypassed)", timeoutMs);
                return DescribeNavigation("Reloaded (cache bypassed). Now at", core, hard);
            }
            NavOutcome o = await RunNavigationAsync(core, () => core.Reload(), "reload", timeoutMs);
            return DescribeNavigation("Reloaded. Now at", core, o);
        }

        /// <summary>
        /// Performs a full hard clear ("nuke"): wipes the on-disk HTTP cache and
        /// ALL site data (cookies, local/session storage, IndexedDB, Cache
        /// Storage, FileSystems, WebSQL) via the WebView2 profile, then drops the
        /// in-memory HTTP cache and cookies via CDP. This logs out every site and
        /// forces all resources to be re-fetched. Saved passwords, autofill,
        /// browsing history and browser settings are NOT touched.
        /// </summary>
        public async Task<string> ClearCacheAsync()
        {
            string profileResult;
            try
            {
                var profile = _core.Profile;
                if (profile != null)
                {
                    await profile.ClearBrowsingDataAsync(
                        CoreWebView2BrowsingDataKinds.DiskCache |
                        CoreWebView2BrowsingDataKinds.AllSite);
                    profileResult = "disk cache + all site data (cookies/storage/IndexedDB/cache storage) cleared";
                }
                else
                {
                    profileResult = "profile unavailable; skipped profile clear";
                }
            }
            catch (Exception ex)
            {
                profileResult = "profile clear failed: " + ex.Message;
            }

            string cdpResult;
            try
            {
                await _core.CallDevToolsProtocolMethodAsync("Network.clearBrowserCache", "{}");
                await _core.CallDevToolsProtocolMethodAsync("Network.clearBrowserCookies", "{}");
                cdpResult = "in-memory HTTP cache + cookies cleared";
            }
            catch (Exception ex)
            {
                cdpResult = "CDP clear failed: " + ex.Message;
            }

            return $"Full cache/site-data nuke: {profileResult}; {cdpResult}.";
        }

        // ---- Script ----------------------------------------------------------

        public Task<string> ExecuteScriptAsync(string js)
        {
            return _core.ExecuteScriptAsync(js);
        }

        /// <summary>Evaluates an expression via CDP, awaiting any returned Promise.</summary>
        public async Task<string> CdpEvaluateAsync(string expression, bool awaitPromise)
        {
            var p = new JObject
            {
                ["expression"] = expression,
                ["awaitPromise"] = awaitPromise,
                ["returnByValue"] = true,
                ["userGesture"] = true
            };
            return await _core.CallDevToolsProtocolMethodAsync("Runtime.evaluate", p.ToString(Formatting.None));
        }

        // ---- AI Cursor Overlay -----------------------------------------------

        /// <summary>
        /// Glides the cute in-page AI cursor to (x, y) and plays a short action
        /// animation (click / dblclick / right / type / drop) when enabled in config.
        /// Never throws — if the page is not scriptable or times out, it quietly returns.
        /// </summary>
        private async Task AnimateAiCursorAsync(CoreWebView2 core, double x, double y, string action, string label = null, int? idleMsOverride = null)
        {
            if (!Core.McpConfig.ShowAiCursor || core == null) return;
            if (double.IsNaN(x) || double.IsNaN(y) || double.IsInfinity(x) || double.IsInfinity(y)) return;

            var tab = ActiveTab;
            double? fromX = tab?.LastCursorX;
            double? fromY = tab?.LastCursorY;

            int glideMin = Core.McpConfig.AiCursorGlideMinMs;
            int glideMax = Core.McpConfig.AiCursorGlideMaxMs;
            int tapMs = Core.McpConfig.AiCursorTapMs;
            int idleMs = idleMsOverride ?? Core.McpConfig.AiCursorIdleTimeoutMs;

            try
            {
                string js = CursorOverlay.BuildAnimateJs(fromX, fromY, x, y, action, label, glideMin, glideMax, tapMs, idleMs);
                var p = new JObject
                {
                    ["expression"] = js,
                    ["awaitPromise"] = true,
                    ["returnByValue"] = true
                };
                var evalTask = core.CallDevToolsProtocolMethodAsync("Runtime.evaluate", p.ToString(Formatting.None));
                await Task.WhenAny(evalTask, Task.Delay(glideMax + tapMs + 700));
            }
            catch
            {
                // Non-scriptable page (e.g. PDF or error page) — proceed without cursor.
            }

            if (tab != null)
            {
                tab.LastCursorX = x;
                tab.LastCursorY = y;
            }
        }

        // ---- Screenshot ------------------------------------------------------

        /// <summary>
        /// PNG screenshot. A minimized window cannot render, so it is restored first
        /// — without activating it, so the user's current window keeps the focus.
        ///
        /// fullPage: the whole document, captured from the top with an explicit clip
        /// of the real content size. (captureBeyondViewport alone renders at the
        /// current scroll position: fixed / sticky elements land mid-image over the
        /// content, and the image size varies between captures.) The scroll position
        /// is restored afterwards.
        /// </summary>
        public async Task<byte[]> CaptureAsync(bool fullPage)
        {
            if (NativeMethods.RestoreIfMinimized(_form))
                await Task.Delay(400);      // let the page lay out and paint at its real size

            CoreWebView2 core = _core;
            var p = new JObject { ["format"] = "png" };
            string savedScroll = null;
            bool cursorHidden = false;
            try
            {
                if (Core.McpConfig.ShowAiCursor)
                {
                    try { await core.ExecuteScriptAsync(CursorOverlay.HideJs); cursorHidden = true; } catch { }
                }

                if (fullPage)
                {
                    // 0. app-shell pages scroll an inner container, not the document: stitch that instead
                    byte[] stitched = await CaptureInnerScrollerAsync(core);
                    if (stitched != null) return stitched;

                    // 1. from the top, so fixed elements sit where they belong (once, at the top)
                    savedScroll = await core.ExecuteScriptAsync("(function(){var s=JSON.stringify({x:window.scrollX,y:window.scrollY});window.scrollTo(0,0);return s;})()");

                    // 2. the real content size (CSS pixels)
                    string metrics = await core.CallDevToolsProtocolMethodAsync("Page.getLayoutMetrics", "{}");
                    var m = JObject.Parse(metrics);
                    var size = m["cssContentSize"] ?? m["contentSize"];
                    double w = size?["width"]?.Value<double>() ?? 0;
                    double h = size?["height"]?.Value<double>() ?? 0;

                    // 3. capture exactly that area
                    p["captureBeyondViewport"] = true;
                    if (w > 0 && h > 0)
                        p["clip"] = new JObject { ["x"] = 0, ["y"] = 0, ["width"] = Math.Ceiling(w), ["height"] = Math.Ceiling(h), ["scale"] = 1 };
                }

                string json = await core.CallDevToolsProtocolMethodAsync("Page.captureScreenshot", p.ToString(Formatting.None));
                var data = JObject.Parse(json)["data"]?.Value<string>();
                if (string.IsNullOrEmpty(data))
                    throw new InvalidOperationException("Page.captureScreenshot returned no data.");
                return Convert.FromBase64String(data);
            }
            finally
            {
                // 4. put the page back where it was (even when the capture failed)
                if (savedScroll != null)
                {
                    try
                    {
                        string js = JsonConvert.DeserializeObject<string>(savedScroll) ?? savedScroll;
                        var s = JObject.Parse(js);
                        var inv = CultureInfo.InvariantCulture;
                        double sx = s["x"]?.Value<double>() ?? 0, sy = s["y"]?.Value<double>() ?? 0;
                        await core.ExecuteScriptAsync("window.scrollTo(" + sx.ToString(inv) + "," + sy.ToString(inv) + ")");
                    }
                    catch { }
                }
                if (cursorHidden)
                {
                    try { await core.ExecuteScriptAsync(CursorOverlay.ShowJs); } catch { }
                }
            }
        }

        // ---- Scrolling / viewport --------------------------------------------

        public Task<string> ScrollByAsync(int dx, int dy)
        {
            return _core.ExecuteScriptAsync($"(function(){{window.scrollBy({dx},{dy});return JSON.stringify({{x:window.scrollX,y:window.scrollY,maxY:document.body?document.body.scrollHeight:0}});}})()");
        }

        public Task<string> ScrollToAsync(int x, int y)
        {
            return _core.ExecuteScriptAsync($"(function(){{window.scrollTo({x},{y});return JSON.stringify({{x:window.scrollX,y:window.scrollY}});}})()");
        }

        /// <summary>
        /// Sets the virtual viewport dimensions via CDP Emulation.setDeviceMetricsOverride
        /// (allowing exact resolutions even larger than the physical monitor) and sizes the
        /// host window up to the monitor working area.
        /// </summary>
        public async Task<string> SetViewportAsync(int width, int height, double deviceScaleFactor = 1.0, bool mobile = false)
        {
            _form.SetViewportSize(width, height);
            var metrics = new JObject
            {
                ["width"] = width,
                ["height"] = height,
                ["deviceScaleFactor"] = deviceScaleFactor,
                ["mobile"] = mobile,
                ["screenWidth"] = width,
                ["screenHeight"] = height
            };
            await _core.CallDevToolsProtocolMethodAsync("Emulation.setDeviceMetricsOverride", metrics.ToString(Formatting.None));
            await Task.Delay(150);          // let the layout and paint settle
            return await _core.ExecuteScriptAsync("JSON.stringify({innerWidth:window.innerWidth,innerHeight:window.innerHeight,devicePixelRatio:window.devicePixelRatio})");
        }

        public Task<double> SetZoomAsync(double scale)
        {
            _webView.ZoomFactor = scale;
            return Task.FromResult(_webView.ZoomFactor);
        }

        /// <summary>Returns JSON with the current layout viewport size, for mapping screenshot pixels back to click coordinates.</summary>
        public Task<string> GetViewportInfoAsync()
        {
            return _core.ExecuteScriptAsync(
                "JSON.stringify({innerWidth:window.innerWidth,innerHeight:window.innerHeight,devicePixelRatio:window.devicePixelRatio,scrollX:window.scrollX,scrollY:window.scrollY})");
        }

        // ---- Forms / uploads / waiting ---------------------------------------

        private static readonly Dictionary<string, string> MimeTypesByExtension =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [".png"] = "image/png",
                [".jpg"] = "image/jpeg",
                [".jpeg"] = "image/jpeg",
                [".webp"] = "image/webp",
                [".gif"] = "image/gif",
                [".svg"] = "image/svg+xml",
                [".bmp"] = "image/bmp",
                [".ico"] = "image/x-icon",
                [".pdf"] = "application/pdf",
                [".txt"] = "text/plain",
                [".json"] = "application/json",
                [".csv"] = "text/csv",
                [".html"] = "text/html",
                [".htm"] = "text/html",
                [".xml"] = "application/xml",
                [".zip"] = "application/zip",
                [".apk"] = "application/vnd.android.package-archive",
                [".aab"] = "application/octet-stream",
                [".mp4"] = "video/mp4",
                [".webm"] = "video/webm",
                [".mp3"] = "audio/mpeg",
                [".wav"] = "audio/wav"
            };

        private static string GetMimeType(string filePath)
        {
            string ext = Path.GetExtension(filePath);
            if (!string.IsNullOrEmpty(ext) && MimeTypesByExtension.TryGetValue(ext, out string mime))
                return mime;
            return "application/octet-stream";
        }

        public async Task<string> SetFileInputAsync(string selector, string filePath)
        {
            string docJson = await _core.CallDevToolsProtocolMethodAsync("DOM.getDocument", "{\"depth\":0}");
            int rootNodeId = JObject.Parse(docJson)["root"]["nodeId"].Value<int>();

            var query = new JObject { ["nodeId"] = rootNodeId, ["selector"] = selector };
            string qJson = await _core.CallDevToolsProtocolMethodAsync("DOM.querySelector", query.ToString(Formatting.None));
            int nodeId = JObject.Parse(qJson)["nodeId"].Value<int>();
            if (nodeId == 0)
                throw new ElementNotFoundException($"No element matched selector '{selector}'.");

            var setFiles = new JObject
            {
                ["files"] = new JArray { filePath },
                ["nodeId"] = nodeId
            };
            await _core.CallDevToolsProtocolMethodAsync("DOM.setFileInputFiles", setFiles.ToString(Formatting.None));
            return $"Set file input '{selector}' to: {filePath}";
        }

        /// <summary>
        /// Intercepts the native file chooser via CDP while clicking a trigger element
        /// matched by CSS selector, then assigns filePath via DOM.setFileInputFiles.
        /// </summary>
        public async Task<string> UploadFileViaTriggerSelectorAsync(string triggerSelector, string filePath, int waitEnabledMs = 1500, int timeoutMs = 5000)
        {
            if (timeoutMs < 100) timeoutMs = 100;
            JObject target = await PrepareSelectorClickAsync(triggerSelector, autoScroll: true, waitEnabledMs: waitEnabledMs, performDomClick: false);
            bool canMouseClick = target["canMouseClick"]?.Value<bool>() ?? false;
            double x = target["x"]?.Value<double>() ?? 0;
            double y = target["y"]?.Value<double>() ?? 0;
            string sel = JsonConvert.SerializeObject(triggerSelector);

            await InterceptFileChooserAndSetFileAsync(
                _core,
                async () =>
                {
                    if (canMouseClick)
                        await ClickAtAsync(x, y, "left", 1);
                    else
                        await CdpEvaluateAsync("(function(){var el=document.querySelector(" + sel + ");if(el){el.scrollIntoView({block:'center',inline:'center'});el.click();}})()", false);
                },
                $"selector '{triggerSelector}'",
                filePath,
                timeoutMs);

            return $"Uploaded '{filePath}' by intercepting file chooser from trigger selector '{triggerSelector}'.";
        }

        /// <summary>
        /// Intercepts the native file chooser via CDP while clicking a trigger element
        /// matched by visible text, then assigns filePath via DOM.setFileInputFiles.
        /// </summary>
        public async Task<string> UploadFileViaTriggerTextAsync(string text, bool exact, int index, string filePath, int waitEnabledMs = 1500, int timeoutMs = 5000)
        {
            if (timeoutMs < 100) timeoutMs = 100;
            JToken target = await ResolveTextTargetForClickAsync(text, exact, clickableOnly: true, index: index, waitEnabledMs: waitEnabledMs);
            double x = target["x"].Value<double>();
            double y = target["y"].Value<double>();

            await InterceptFileChooserAndSetFileAsync(
                _core,
                () => ClickAtAsync(x, y, "left", 1),
                $"text '{text}'",
                filePath,
                timeoutMs);

            return $"Uploaded '{filePath}' by intercepting file chooser from <{target["tag"]}> \"{target["text"]}\" (selector: {target["selector"]}).";
        }

        private async Task InterceptFileChooserAndSetFileAsync(CoreWebView2 core, Func<Task> triggerClickAsync, string triggerDesc, string filePath, int timeoutMs)
        {
            await core.CallDevToolsProtocolMethodAsync("Page.enable", "{}");
            var chooserTcs = new TaskCompletionSource<JObject>();
            var receiver = core.GetDevToolsProtocolEventReceiver("Page.fileChooserOpened");

            EventHandler<CoreWebView2DevToolsProtocolEventReceivedEventArgs> handler = (s, e) =>
            {
                try { chooserTcs.TrySetResult(JObject.Parse(e.ParameterObjectAsJson)); }
                catch (Exception ex) { chooserTcs.TrySetException(ex); }
            };

            receiver.DevToolsProtocolEventReceived += handler;
            bool interceptEnabled = false;
            try
            {
                await core.CallDevToolsProtocolMethodAsync("Page.setInterceptFileChooserDialog", "{\"enabled\":true}");
                interceptEnabled = true;

                await triggerClickAsync();

                if (await Task.WhenAny(chooserTcs.Task, Task.Delay(timeoutMs)) != chooserTcs.Task)
                    throw new TimeoutException($"Clicking trigger {triggerDesc} did not open a file chooser dialog within {timeoutMs} ms.");

                JObject ev = await chooserTcs.Task;
                int backendNodeId = ev["backendNodeId"]?.Value<int>() ?? 0;
                if (backendNodeId <= 0)
                    throw new InvalidOperationException($"File chooser opened for {triggerDesc}, but CDP did not provide a backendNodeId.");

                var setFiles = new JObject
                {
                    ["files"] = new JArray { filePath },
                    ["backendNodeId"] = backendNodeId
                };
                await core.CallDevToolsProtocolMethodAsync("DOM.setFileInputFiles", setFiles.ToString(Formatting.None));
            }
            finally
            {
                try { receiver.DevToolsProtocolEventReceived -= handler; } catch { }
                if (interceptEnabled)
                {
                    try { await core.CallDevToolsProtocolMethodAsync("Page.setInterceptFileChooserDialog", "{\"enabled\":false}"); }
                    catch { }
                }
            }
        }

        /// <summary>
        /// Dispatches synthetic dragenter, dragover, and drop DragEvents with a
        /// DataTransfer File built from the local file onto a dropzone element.
        /// </summary>
        public async Task<string> DropFileOnElementAsync(string dropSelector, string filePath)
        {
            var info = new FileInfo(filePath);
            if (info.Length > 100L * 1024 * 1024)
                throw new ArgumentException("File exceeds 100 MB limit for synthetic DataTransfer drag-and-drop; use 'selector', 'trigger_selector', or 'trigger_text' instead.");

            byte[] bytes = File.ReadAllBytes(filePath);
            string base64 = Convert.ToBase64String(bytes);
            string fileName = Path.GetFileName(filePath);
            string mimeType = GetMimeType(filePath);
            long lastModifiedMs = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds();

            string sel = JsonConvert.SerializeObject(dropSelector);
            string b64Js = JsonConvert.SerializeObject(base64);
            string nameJs = JsonConvert.SerializeObject(fileName);
            string mimeJs = JsonConvert.SerializeObject(mimeType);

            string js =
                "(function(){" +
                "var el=document.querySelector(" + sel + ");" +
                "if(!el)return 'NOTFOUND';" +
                "el.scrollIntoView({block:'center',inline:'center'});" +
                "var bin=atob(" + b64Js + ");" +
                "var len=bin.length;" +
                "var arr=new Uint8Array(len);" +
                "for(var i=0;i<len;i++)arr[i]=bin.charCodeAt(i);" +
                "var file=new File([arr]," + nameJs + ",{type:" + mimeJs + ",lastModified:" + lastModifiedMs.ToString(CultureInfo.InvariantCulture) + "});" +
                "var dt=new DataTransfer();" +
                "dt.items.add(file);" +
                "var r=el.getBoundingClientRect();" +
                "var cx=Math.round(r.left+r.width/2);" +
                "var cy=Math.round(r.top+r.height/2);" +
                "var types=['dragenter','dragover','drop'];" +
                "for(var k=0;k<types.length;k++){" +
                "var ev=new DragEvent(types[k],{bubbles:true,cancelable:true,dataTransfer:dt,clientX:cx,clientY:cy});" +
                "el.dispatchEvent(ev);" +
                "}" +
                "return 'OK';" +
                "})()";

            string res = await _core.ExecuteScriptAsync(js);
            if (res == "\"NOTFOUND\"")
                throw new ElementNotFoundException($"No element matched drop_selector '{dropSelector}'.");
            if (res != "\"OK\"")
                throw new InvalidOperationException($"Drop failed on '{dropSelector}': {res}");

            return $"Dropped '{fileName}' ({mimeType}, {bytes.Length} bytes) onto '{dropSelector}'.";
        }

        public async Task<bool> WaitForSelectorAsync(string selector, int timeoutMs)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string js = "(function(){return document.querySelector(" + JsonConvert.SerializeObject(selector) + ")?true:false;})()";
            do
            {
                // _core is re-read each round: the page may open the element in a new tab.
                string r = await _core.ExecuteScriptAsync(js);
                if (r == "true")
                    return true;
                await Task.Delay(150);
            }
            while (sw.ElapsedMilliseconds < timeoutMs);
            return false;
        }

        // ---- Targeting by visible text / label --------------------------------

        /// <summary>Finds form fields by their visible label. Returns a JSON array of candidates.</summary>
        public async Task<string> FindFieldByLabelAsync(string label, bool exact)
        {
            string raw = await _core.ExecuteScriptAsync(PageScripts.BuildFindFieldJs(label, exact));
            return PageScripts.DecodeJsString(raw);
        }

        /// <summary>
        /// Resolves a label to exactly one field selector. A unique best-ranked match wins
        /// outright (an explicit &lt;label for&gt; beats a loose name substring); anything
        /// genuinely ambiguous raises with the candidate list rather than guessing.
        /// </summary>
        public async Task<string> ResolveFieldSelectorAsync(string label, bool exact, int index)
        {
            string listJson = await FindFieldByLabelAsync(label, exact);
            JArray hits;
            try { hits = JArray.Parse(listJson); }
            catch { throw new InvalidOperationException("Field search failed: " + listJson); }

            if (hits.Count == 0)
                throw new ArgumentException($"No visible form field matched label '{label}'. Use browser_get_inputs to list the fields on this page.");

            if (index >= 0)
            {
                if (index >= hits.Count)
                    throw new ArgumentException($"index {index} is out of range; {hits.Count} field(s) matched '{label}'.");
                return hits[index]["selector"].Value<string>();
            }

            int bestRank = hits[0]["rank"].Value<int>();
            var best = hits.Where(h => h["rank"].Value<int>() == bestRank).ToList();

            if (best.Count > 1)
            {
                var summary = string.Join("\n", hits.Select(h =>
                    $"  index {h["index"]}: <{h["tag"]} type={h["type"]}> label \"{h["label"]}\" (matched by {h["matched_by"]})  selector: {h["selector"]}"));
                throw new ArgumentException(
                    $"{hits.Count} fields matched label '{label}' and {best.Count} are equally good. Re-call with 'index' (or exact=true):\n{summary}");
            }

            return best[0]["selector"].Value<string>();
        }

        /// <summary>Finds elements by visible text. Returns a JSON array of candidates.</summary>
        public async Task<string> FindByTextAsync(string text, bool exact, bool clickableOnly)
        {
            string js = PageScripts.BuildFindByTextJs(text, exact, clickableOnly, false, -1);
            string raw = await _core.ExecuteScriptAsync(js);
            return PageScripts.DecodeJsString(raw);
        }

        /// <summary>
        /// Clicks an element matched by CSS selector, waiting up to waitEnabledMs if
        /// the element is currently disabled (disabled or aria-disabled="true").
        /// </summary>
        public async Task<string> ClickBySelectorAsync(string selector, bool autoScroll = true, int waitEnabledMs = 1500)
        {
            JObject st;
            if (Core.McpConfig.ShowAiCursor)
            {
                st = await PrepareSelectorClickAsync(selector, autoScroll, waitEnabledMs, performDomClick: false);
                bool onScreen = st["onScreen"]?.Value<bool>() ?? false;
                if (onScreen)
                {
                    double x = st["x"]?.Value<double>() ?? 0;
                    double y = st["y"]?.Value<double>() ?? 0;
                    await AnimateAiCursorAsync(_core, x, y, "click", "click");
                }
                string sel = JsonConvert.SerializeObject(selector);
                await _core.ExecuteScriptAsync("(function(){var el=document.querySelector(" + sel + ");if(el)el.click();})()");
            }
            else
            {
                st = await PrepareSelectorClickAsync(selector, autoScroll, waitEnabledMs, performDomClick: true);
            }

            string msg = $"Clicked element '{selector}'.";
            if (st["covered"]?.Value<bool>() ?? false)
            {
                string by = st["covering"]?.Value<string>();
                msg += " Warning: the element is not visible to the user (clipped, off-screen or covered" +
                       (string.IsNullOrEmpty(by) ? "" : " by <" + by + ">") +
                       "), so the click went to a hidden element and may have had no effect - prefer browser_find_text / browser_click_text, which rank visible matches first.";
            }
            return msg;
        }

        private async Task<JObject> PrepareSelectorClickAsync(string selector, bool autoScroll, int waitEnabledMs, bool performDomClick)
        {
            if (waitEnabledMs < 0) waitEnabledMs = 0;
            string sel = JsonConvert.SerializeObject(selector);
            string scrollJs = autoScroll ? "el.scrollIntoView({block:'center',inline:'center'});" : "";

            string js =
                "(function(){" +
                PageScripts.DisabledHelperJs + AgentScripts.RefHelperJs +
                "var all;try{all=document.querySelectorAll(" + sel + ");}catch(x){return JSON.stringify({status:'BADSEL',msg:String(x)});}" +
                "if(all.length>1){var vis=Array.prototype.filter.call(all,function(e){var r=e.getBoundingClientRect();return r.width>0&&r.height>0;});" +
                "if(vis.length!==1)return JSON.stringify({status:'MULTIPLE',count:all.length,samples:(vis.length?vis:Array.prototype.slice.call(all)).slice(0,6).map(function(e){" +
                "return {ref:mcpRef(e),tag:e.tagName.toLowerCase(),text:(e.innerText||e.getAttribute('aria-label')||'').replace(/\\s+/g,' ').trim().slice(0,60)};})});}" +
                "var el=all.length>1?Array.prototype.filter.call(all,function(e){var r=e.getBoundingClientRect();return r.width>0&&r.height>0;})[0]:all[0];" +
                "if(!el)return JSON.stringify({status:'NOTFOUND'});" +
                "if(isDisabled(el))return JSON.stringify({status:'DISABLED'});" +
                scrollJs +
                (performDomClick
                    ? "var r0=el.getBoundingClientRect(),hx=r0.left+r0.width/2,hy=r0.top+r0.height/2;" +
                      "var onScreen=r0.width>0&&r0.height>0&&hx>=0&&hy>=0&&hx<innerWidth&&hy<innerHeight;" +
                      "var t0=onScreen?document.elementFromPoint(hx,hy):null;" +
                      "var covered=!onScreen||!(t0&&(el===t0||el.contains(t0)||t0.contains(el)));" +
                      "el.click();return JSON.stringify({status:'OK',covered:covered,covering:covered&&t0?(t0.tagName.toLowerCase()+' \"'+(t0.innerText||'').replace(/\\s+/g,' ').trim().slice(0,40)+'\"'):''});"
                    : "var r=el.getBoundingClientRect();" +
                      "var cx=Math.round(r.left+r.width/2),cy=Math.round(r.top+r.height/2);" +
                      "var onScreen=r.width>0&&r.height>0&&cx>=0&&cy>=0&&cx<innerWidth&&cy<innerHeight;" +
                      "var topEl=onScreen?document.elementFromPoint(cx,cy):null;" +
                      "var canMouse=!!(topEl&&(el===topEl||el.contains(topEl)||topEl.contains(el)));" +
                      "var covered=!onScreen||!canMouse;" +
                      "return JSON.stringify({status:'READY',canMouseClick:canMouse,onScreen:onScreen,covered:covered,covering:covered&&topEl?(topEl.tagName.toLowerCase()+' \"'+(topEl.innerText||'').replace(/\\s+/g,' ').trim().slice(0,40)+'\"'):'',x:cx,y:cy});") +
                "})()";

            var sw = Stopwatch.StartNew();
            bool everFound = false;

            while (true)
            {
                string raw = await _core.ExecuteScriptAsync(js);
                string decoded = PageScripts.DecodeJsString(raw);
                JObject state;
                try { state = JObject.Parse(decoded); }
                catch { throw new InvalidOperationException($"Unexpected click script result for '{selector}': {raw}"); }

                string status = state["status"]?.Value<string>();
                if (status == "OK" || status == "READY")
                    return state;

                if (status == "BADSEL")
                    throw new ArgumentException($"Invalid CSS selector '{selector}': {state["msg"]}");

                if (status == "MULTIPLE")
                {
                    var samples = state["samples"] as JArray ?? new JArray();
                    string list = string.Join("\n", samples.Select(s => $"  {s["ref"]}: <{s["tag"]}> \"{s["text"]}\""));
                    throw new AmbiguousElementException(
                        $"Selector '{selector}' matched {state["count"]} elements, so clicking it would be a guess. " +
                        $"Use a more specific selector, or pass one of these refs as 'ref':\n{list}");
                }

                if (status == "NOTFOUND")
                {
                    if (!everFound || sw.ElapsedMilliseconds >= waitEnabledMs)
                        throw new ElementNotFoundException($"No element matched selector '{selector}'.");
                }
                else if (status == "DISABLED")
                {
                    everFound = true;
                    long elapsed = sw.ElapsedMilliseconds;
                    if (elapsed >= waitEnabledMs)
                        throw new ElementDisabledException(
                            waitEnabledMs > 0
                                ? $"Element '{selector}' is disabled (still disabled after waiting {waitEnabledMs} ms)."
                                : $"Element '{selector}' is disabled.");
                }
                else
                {
                    throw new InvalidOperationException($"Unexpected click status '{status}' for '{selector}'.");
                }

                long rem = waitEnabledMs - sw.ElapsedMilliseconds;
                if (rem <= 0)
                    continue;
                await Task.Delay((int)Math.Min(100, rem));
            }
        }

        private async Task<JToken> ResolveTextTargetForClickAsync(string text, bool exact, bool clickableOnly, int index, int waitEnabledMs)
        {
            if (waitEnabledMs < 0) waitEnabledMs = 0;

            string listJson = await FindByTextAsync(text, exact, clickableOnly);
            JArray hits;
            try { hits = JArray.Parse(listJson); }
            catch { throw new InvalidOperationException("Element search failed: " + listJson); }

            if (hits.Count == 0)
                throw new ArgumentException($"No visible element matched text '{text}'" + (clickableOnly ? " (searching clickable elements only; set clickable_only=false to widen)." : "."));

            if (hits.Count > 1 && index < 0)
            {
                var summary = string.Join("\n", hits.Select(h =>
                    $"  index {h["index"]}: <{h["tag"]}> \"{h["text"]}\"  selector: {h["selector"]}"));
                throw new ArgumentException(
                    $"{hits.Count} elements matched text '{text}'. Re-call with 'index' to choose one (or use exact=true):\n{summary}");
            }

            int pick = index < 0 ? 0 : index;
            if (pick >= hits.Count)
                throw new ArgumentException($"index {pick} is out of range; {hits.Count} element(s) matched '{text}'.");

            var sw = Stopwatch.StartNew();
            JToken candidate = hits[pick];

            while (candidate["disabled"]?.Value<bool>() ?? false)
            {
                long elapsed = sw.ElapsedMilliseconds;
                if (elapsed >= waitEnabledMs)
                {
                    string desc = $"<{candidate["tag"]}> \"{candidate["text"]}\" (selector: {candidate["selector"]})";
                    throw new ElementDisabledException(
                        waitEnabledMs > 0
                            ? $"Element {desc} is disabled (still disabled after waiting {waitEnabledMs} ms)."
                            : $"Element {desc} is disabled.");
                }

                await Task.Delay((int)Math.Min(100, waitEnabledMs - elapsed));

                string pollRaw = await _core.ExecuteScriptAsync(PageScripts.BuildFindByTextJs(text, exact, clickableOnly, false, pick));
                JArray pollArr = JArray.Parse(PageScripts.DecodeJsString(pollRaw));
                if (pick < pollArr.Count)
                {
                    candidate = pollArr[pick];
                }
                else if (sw.ElapsedMilliseconds >= waitEnabledMs)
                {
                    throw new InvalidOperationException("The matched element disappeared before it could be clicked.");
                }
            }

            // Scroll the chosen element into view, then re-read its coordinates and disabled state.
            string scrollJs = PageScripts.BuildFindByTextJs(text, exact, clickableOnly, true, pick);
            string afterRaw = await _core.ExecuteScriptAsync(scrollJs);
            var after = JArray.Parse(PageScripts.DecodeJsString(afterRaw));
            if (pick >= after.Count)
                throw new InvalidOperationException("The matched element disappeared before it could be clicked.");

            var target = after[pick];
            if (target["disabled"]?.Value<bool>() ?? false)
            {
                string desc = $"<{target["tag"]}> \"{target["text"]}\" (selector: {target["selector"]})";
                throw new ElementDisabledException($"Element {desc} became disabled before it could be clicked.");
            }

            return target;
        }

        /// <summary>
        /// Clicks the element whose visible text matches. Ambiguity is an error rather
        /// than a guess: if several elements match and no index is given, the candidate
        /// list is returned so the caller can disambiguate in one follow-up call.
        /// Waits up to waitEnabledMs if the matched element is disabled before failing.
        /// </summary>
        public async Task<string> ClickByTextAsync(string text, bool exact, bool clickableOnly, int index, string button, int clickCount, int waitEnabledMs = 1500)
        {
            var target = await ResolveTextTargetForClickAsync(text, exact, clickableOnly, index, waitEnabledMs);
            double x = target["x"].Value<double>();
            double y = target["y"].Value<double>();

            await ClickAtAsync(x, y, button, clickCount);
            return $"Clicked <{target["tag"]}> \"{target["text"]}\" at ({x}, {y}). Selector: {target["selector"]}";
        }

        /// <summary>
        /// Dispatches a real (virtual) mouse click at viewport CSS-pixel
        /// coordinates via the DevTools Input domain — equivalent to a user
        /// clicking that spot, independent of any DOM selector.
        /// </summary>
        public async Task<string> ClickAtAsync(double x, double y, string button, int clickCount)
        {
            if (string.IsNullOrEmpty(button)) button = "left";
            int buttonsMask;
            switch (button)
            {
                case "right": buttonsMask = 2; break;
                case "middle": buttonsMask = 4; break;
                default: button = "left"; buttonsMask = 1; break;
            }
            if (clickCount < 1) clickCount = 1;

            // One target for the whole gesture, even if the press opens a new tab.
            CoreWebView2 core = _core;

            string cursorAction = clickCount >= 2 ? "dblclick" : (button == "right" ? "right" : "click");
            string cursorLabel = clickCount >= 2 ? "2x click" : (button == "right" ? "right click" : "click");
            await AnimateAiCursorAsync(core, x, y, cursorAction, cursorLabel);

            var moved = new JObject { ["type"] = "mouseMoved", ["x"] = x, ["y"] = y };
            await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", moved.ToString(Formatting.None));

            var pressed = new JObject
            {
                ["type"] = "mousePressed",
                ["x"] = x,
                ["y"] = y,
                ["button"] = button,
                ["buttons"] = buttonsMask,
                ["clickCount"] = clickCount
            };
            await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", pressed.ToString(Formatting.None));

            var released = new JObject
            {
                ["type"] = "mouseReleased",
                ["x"] = x,
                ["y"] = y,
                ["button"] = button,
                ["buttons"] = 0,
                ["clickCount"] = clickCount
            };
            await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", released.ToString(Formatting.None));

            return $"Dispatched {button} click x{clickCount} at viewport ({x}, {y}).";
        }

        /// <summary>
        /// Focuses an element matched by CSS selector, optionally clears it, and inserts text
        /// via CDP Input.insertText so React, Angular/Material, Vue, and contenteditable fields
        /// all receive genuine Blink editing events and update their internal state.
        /// </summary>
        public async Task<string> TypeIntoAsync(string selector, string text, bool clear)
        {
            string sel = JsonConvert.SerializeObject(selector);
            string prepJs =
                "(function(){var el=document.querySelector(" + sel + ");if(!el)return JSON.stringify({status:'NOTFOUND'});" +
                "el.scrollIntoView({block:'center',inline:'center'});el.focus();" +
                "if(" + (clear ? "true" : "false") + "){" +
                "if(el.isContentEditable){var r=document.createRange();r.selectNodeContents(el);var s=window.getSelection();s.removeAllRanges();s.addRange(r);}" +
                "else if(typeof el.select==='function'){el.select();}" +
                "}else{" +
                "if(el.isContentEditable){var r=document.createRange();r.selectNodeContents(el);r.collapse(false);var s=window.getSelection();s.removeAllRanges();s.addRange(r);}" +
                "else if(typeof el.setSelectionRange==='function'&&el.value){var n=el.value.length;try{el.setSelectionRange(n,n);}catch(e){}}" +
                "}" +
                "var rc=el.getBoundingClientRect();" +
                "return JSON.stringify({status:'OK',x:Math.round(rc.left+rc.width/2),y:Math.round(rc.top+rc.height/2),onScreen:rc.width>0&&rc.height>0});})()";

            CoreWebView2 core = _core;
            string raw = await core.ExecuteScriptAsync(prepJs);
            JObject prep;
            try { prep = JObject.Parse(PageScripts.DecodeJsString(raw)); }
            catch { throw new ArgumentException($"No element matched selector '{selector}'."); }
            if (prep["status"]?.Value<string>() != "OK")
                throw new ArgumentException($"No element matched selector '{selector}'.");

            if (prep["onScreen"]?.Value<bool>() ?? false)
            {
                double x = prep["x"]?.Value<double>() ?? 0;
                double y = prep["y"]?.Value<double>() ?? 0;
                int typingMs = (string.IsNullOrEmpty(text) || text.Length > 150) ? 0 : text.Length * Core.McpConfig.AiCursorTypeDelayMs;
                int idleMs = Math.Max(Core.McpConfig.AiCursorIdleTimeoutMs, typingMs + Core.McpConfig.AiCursorIdleTimeoutMs);
                await AnimateAiCursorAsync(core, x, y, "type", "type", idleMs);
            }

            if (clear)
            {
                var bsDown = new JObject { ["type"] = "keyDown", ["key"] = "Backspace", ["code"] = "Backspace", ["windowsVirtualKeyCode"] = 8, ["nativeVirtualKeyCode"] = 8 };
                var bsUp = new JObject { ["type"] = "keyUp", ["key"] = "Backspace", ["code"] = "Backspace", ["windowsVirtualKeyCode"] = 8, ["nativeVirtualKeyCode"] = 8 };
                await core.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", bsDown.ToString(Formatting.None));
                await core.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", bsUp.ToString(Formatting.None));
            }

            if (!string.IsNullOrEmpty(text))
            {
                int typeDelayMs = Core.McpConfig.AiCursorTypeDelayMs;
                if (Core.McpConfig.ShowAiCursor && typeDelayMs > 0 && text.Length <= 150)
                {
                    var enumerator = StringInfo.GetTextElementEnumerator(text);
                    bool first = true;
                    while (enumerator.MoveNext())
                    {
                        if (!first)
                            await Task.Delay(typeDelayMs);
                        first = false;
                        string ch = enumerator.GetTextElement();
                        var ins = new JObject { ["text"] = ch };
                        await core.CallDevToolsProtocolMethodAsync("Input.insertText", ins.ToString(Formatting.None));
                    }
                }
                else
                {
                    var ins = new JObject { ["text"] = text };
                    await core.CallDevToolsProtocolMethodAsync("Input.insertText", ins.ToString(Formatting.None));
                }
            }

            string changeJs = "(function(){var el=document.querySelector(" + sel + ");if(el)el.dispatchEvent(new Event('change',{bubbles:true}));})()";
            await core.ExecuteScriptAsync(changeJs);

            return $"Typed into '{selector}'.";
        }
    }
}
