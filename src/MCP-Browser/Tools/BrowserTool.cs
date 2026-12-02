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
    }
}
