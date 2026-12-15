using Newtonsoft.Json;
using System.Text.RegularExpressions;

namespace MCP_Browser.Browser
{
    /// <summary>
    /// Page-side helpers that make the browser easier for an AI agent to drive:
    /// stable element refs, a post-action change observer (URL / dialogs / toasts /
    /// validation errors), DOM+network idle detection, main-content text, and a
    /// dialog-aware, state-accurate form-control listing.
    /// </summary>
    internal static class AgentScripts
    {
        // ---- Element refs ------------------------------------------------------

        /// <summary>
        /// JS function mcpRef(el): tags the element with data-mcp-ref and returns 'ref_N'.
        /// The ref lives on the DOM node, so it stays valid until the node is removed.
        /// </summary>
        public const string RefHelperJs =
            "function mcpRef(e){if(!e||!e.getAttribute)return '';var r=e.getAttribute('data-mcp-ref');" +
            "if(!r){window.__mcpRefSeq=(window.__mcpRefSeq||0)+1;r=String(window.__mcpRefSeq);e.setAttribute('data-mcp-ref',r);}" +
            "return 'ref_'+r;}";

        private static readonly Regex RefPattern = new Regex(@"^\s*(?:ref_)?(\d+)\s*$", RegexOptions.IgnoreCase);

        /// <summary>Converts 'ref_12' (or '12') to the CSS selector [data-mcp-ref="12"]; null if not a ref.</summary>
        public static string RefToSelector(string refId)
        {
            if (string.IsNullOrWhiteSpace(refId)) return null;
            var m = RefPattern.Match(refId);
            if (!m.Success) return null;
            return "[data-mcp-ref=\"" + m.Groups[1].Value + "\"]";
        }

        // ---- Shared bits -------------------------------------------------------

        /// <summary>Selectors for modal/dialog surfaces.</summary>
        public const string DialogSel =
            "dialog[open],[role=dialog],[role=alertdialog],[aria-modal=true]";

        /// <summary>
        /// Non-ARIA floating surfaces that behave like dialogs: focus-trapped panels, CDK overlay panes,
        /// side panels and open drawers. Only used when no real dialog is open.
        /// </summary>
        public const string PanelSel =
            "focus-trap,[cdk-trap-focus],[cdktrapfocus],.cdk-overlay-pane,[class*=side-panel i],[class*=sidepanel i],[class*=side-sheet i]," +
            "[class*=drawer i][class*=open i],[class*=offcanvas i].show";

        /// <summary>
        /// Selectors for transient notices. Semantic ARIA first (role=alert/status, live regions),
        /// then the class-name conventions most UI kits use (toast, snackbar, notification, flash, alert, message).
        /// </summary>
        public const string NoticeSel =
            "[role=alert],[role=status],[aria-live=polite],[aria-live=assertive]," +
            "[class*=toast i],[class*=snack i],[class*=notif i],[class*=flash i],[class*=alert i],[class*=message i]," +
            "[class*=notice i],[class*=banner i]";

        private const string CommonJs =
            "function norm(s){return (s||'').replace(/\\s+/g,' ').trim();}" +
            "function vis(e){if(!e||!e.getBoundingClientRect)return false;var r=e.getBoundingClientRect();if(r.width<=0||r.height<=0)return false;" +
            "var st=getComputedStyle(e);return st.visibility!=='hidden'&&st.display!=='none'&&parseFloat(st.opacity||'1')>0.05;}" +
            "function floating(e){for(var p=e,k=0;p&&p!==document.body&&k<12;p=p.parentElement,k++){var ps=getComputedStyle(p).position;if(ps==='fixed'||ps==='sticky')return true;}return false;}" +
            "function topDialog(){var ds=Array.prototype.filter.call(document.querySelectorAll('" + DialogSel + "'),vis);" +
            // no ARIA dialog: fall back to side panels / drawers / overlay panes that float over the page and hold controls
            "if(!ds.length)ds=Array.prototype.filter.call(document.querySelectorAll('" + PanelSel + "'),function(p){" +
            "if(!vis(p)||!floating(p))return false;var r=p.getBoundingClientRect();if(r.width<120||r.height<120)return false;" +
            "return !!p.querySelector('input,textarea,select,button,[role=button],[role=checkbox],[role=radio]');});" +
            "if(!ds.length)return null;ds=ds.filter(function(d){return !ds.some(function(o){return o!==d&&o.contains(d);});});" +
            "ds.sort(function(a,b){var za=parseInt(getComputedStyle(a).zIndex)||0,zb=parseInt(getComputedStyle(b).zIndex)||0;" +
            "if(za!==zb)return za-zb;return (a.compareDocumentPosition(b)&Node.DOCUMENT_POSITION_FOLLOWING)?-1:1;});return ds[ds.length-1];}" +
            "function dlgTitle(d){var t=d.getAttribute('aria-label');if(t)return norm(t);var lb=d.getAttribute('aria-labelledby');" +
            "if(lb){var el=document.getElementById(lb.split(' ')[0]);if(el)return norm(el.innerText);}" +
            "var h=d.querySelector('h1,h2,h3,h4,[class*=title i],[class*=header i]');return h?norm(h.innerText).slice(0,120):'';}" +
            // current field-error messages (text list); 'touchedFn' optionally limits to changed nodes
            "function fieldErrors(touchedFn){var errs=[];document.querySelectorAll('[aria-invalid=true],[class*=error i]:not(input):not(textarea),[class*=invalid i]:not(input)').forEach(function(e){" +
            "if(!vis(e)||(touchedFn&&!touchedFn(e)))return;var t=norm(e.innerText||e.getAttribute('aria-label')||'');if(e.matches('[aria-invalid=true]')){var d=e.getAttribute('aria-describedby');" +
            "if(d){var de=document.getElementById(d.split(' ')[0]);if(de)t=norm(de.innerText);}if(!t)t='invalid field: '+(e.getAttribute('aria-label')||e.name||e.id||e.tagName.toLowerCase());}" +
            "if(t&&t.length<=200&&errs.indexOf(t)<0)errs.push(t);});return errs;}";

        // ---- Post-action change observer --------------------------------------

        /// <summary>Starts (or restarts) the mutation observer that records what an action changes.</summary>
        public static string ObserverStartJs =>
            "(function(){" + CommonJs +
            "var o=window.__mcpObs;if(o&&o.mo){try{o.mo.disconnect();}catch(x){}}" +
            "o=window.__mcpObs={nodes:[],url:location.href,title:document.title,w:innerWidth,h:innerHeight,last:Date.now(),res:performance.getEntriesByType('resource').length,before:[]};" +
            "o.mo=new MutationObserver(function(ms){var any=false;for(var i=0;i<ms.length&&o.nodes.length<500;i++){var m=ms[i];" +
            "var mt=m.target;if(mt&&mt.nodeType===1&&(mt.id==='" + CursorOverlay.RootId + "'||(mt.closest&&mt.closest('#" + CursorOverlay.RootId + "'))))continue;" +
            "if(m.type==='childList'){for(var j=0;j<m.addedNodes.length;j++){var n=m.addedNodes[j];if(n&&n.nodeType===1&&n.id==='" + CursorOverlay.RootId + "')continue;any=true;if(n.nodeType===1)o.nodes.push(n);else if(n.parentElement)o.nodes.push(n.parentElement);}}" +
            "else if(m.type==='characterData'){any=true;if(m.target.parentElement)o.nodes.push(m.target.parentElement);}" +
            "else{any=true;o.nodes.push(m.target);}}if(any)o.last=Date.now();});" +
            "o.mo.observe(document.documentElement,{childList:true,subtree:true,characterData:true,attributes:true," +
            "attributeFilter:['open','hidden','aria-hidden','class','style','aria-invalid','aria-expanded']});" +
            "document.querySelectorAll('" + DialogSel + "," + NoticeSel + "').forEach(function(e){if(vis(e))o.before.push({e:e,t:norm(e.innerText)});});" +
            "o.errsBefore=fieldErrors(null);" +
            "return 'ok';})()";

        /// <summary>Returns {quietMs, resources, readyState} so the host can wait for the page to settle.</summary>
        public const string ObserverQuietJs =
            "(function(){var o=window.__mcpObs;return JSON.stringify(o?{q:Date.now()-o.last,r:performance.getEntriesByType('resource').length,rs:document.readyState}:{gone:true,rs:document.readyState});})()";

        /// <summary>Summarises what changed since ObserverStartJs: URL, title, viewport, new dialogs, notices and validation errors.</summary>
        public static string ObserverReportJs =>
            "(function(){" + CommonJs + RefHelperJs +
            "var o=window.__mcpObs,out={url:location.href,title:document.title,w:innerWidth,h:innerHeight};" +
            "if(!o){out.new_document=true;return JSON.stringify(out);}" +
            "try{o.mo.disconnect();}catch(x){}" +
            "out.url_changed=o.url!==location.href;out.title_changed=o.title!==document.title;out.viewport_changed=(o.w!==innerWidth||o.h!==innerHeight);" +
            "function wasBefore(e){for(var i=0;i<o.before.length;i++)if(o.before[i].e===e)return o.before[i];return null;}" +
            "function touched(e){for(var i=0;i<o.nodes.length;i++){var n=o.nodes[i];if(n===e||e.contains(n)||n.contains(e))return true;}return false;}" +
            // dialogs: visible now, and either new or changed
            "var dlgs=[];document.querySelectorAll('" + DialogSel + "').forEach(function(d){if(!vis(d))return;var b=wasBefore(d);" +
            "if(b&&b.t===norm(d.innerText))return;if(dlgs.some(function(x){return x.el.contains(d)||d.contains(x.el);}))return;" +
            "var btns=Array.prototype.filter.call(d.querySelectorAll('button,[role=button],a[href]'),vis).map(function(x){return norm(x.innerText||x.getAttribute('aria-label')).slice(0,40);}).filter(Boolean).slice(0,8);" +
            "dlgs.push({el:d,title:dlgTitle(d),text:norm(d.innerText).slice(0,300),buttons:btns,ref:mcpRef(d)});});" +
            // notices: semantic/class matches that are new or whose text changed, not inside a dialog we already report
            "var seen={},notes=[];function addNote(e,kind){var t=norm(e.innerText);if(!t||t.length>400||seen[t])return;" +
            "if(dlgs.some(function(x){return x.el.contains(e);}))return;seen[t]=1;notes.push({kind:kind,text:t.slice(0,240)});}" +
            "document.querySelectorAll('" + NoticeSel + "').forEach(function(e){if(!vis(e)||e.closest('nav,header'))return;var b=wasBefore(e);" +
            "if(b&&b.t===norm(e.innerText))return;if(!b&&!touched(e))return;" +
            "var role=(e.getAttribute('role')||'').toLowerCase();addNote(e,role==='alert'?'alert':'notice');});" +
            // fallback: text added/changed inside fixed/sticky surfaces (unlabelled toasts, status bars such as
            // 'Change saved'). Report the smallest text-bearing box around the change, minus button/control
            // labels, so a bottom bar reads 'Change saved' rather than 'Change saved Discard Save'.
            "function ownText(el){if(el.matches('button,[role=button],a,mat-icon,.material-icons,[class*=icon i]'))return '';var c=el.cloneNode(true);c.querySelectorAll('button,[role=button],a,input,select,textarea,mat-icon,.material-icons,[class*=icon i]').forEach(function(x){x.remove();});return norm(c.textContent);}" +
            "for(var i=0;i<o.nodes.length&&notes.length<6;i++){var n=o.nodes[i];if(!n.isConnected||!vis(n))continue;" +
            "var p=n,hop=0;while(p&&p!==document.body&&hop<25){var ps=getComputedStyle(p).position;if(ps==='fixed'||ps==='sticky')break;p=p.parentElement;hop++;}" +
            "if(!p||p===document.body||hop>=25)continue;if(dlgs.some(function(x){return x.el.contains(p);}))continue;if(p.closest('nav,header,[role=navigation]'))continue;" +
            "var box=n;while(box&&box!==p&&!norm(box.innerText))box=box.parentElement;if(!box)continue;" +
            "var tt=ownText(box);while(!tt&&box!==p){box=box.parentElement;tt=ownText(box);}" +
            "if(tt&&tt.length<=200&&!seen[tt]){seen[tt]=1;notes.push({kind:'status',text:tt.slice(0,240)});}}" +
            // validation errors: only ones that are new since the action started, and none on a fresh page
            // (required-field hints are often pre-flagged aria-invalid and would otherwise read as errors)
            "var errs=[];if(!out.url_changed){var eb=o.errsBefore||[];errs=fieldErrors(touched).filter(function(t){return eb.indexOf(t)<0;});}" +
            "out.dialogs=dlgs.map(function(d){return {title:d.title,text:d.text,buttons:d.buttons,ref:d.ref};});out.notices=notes.slice(0,6);out.errors=errs.slice(0,6);" +
            "out.dom_changes=o.nodes.length;return JSON.stringify(out);})()";

        // ---- Idle / text waits -------------------------------------------------

        /// <summary>Returns {found, gone} for a text and/or selector wait.</summary>
        public static string BuildPresenceJs(string selector, string text)
        {
            string sel = JsonConvert.SerializeObject(selector ?? "");
            string txt = JsonConvert.SerializeObject((text ?? "").ToLowerInvariant());
            // Text also matches the values of form fields (e.g. an uploaded file's name shown in an input).
            return "(function(){" + CommonJs + "var s=" + sel + ",t=" + txt + ",hit=false;" +
                   "function txtOf(e){var v=(e.value!==undefined&&e.value!==null&&typeof e.value==='string')?' '+e.value:'';" +
                   "var inner='';if(e.querySelectorAll)e.querySelectorAll('input,textarea').forEach(function(f){if(vis(f)&&f.value)inner+=' '+f.value;});" +
                   "return norm((e.innerText||'')+v+inner).toLowerCase();}" +
                   "if(s){var els=document.querySelectorAll(s);for(var i=0;i<els.length;i++){if(!t||txtOf(els[i]).indexOf(t)>=0){if(vis(els[i])||!t){hit=true;break;}}}}" +
                   "else if(t){hit=document.body?txtOf(document.body).indexOf(t)>=0:false;}" +
                   "return hit?'1':'0';})()";
        }

        /// <summary>Snapshot used for DOM+network idle detection.</summary>
        public const string IdleProbeJs =
            "(function(){if(!window.__mcpIdle){window.__mcpIdle={last:Date.now()};try{new MutationObserver(function(){window.__mcpIdle.last=Date.now();})" +
            ".observe(document.documentElement,{childList:true,subtree:true,characterData:true,attributes:true});}catch(x){}}" +
            "var pend=0;try{performance.getEntriesByType('resource').forEach(function(r){if(!r.responseEnd)pend++;});}catch(x){}" +
            "return JSON.stringify({q:Date.now()-window.__mcpIdle.last,r:performance.getEntriesByType('resource').length,p:pend,rs:document.readyState});})()";

        // ---- Main-content text ---------------------------------------------------

        /// <summary>
        /// Text of what matters on screen: the topmost open dialog if one is showing, else
        /// &lt;main&gt;/[role=main], else the body with nav/header/footer/aside text removed.
        /// </summary>
        public static string MainTextJs =>
            "(function(){" + CommonJs +
            "var d=topDialog();if(d)return '[dialog: '+(dlgTitle(d)||'untitled')+']\\n'+d.innerText;" +
            "var mains=Array.prototype.filter.call(document.querySelectorAll('main,[role=main]'),vis);" +
            "if(mains.length){mains=mains.filter(function(m){return !mains.some(function(o){return o!==m&&m.contains(o);});});" +
            "return mains.map(function(m){return m.innerText;}).join('\\n\\n');}" +
            "var t=document.body?document.body.innerText:'';" +
            "document.querySelectorAll('nav,header,footer,aside,[role=navigation],[role=banner],[role=contentinfo],[role=complementary]').forEach(function(e){" +
            "if(!vis(e))return;var s=e.innerText;if(s&&s.length>2)t=t.split(s).join('');});" +
            "return t.replace(/\\n{3,}/g,'\\n\\n').trim();})()";

        // ---- Form controls -------------------------------------------------------

        /// <summary>
        /// Lists visible form controls with resolved labels, accurate checked state (including
        /// custom ARIA/Material radios and checkboxes), and a stable ref for each.
        /// When no container is given and a dialog is open, the listing is scoped to that dialog.
        /// </summary>
        public static string BuildInputsJs(string container, bool includeHidden)
        {
            string cont = JsonConvert.SerializeObject(container ?? "");
            return "(function(){" + CommonJs + RefHelperJs +
                "var cs=" + cont + ",incHidden=" + (includeHidden ? "true" : "false") + ",root=document,scope='page';" +
                "if(cs){var cands=Array.prototype.slice.call(document.querySelectorAll(cs));if(!cands.length)return JSON.stringify({error:'container not found: '+cs});" +
                "var vc=cands.filter(vis);root=vc.length?vc[vc.length-1]:cands[0];scope='container '+cs+(cands.length>1?' (last visible of '+cands.length+')':'');}" +
                "else{var d=topDialog();if(d){root=d;scope='open dialog \"'+(dlgTitle(d)||'untitled')+'\" (pass container=\"body\" for the whole page)';}}" +
                "function shown(e){if(incHidden)return true;var t=(e.getAttribute('type')||'').toLowerCase();if(t==='hidden')return false;if(t==='file')return true;" +
                "if(vis(e))return true;if((t==='radio'||t==='checkbox')&&e.parentElement&&vis(e.parentElement))return true;return false;}" +
                "function textOf(id){var el=document.getElementById(id);return el?norm(el.innerText):'';}" +
                "function label(e){if(e.id){var l=document.querySelector('label[for=\"'+CSS.escape(e.id)+'\"]');if(l&&norm(l.innerText))return norm(l.innerText);}" +
                "var p=e.closest('label');if(p&&norm(p.innerText))return norm(p.innerText);" +
                "var al=norm(e.getAttribute('aria-label'));if(al)return al;" +
                "var ab=e.getAttribute('aria-labelledby');if(ab){var at=ab.split(/\\s+/).map(textOf).join(' ').trim();if(at)return at;}" +
                "var tag=e.tagName.toLowerCase(),role=(e.getAttribute('role')||'').toLowerCase();" +
                "if(/^(material-|mat-)/.test(tag)||/^(button|menuitem|option|tab|radio|checkbox|switch)$/.test(role)||tag==='button')return norm(e.innerText||e.textContent).slice(0,120);" +
                "var ti=norm(e.getAttribute('title'));if(ti)return ti;if(e.placeholder)return norm(e.placeholder);" +
                "var w=e.closest('[class*=field i],[class*=form-group i],tr,li');if(w){var c=w.querySelector('label,legend,th,[class*=label i]');if(c&&!c.contains(e))return norm(c.innerText).slice(0,120);}" +
                "return '';}" +
                "function checkedOf(e){if(e.checked)return true;var ac=e.getAttribute('aria-checked');if(ac==='true')return true;if(ac==='false')return false;" +
                "var inner=e.querySelector&&e.querySelector('input:checked,[aria-checked=true]');if(inner)return true;" +
                "if(/(^|\\s)(checked|selected|is-checked|mat-mdc-radio-checked|mat-checkbox-checked)(\\s|$)/.test(e.className&&e.className.baseVal===undefined?e.className:''))return true;return false;}" +
                "var q='input,textarea,select,button,[contenteditable=\"true\"],[role=button],[role=textbox],[role=combobox],[role=checkbox],[role=radio],[role=switch],[role=option],[role=menuitem],[role=tab],' +" +
                "'material-radio,material-checkbox,mat-radio-button,mat-checkbox,mat-slide-toggle';" +
                "var els=root.querySelectorAll(q),out=[];" +
                "for(var i=0;i<els.length;i++){var e=els[i];if(!shown(e))continue;" +
                "var tag=e.tagName.toLowerCase(),type=(e.getAttribute('type')||'').toLowerCase();" +
                // skip the hidden native input inside a custom radio/checkbox wrapper we already list
                "if((type==='radio'||type==='checkbox')&&e.closest('material-radio,material-checkbox,mat-radio-button,mat-checkbox,mat-slide-toggle,[role=radio],[role=checkbox]')&&e.closest('material-radio,material-checkbox,mat-radio-button,mat-checkbox,mat-slide-toggle,[role=radio],[role=checkbox]')!==e)continue;" +
                "if(e.getAttribute('role')&&/^(radio|checkbox)$/.test(e.getAttribute('role'))&&e.parentElement&&e.parentElement.closest('material-radio,material-checkbox,mat-radio-button,mat-checkbox'))continue;" +
                "var dis=!!(e.disabled||e.getAttribute('aria-disabled')==='true');if(!dis){try{dis=e.matches(':disabled');}catch(x){}}" +
                "var kind=/radio/.test(tag)||type==='radio'||e.getAttribute('role')==='radio'?'radio':(/checkbox|toggle/.test(tag)||type==='checkbox'||/^(checkbox|switch)$/.test(e.getAttribute('role')||'')?'checkbox':'');" +
                "var item={ref:mcpRef(e),tag:tag,type:type,role:e.getAttribute('role')||'',label:label(e).slice(0,120),disabled:dis};" +
                "if(kind)item.checked=checkedOf(e);else{if(e.name)item.name=e.name;if(e.placeholder)item.placeholder=e.placeholder;if(e.value!==undefined&&tag!=='button')item.value=String(e.value).slice(0,120);}" +
                "if(e.id)item.id=e.id;out.push(item);}" +
                "return JSON.stringify({scope:scope,count:out.length,controls:out});})()";
        }
    }
}
