using MCP_Browser.Browser;
using MCP_Browser.Core;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MCP_Browser.Tools
{
    public class ExecuteJsTool : BrowserTool
    {
        public ExecuteJsTool(BrowserHost host) : base(host) { }

        public override string Name => "browser_execute_js";
        public override string Description =>
            "Execute (inject) a custom JavaScript snippet in the current page and return its result as JSON. " +
            "The script runs in the page's context. To return a value, make it the last expression " +
            "(e.g. wrap in '(function(){ ...; return X; })()'). For asynchronous work that returns a Promise, " +
            "use browser_http_request or set await_promise=true.";

        public override ToolParamList Params => new ToolParamList()
            .String("script", "JavaScript source to run in the page.", required: true)
            .Bool("await_promise", "If true, evaluate via CDP and await a returned Promise before returning the value. Default: false.", defaultValue: false);

        public override ToolResult Execute(JObject args)
        {
            string script = args.Value<string>("script");
            if (string.IsNullOrWhiteSpace(script))
                return ToolResult.Error("INVALID_PARAMS", "Missing 'script' parameter");
            bool awaitPromise = args.Value<bool?>("await_promise") ?? false;

            if (!awaitPromise)
            {
                string r = Host.RunOnUi(() => Host.ExecuteScriptAsync(script));
                return ToolResult.Success(r ?? "null");
            }

            string cdp = Host.RunOnUi(() => Host.CdpEvaluateAsync(script, true));
            return ToolResult.Success(CdpResult.Extract(cdp));
        }
    }

    public class GetTextTool : BrowserTool
    {
        public GetTextTool(BrowserHost host) : base(host) { }

        public override string Name => "browser_get_text";
        public override string Description =>
            "Get the visible text (innerText) of the page, of a specific element (CSS selector or ref), or - with main_only=true - of just " +
            "what matters: the topmost open dialog if one is showing, else <main>/[role=main], else the page minus nav/header/footer/aside. " +
            "Useful for reading page content without a screenshot.";

        public override ToolParamList Params => new ToolParamList()
            .String("selector", "Optional CSS selector. If omitted, returns the whole document body text.")
            .String("ref", "Optional element ref such as 'ref_12'.")
            .Bool("main_only", "Return only the main content (open dialog first, else <main>, else page without navigation chrome). Default: false.", defaultValue: false)
            .Int("max_chars", "Maximum characters to return (truncates). Default: 20000.", defaultValue: 20000);

        public override ToolResult Execute(JObject args)
        {
            string selector = ResolveTarget(args, "selector", "ref", false, out string err);
            if (err != null)
                return ToolResult.Error("INVALID_PARAMS", err);
            int maxChars = args.Value<int?>("max_chars") ?? 20000;
            bool mainOnly = args.Value<bool?>("main_only") ?? false;

            if (mainOnly && string.IsNullOrWhiteSpace(selector))
            {
                string main = Host.RunOnUi(() => Host.GetMainTextAsync()) ?? "";
                if (main.Length > maxChars) main = main.Substring(0, maxChars) + "\n... [truncated]";
                return ToolResult.Success(main);
            }

            string js;
            if (string.IsNullOrWhiteSpace(selector))
                js = "(function(){return (document.body?document.body.innerText:'')||'';})()";
            else
            {
                string sel = JsonConvert.SerializeObject(selector);
                js = "(function(){var el=document.querySelector(" + sel + ");return el?(el.innerText||el.textContent||''):'__NOTFOUND__';})()";
            }

            string raw = Host.RunOnUi(() => Host.ExecuteScriptAsync(js));
            string text = DecodeJsString(raw);
            if (text == "__NOTFOUND__")
                return ToolResult.Error("NOT_FOUND", $"No element matched selector '{selector}'.");
            if (text != null && text.Length > maxChars)
                text = text.Substring(0, maxChars) + "\n... [truncated]";
            return ToolResult.Success(text ?? "");
        }

        private static string DecodeJsString(string json)
        {
            if (string.IsNullOrEmpty(json)) return "";
            try { return JsonConvert.DeserializeObject<string>(json) ?? json; }
            catch { return json; }
        }
    }

    public class GetInputsTool : BrowserTool
    {
        public GetInputsTool(BrowserHost host) : base(host) { }

        public override string Name => "browser_get_inputs";
        public override string Description =>
            "List visible interactive form fields and ARIA controls (input, textarea, select, button, contenteditable, ARIA roles, and " +
            "custom Material radios/checkboxes/toggles). Each control has a stable 'ref' (usable with browser_click / browser_type), a resolved " +
            "label, and - for radios, checkboxes and switches - an accurate 'checked' state even when it lives on an inner element. " +
            "When no container is given and a dialog is open, the list is scoped to that dialog (the result says so). " +
            "Optionally restrict to a container by CSS selector (the last visible match is used).";

        public override ToolParamList Params => new ToolParamList()
            .String("container", "Optional CSS selector to scope the search to a container (e.g. a specific form). Use 'body' for the whole page.")
            .Bool("include_hidden", "Include hidden/off-screen elements and <input type=hidden>. Default: false.", defaultValue: false);

        public override ToolResult Execute(JObject args)
        {
            string container = args.Value<string>("container");
            bool includeHidden = args.Value<bool?>("include_hidden") ?? false;
            return ToolResult.Success(Host.RunOnUi(() => Host.GetInputsAsync(container, includeHidden)));
        }
    }

    public class HttpRequestTool : BrowserTool
    {
        public HttpRequestTool(BrowserHost host) : base(host) { }

        public override string Name => "browser_http_request";
        public override string Description =>
            "Make an HTTP request (GET, POST, etc.) from within the current page's context using fetch — so the browser's cookies, " +
            "session, and origin apply. Supports JSON and form (application/x-www-form-urlencoded) bodies via the 'body' string and 'headers'. " +
            "Returns the response status and body text. (For multipart file uploads through a form, use browser_upload_file + browser_click instead.)";

        public override ToolParamList Params => new ToolParamList()
            .String("url", "Request URL (absolute, or relative to the current page).", required: true)
            .StringEnum("method", "HTTP method.", new[] { "GET", "POST", "PUT", "PATCH", "DELETE", "HEAD" }, defaultValue: "GET")
            .Object("headers", "Optional headers as a JSON object, e.g. {\"Content-Type\":\"application/json\"}.")
            .String("body", "Optional request body string (e.g. JSON text or 'a=1&b=2' form-encoded).")
            .Int("max_chars", "Maximum response body characters to return. Default: 20000.", defaultValue: 20000);

        public override ToolResult Execute(JObject args)
        {
            string url = args.Value<string>("url");
            if (string.IsNullOrWhiteSpace(url))
                return ToolResult.Error("INVALID_PARAMS", "Missing 'url' parameter");
            string method = (args.Value<string>("method") ?? "GET").ToUpperInvariant();
            int maxChars = args.Value<int?>("max_chars") ?? 20000;

            var headers = args["headers"] as JObject ?? new JObject();
            string body = args.Value<string>("body");

            var opts = new JObject { ["method"] = method, ["headers"] = headers };
            if (body != null && method != "GET" && method != "HEAD")
                opts["body"] = body;

            // Build a fetch expression that resolves to a JSON string.
            string expr =
                "(function(){return fetch(" + JsonConvert.SerializeObject(url) + "," + opts.ToString(Formatting.None) + ")" +
                ".then(function(r){return r.text().then(function(t){return JSON.stringify({status:r.status,statusText:r.statusText,ok:r.ok,url:r.url,body:t});});})" +
                ".catch(function(e){return JSON.stringify({error:String(e)});});})()";

            string cdp = Host.RunOnUi(() => Host.CdpEvaluateAsync(expr, true));
            string value = CdpResult.Extract(cdp);

            // value is the JSON string returned by the page; truncate body if huge.
            try
            {
                var parsed = JObject.Parse(value);
                string respBody = parsed["body"]?.Value<string>();
                if (respBody != null && respBody.Length > maxChars)
                {
                    parsed["body"] = respBody.Substring(0, maxChars) + "... [truncated]";
                    value = parsed.ToString(Formatting.Indented);
                }
            }
            catch { /* leave value as-is */ }

            return ToolResult.Success(value);
        }
    }

    /// <summary>Helpers to extract a value from a CDP Runtime.evaluate result.</summary>
    internal static class CdpResult
    {
        public static string Extract(string cdpJson)
        {
            if (string.IsNullOrEmpty(cdpJson)) return "null";
            try
            {
                var o = JObject.Parse(cdpJson);
                var ex = o["exceptionDetails"];
                if (ex != null)
                {
                    var text = ex["exception"]?["description"]?.Value<string>()
                               ?? ex["text"]?.Value<string>()
                               ?? ex.ToString();
                    return "JavaScript error: " + text;
                }
                var val = o["result"]?["value"];
                if (val != null)
                    return val.Type == JTokenType.String ? val.Value<string>() : val.ToString(Formatting.None);
                // No by-value result (e.g. undefined)
                var desc = o["result"]?["description"]?.Value<string>();
                return desc ?? "undefined";
            }
            catch
            {
                return cdpJson;
            }
        }
    }
}
