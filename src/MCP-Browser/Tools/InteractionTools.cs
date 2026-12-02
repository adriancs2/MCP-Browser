using MCP_Browser.Browser;
using MCP_Browser.Core;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.IO;

namespace MCP_Browser.Tools
{
    public class ClickTool : BrowserTool
    {
        public ClickTool(BrowserHost host) : base(host) { }

        public override string Name => "browser_click";
        public override string Description =>
            "Click an element matched by a CSS selector or by a 'ref' (e.g. ref_12, returned by browser_find_text, browser_find_field, " +
            "browser_get_inputs and change reports). Scrolls it into view first. A selector that matches several visible elements is " +
            "rejected with the candidates' refs rather than clicking a guess. Reports what the click changed (dialogs, toasts, URL). " +
            "For a precise pixel location from a screenshot, use browser_click_at.";

        public override ToolParamList Params => new ToolParamList()
            .String("selector", "CSS selector of the element to click. Provide this or 'ref'.")
            .String("ref", "Element ref such as 'ref_12'. Provide this or 'selector'.")
            .Int("wait_enabled_ms", "Max milliseconds to wait if the matched element is disabled (disabled or aria-disabled=\"true\") before failing. Default: 1500.", defaultValue: 1500)
            .Bool("observe", ObserveParamDoc, defaultValue: true);

        public override ToolResult Execute(JObject args)
        {
            string selector = ResolveTarget(args, "selector", "ref", true, out string err);
            if (err != null)
                return ToolResult.Error("INVALID_PARAMS", err);

            int waitEnabledMs = args.Value<int?>("wait_enabled_ms") ?? 1500;
            bool observe = WantsObserve(args);

            try
            {
                string r = observe
                    ? Host.RunOnUi(() => Host.ObserveAsync(() => Host.ClickBySelectorAsync(selector, autoScroll: true, waitEnabledMs: waitEnabledMs)))
                    : Host.RunOnUi(() => Host.ClickBySelectorAsync(selector, autoScroll: true, waitEnabledMs: waitEnabledMs));
                return ToolResult.Success(r);
            }
            catch (ElementNotFoundException ex)
            {
                return ToolResult.Error("NOT_FOUND", ex.Message);
            }
            catch (AmbiguousElementException ex)
            {
                return ToolResult.Error("AMBIGUOUS", ex.Message);
            }
            catch (ElementDisabledException ex)
            {
                return ToolResult.Error("ELEMENT_DISABLED", ex.Message);
            }
        }
    }

    public class ClickAtTool : BrowserTool
    {
        public ClickAtTool(BrowserHost host) : base(host) { }

        public override string Name => "browser_click_at";
        public override string Description =>
            "Perform a virtual mouse click at a pixel location in the current viewport — exactly like a user clicking that spot, " +
            "independent of any DOM selector. Coordinates are CSS pixels measured from the top-left of the viewport. " +
            "When clicking a position seen in a screenshot that was downscaled (via max_width/scale), divide the screenshot pixel " +
            "by the reported scale factor first (screenshot output reports both rendered size and the viewport size).";

        public override ToolParamList Params => new ToolParamList()
            .Number("x", "X coordinate in viewport CSS pixels (from the left edge).", required: true)
            .Number("y", "Y coordinate in viewport CSS pixels (from the top edge).", required: true)
            .StringEnum("button", "Mouse button.", new[] { "left", "right", "middle" }, defaultValue: "left")
            .Int("click_count", "Number of clicks (2 = double-click).", defaultValue: 1)
            .Bool("observe", ObserveParamDoc, defaultValue: true);

        public override ToolResult Execute(JObject args)
        {
            if (args["x"] == null || args["y"] == null)
                return ToolResult.Error("INVALID_PARAMS", "Both 'x' and 'y' are required.");
            double x = args.Value<double>("x");
            double y = args.Value<double>("y");
            string button = args.Value<string>("button") ?? "left";
            int clickCount = args.Value<int?>("click_count") ?? 1;

            string r = WantsObserve(args)
                ? Host.RunOnUi(() => Host.ObserveAsync(() => Host.ClickAtAsync(x, y, button, clickCount)))
                : Host.RunOnUi(() => Host.ClickAtAsync(x, y, button, clickCount));
            return ToolResult.Success(r);
        }
    }

    public class TypeTool : BrowserTool
    {
        public TypeTool(BrowserHost host) : base(host) { }

        public override string Name => "browser_type";
        public override string Description =>
            "Type text into an input/textarea. Target the field EITHER by 'selector' (CSS) OR by 'label' — the field's visible " +
            "caption, which is what to use when a page has generated or unstable ids. Label matching tries, in order of reliability: " +
            "<label for>, a wrapping <label>, aria-label/aria-labelledby, placeholder, title, the table cell to the left, nearby " +
            "preceding text, a caption preceding a wrapping container, then name/id. A uniquely best match is used; if several are equally good the call fails with the " +
            "candidate list instead of typing into the wrong box. Sets the value and dispatches 'input' and 'change' events so " +
            "frameworks (React/Vue/etc.) register the change.";

        public override ToolParamList Params => new ToolParamList()
            .String("selector", "CSS selector of the input or textarea. Provide one of 'selector', 'ref' or 'label'.")
            .String("ref", "Field ref such as 'ref_7' from browser_find_field or browser_get_inputs.")
            .String("label", "Visible label/caption of the field. Provide one of 'selector', 'ref' or 'label'.")
            .String("text", "Text to type.", required: true)
            .Bool("exact", "Require an exact whole-label match rather than a substring match. Default: false.", defaultValue: false)
            .Int("index", "Which match to use when several fields matched the label, as reported by browser_find_field.")
            .Bool("clear", "Clear the field before typing. Default: true.", defaultValue: true);

        public override ToolResult Execute(JObject args)
        {
            string selector = ResolveTarget(args, "selector", "ref", false, out string err);
            if (err != null)
                return ToolResult.Error("INVALID_PARAMS", err);
            string label = args.Value<string>("label");
            string text = args.Value<string>("text");

            bool hasSelector = !string.IsNullOrWhiteSpace(selector);
            bool hasLabel = !string.IsNullOrWhiteSpace(label);

            if (hasSelector == hasLabel)
                return ToolResult.Error("INVALID_PARAMS",
                    hasSelector
                        ? "Provide only one of 'selector', 'ref' or 'label'."
                        : "Missing target: provide 'selector', 'ref' or 'label'.");

            if (hasLabel)
            {
                bool exact = args.Value<bool?>("exact") ?? false;
                int index = args.Value<int?>("index") ?? -1;
                try
                {
                    selector = Host.RunOnUi(() => Host.ResolveFieldSelectorAsync(label, exact, index));
                }
                catch (ArgumentException ex)
                {
                    return ToolResult.Error("NOT_FOUND_OR_AMBIGUOUS", ex.Message);
                }
            }

            if (text == null) text = "";
            bool clear = args.Value<bool?>("clear") ?? true;

            try
            {
                string r = Host.RunOnUi(() => Host.TypeIntoAsync(selector, text, clear));
                return ToolResult.Success(r);
            }
            catch (ArgumentException ex)
            {
                return ToolResult.Error("NOT_FOUND", ex.Message);
            }
        }
    }

    public class UploadFileTool : BrowserTool
    {
        public UploadFileTool(BrowserHost host) : base(host) { }

        public override string Name => "browser_upload_file";
        public override string Description =>
            "Upload a local file using one of four modes: " +
            "(1) 'selector' to set an existing <input type=file> element directly; " +
            "(2) 'trigger_selector' or (3) 'trigger_text' to click a trigger button while intercepting the native file chooser via CDP (for SPAs that create <input type=file> dynamically); " +
            "or (4) 'drop_selector' to dispatch a synthetic DataTransfer drop event onto a drag-and-drop zone.";

        public override ToolParamList Params => new ToolParamList()
            .String("selector", "CSS selector of an existing <input type=file> element.")
            .String("trigger_selector", "CSS selector of a button/element that opens a file chooser when clicked (intercepted via CDP).")
            .String("trigger_ref", "Ref (e.g. 'ref_12' from browser_find_text) of a button that opens a file chooser when clicked (intercepted via CDP).")
            .String("trigger_text", "Visible text of a button/element that opens a file chooser when clicked (intercepted via CDP). Icon-font ligatures such as 'upload' in 'uploadUpload' are ignored when matching.")
            .String("drop_selector", "CSS selector of a dropzone element onto which the file is dropped via a synthetic DataTransfer drop event.")
            .String("file_path", "Full local path of the file to upload.", required: true)
            .Bool("exact", "For trigger_text: require an exact whole-text match rather than a substring match. Default: false.", defaultValue: false)
            .Int("index", "For trigger_text: which match to click when several matched, as reported by browser_find_text.")
            .Int("timeout_ms", "For trigger_selector/trigger_text: max milliseconds to wait for the file chooser dialog. Default: 5000.", defaultValue: 5000)
            .Int("wait_enabled_ms", "For trigger_selector/trigger_text: max milliseconds to wait if the trigger is disabled. Default: 1500.", defaultValue: 1500);

        public override ToolResult Execute(JObject args)
        {
            string selector = args.Value<string>("selector");
            string triggerSelector = ResolveTarget(args, "trigger_selector", "trigger_ref", false, out string trigErr);
            if (trigErr != null)
                return ToolResult.Error("INVALID_PARAMS", trigErr);
            string triggerText = args.Value<string>("trigger_text");
            string dropSelector = args.Value<string>("drop_selector");
            string path = args.Value<string>("file_path");

            if (string.IsNullOrWhiteSpace(path))
                return ToolResult.Error("INVALID_PARAMS", "Missing 'file_path' parameter");

            bool hasSelector = !string.IsNullOrWhiteSpace(selector);
            bool hasTriggerSelector = !string.IsNullOrWhiteSpace(triggerSelector);
            bool hasTriggerText = !string.IsNullOrWhiteSpace(triggerText);
            bool hasDropSelector = !string.IsNullOrWhiteSpace(dropSelector);

            int modeCount = (hasSelector ? 1 : 0) + (hasTriggerSelector ? 1 : 0) + (hasTriggerText ? 1 : 0) + (hasDropSelector ? 1 : 0);
            if (modeCount == 0)
                return ToolResult.Error("INVALID_PARAMS", "Provide one of 'selector', 'trigger_selector', 'trigger_text', or 'drop_selector'.");
            if (modeCount > 1)
                return ToolResult.Error("INVALID_PARAMS", "Provide only one of 'selector', 'trigger_selector', 'trigger_text', or 'drop_selector'.");

            string fullPath;
            try { fullPath = Path.GetFullPath(path); }
            catch (Exception ex) { return ToolResult.Error("INVALID_PARAMS", $"Invalid 'file_path': {ex.Message}"); }

            if (!File.Exists(fullPath))
                return ToolResult.Error("FILE_NOT_FOUND", $"File not found: {path}");

            bool exact = args.Value<bool?>("exact") ?? false;
            int index = args.Value<int?>("index") ?? -1;
            int timeoutMs = args.Value<int?>("timeout_ms") ?? 5000;
            int waitEnabledMs = args.Value<int?>("wait_enabled_ms") ?? 1500;

            try
            {
                string r;
                if (hasSelector)
                    r = Host.RunOnUi(() => Host.SetFileInputAsync(selector, fullPath));
                else if (hasTriggerSelector)
                    r = Host.RunOnUi(() => Host.UploadFileViaTriggerSelectorAsync(triggerSelector, fullPath, waitEnabledMs, timeoutMs));
                else if (hasTriggerText)
                    r = Host.RunOnUi(() => Host.UploadFileViaTriggerTextAsync(triggerText, exact, index, fullPath, waitEnabledMs, timeoutMs));
                else
                    r = Host.RunOnUi(() => Host.DropFileOnElementAsync(dropSelector, fullPath));

                return ToolResult.Success(r);
            }
            catch (ElementNotFoundException ex)
            {
                return ToolResult.Error("NOT_FOUND", ex.Message);
            }
            catch (ElementDisabledException ex)
            {
                return ToolResult.Error("ELEMENT_DISABLED", ex.Message);
            }
            catch (AmbiguousElementException ex)
            {
                return ToolResult.Error("AMBIGUOUS", ex.Message);
            }
            catch (ArgumentException ex)
            {
                return ToolResult.Error(hasTriggerText ? "NOT_FOUND_OR_AMBIGUOUS" : "INVALID_PARAMS", ex.Message);
            }
        }
    }
}
