using MCP_Browser.Browser;
using MCP_Browser.Core;

namespace MCP_Browser.Tools
{
    /// <summary>
    /// Base class for all browser tools. The shared BrowserHost is injected by
    /// ToolDiscovery's factory (every tool has a (BrowserHost) constructor).
    /// </summary>
    public abstract class BrowserTool : ITool
    {
        protected readonly BrowserHost Host;

        protected BrowserTool(BrowserHost host)
        {
            Host = host;
        }

        public abstract string Name { get; }
        public abstract string Description { get; }
        public abstract ToolParamList Params { get; }

        /// <summary>
        /// When true (default), ToolDiscovery automatically exposes the optional
        /// 'window' parameter so the caller can target a named browser window.
        /// </summary>
        public virtual bool SupportsWindowParam => true;

        public abstract ToolResult Execute(Newtonsoft.Json.Linq.JObject args);

        /// <summary>
        /// Resolves a target given as a CSS selector or as a ref ('ref_12' from find_text /
        /// find_field / get_inputs / change reports). Returns null and sets error when
        /// neither or both were given, or the ref is malformed.
        /// </summary>
        protected static string ResolveTarget(Newtonsoft.Json.Linq.JObject args, string selectorKey, string refKey, bool required, out string error)
        {
            error = null;
            string selector = args.Value<string>(selectorKey);
            string refId = args.Value<string>(refKey);
            bool hasSel = !string.IsNullOrWhiteSpace(selector);
            bool hasRef = !string.IsNullOrWhiteSpace(refId);

            if (hasSel && hasRef) { error = $"Provide either '{selectorKey}' or '{refKey}', not both."; return null; }
            if (hasRef)
            {
                string s = AgentScripts.RefToSelector(refId);
                if (s == null) error = $"'{refKey}' must look like 'ref_12' (as returned by find_text, find_field or get_inputs).";
                return s;
            }
            if (!hasSel && required) error = $"Missing target: provide '{selectorKey}' or '{refKey}'.";
            return hasSel ? selector : null;
        }

        /// <summary>Shared 'observe' flag: report what the action changed (dialogs, toasts, URL, errors).</summary>
        protected static bool WantsObserve(Newtonsoft.Json.Linq.JObject args) => args.Value<bool?>("observe") ?? true;

        protected const string ObserveParamDoc =
            "After the action, wait for the page to settle (up to ~2.5 s) and report what changed: navigation/URL, new dialogs " +
            "(title, buttons, ref), toast/snackbar/alert text and validation errors. Default: true. Set false for speed.";
    }
}
