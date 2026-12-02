using Newtonsoft.Json;

namespace MCP_Browser.Browser
{
    /// <summary>
    /// JavaScript injected into pages to locate elements the way a person would:
    /// by visible text, or - for form fields - by their visible label.
    /// </summary>
    internal static class PageScripts
    {
        /// <summary>
        /// Shared JS helper defining isDisabled(el) so click, click_text, and
        /// trigger checks evaluate disabled and aria-disabled consistently.
        /// </summary>
        public const string DisabledHelperJs =
            "function isDisabled(e){" +
            "if(!e)return false;" +
            "if(e.disabled||e.getAttribute('aria-disabled')==='true')return true;" +
            "try{if(e.matches&&e.matches(':disabled'))return true;}catch(x){}" +
            "if(e.getAttribute('aria-disabled')!=='false'){" +
            "var p=e.parentElement?e.parentElement.closest('button[disabled],fieldset[disabled],[aria-disabled=\"true\"]'):null;" +
            "if(p)return true;" +
            "}" +
            "return false;" +
            "}";
        /// <summary>
        /// Builds JS that finds visible elements whose rendered text (or aria-label /
        /// title / value / alt) matches <paramref name="text"/>. Returns a JSON array of
        /// candidates with a generated unique CSS selector and viewport-centre coords.
        /// </summary>
        public static string BuildFindByTextJs(string text, bool exact, bool clickableOnly, bool scrollTo, int index)
        {
            string q = JsonConvert.SerializeObject(text ?? "");
            string clickableSel =
                "a,button,input[type=submit],input[type=button],input[type=reset],input[type=image]," +
                "[role=button],[role=link],[role=tab],[role=menuitem],[role=option],[role=checkbox],[role=radio],[role=switch],[role=combobox],[role=listitem],summary,label,[onclick]";
            string sel = JsonConvert.SerializeObject(clickableOnly ? clickableSel : "*");

            return @"(function(){
  var q = " + q + @", exact = " + (exact ? "true" : "false") + @", doScroll = " + (scrollTo ? "true" : "false") + @", pick = " + index + @";
  " + DisabledHelperJs + @"
  function norm(s){ return (s||'').replace(/\s+/g,' ').trim(); }
  function visible(e){
    var r = e.getBoundingClientRect();
    if (r.width <= 0 || r.height <= 0) return false;
    var st = window.getComputedStyle(e);
    if (st.visibility === 'hidden' || st.display === 'none' || st.opacity === '0') return false;
    // clipped away by an overflow:hidden/auto ancestor, or inside a fully transparent ancestor
    for (var p = e.parentElement, d = 0; p && p !== document.body && d < 30; p = p.parentElement, d++) {
      var ps = window.getComputedStyle(p);
      if (ps.opacity === '0') return false;
      // only non-scrollable clipping hides content for good; auto/scroll containers can scroll it into view
      if (/hidden|clip/.test(ps.overflowX + ' ' + ps.overflowY)) {
        var pr = p.getBoundingClientRect();
        if (pr.width <= 0 || pr.height <= 0) return false;
        if (r.right <= pr.left || r.left >= pr.right || r.bottom <= pr.top || r.top >= pr.bottom) return false;
      }
    }
    return true;
  }
  // True when something else is painted over the element's centre (only checkable on screen).
  function occluded(e){
    var r = e.getBoundingClientRect();
    var cx = r.left + r.width / 2, cy = r.top + r.height / 2;
    if (cx < 0 || cy < 0 || cx >= window.innerWidth || cy >= window.innerHeight) return false;
    var h = document.elementFromPoint(cx, cy);
    return !!h && h !== e && !e.contains(h) && !h.contains(e);
  }
  " + AgentScripts.RefHelperJs + @"
  // Icon fonts (Material Icons/Symbols, Font Awesome...) render a ligature word like
  // 'upload' or 'arrow_forward' as text, so a button reads 'uploadUpload'. Strip them.
  function isIcon(el){
    if (!el || el.nodeType !== 1) return false;
    var tn = el.tagName.toLowerCase();
    if (tn === 'mat-icon' || tn === 'material-icon' || tn === 'svg') return true;
    var c = (typeof el.className === 'string') ? el.className : '';
    if (/(^|\s|-)(material-icons|material-symbols[\w-]*|google-symbols|icon|icons|fa|fas|far|fab|fa-[\w-]+|glyphicon[\w-]*|bi|bi-[\w-]+)(\s|$)/i.test(c)) return true;
    if (el.getAttribute('aria-hidden') === 'true' && norm(el.textContent).length <= 30) return true;
    var ff = '';
    try { ff = getComputedStyle(el).fontFamily || ''; } catch (x) {}
    return /material (icons|symbols)|google symbols|font ?awesome|icomoon/i.test(ff);
  }
  function textNoIcons(e){
    var out = '';
    (function walk(n){
      for (var c = n.firstChild; c; c = c.nextSibling) {
        if (c.nodeType === 3) out += c.nodeValue + ' ';
        else if (c.nodeType === 1 && !isIcon(c)) {
          var st = getComputedStyle(c);
          if (st.display !== 'none' && st.visibility !== 'hidden') walk(c);
        }
      }
    })(e);
    return norm(out);
  }
  // Accessible name from aria-labelledby, or from a tooltip element bound to the control
  // (GitHub's <tool-tip for=id>, [role=tooltip][for]): icon-only buttons are often named this way,
  // and the tooltip is hidden until hover, so read textContent rather than innerText.
  function tipText(e){
    var out = [];
    var lb = e.getAttribute('aria-labelledby');
    if (lb) lb.split(/\s+/).forEach(function(id){ var x = document.getElementById(id); if (x) out.push(norm(x.textContent)); });
    if (e.id) {
      try {
        document.querySelectorAll('tool-tip[for=""' + CSS.escape(e.id) + '""],[role=tooltip][for=""' + CSS.escape(e.id) + '""]')
          .forEach(function(x){ out.push(norm(x.textContent)); });
      } catch (x) {}
    }
    return out.filter(function(s, i){ return s && out.indexOf(s) === i; }).join(' ');
  }
  function labelOf(e){
    var t = textNoIcons(e) || norm(e.innerText || e.textContent);
    if (!t) t = norm(e.getAttribute('aria-label') || tipText(e) || e.getAttribute('title') || e.value || e.getAttribute('alt') || '');
    return t;
  }
  function matchesText(e){
    var raw = norm(e.innerText || e.textContent);
    // textNoIcons walks the subtree, so only pay for it when the raw text could hide a match.
    var clean = (raw && raw.toLowerCase().indexOf(ql) >= 0) ? textNoIcons(e) : '';
    var candidates = [
      clean,
      raw,
      norm(e.getAttribute('aria-label')),
      tipText(e),
      norm(e.getAttribute('title')),
      norm(e.value),
      norm(e.getAttribute('alt'))
    ];
    for (var k = 0; k < candidates.length; k++) {
      var c = candidates[k];
      if (!c) continue;
      var cl = c.toLowerCase();
      if (exact ? (cl === ql) : (cl.indexOf(ql) >= 0)) return true;
    }
    return false;
  }
  function cssPath(e){
    if (e.id && document.querySelectorAll('#' + CSS.escape(e.id)).length === 1) return '#' + CSS.escape(e.id);
    var parts = [], depth = 0;
    while (e && e.nodeType === 1 && e !== document.documentElement && depth < 40) {
      if (e.id && document.querySelectorAll('#' + CSS.escape(e.id)).length === 1) { parts.unshift('#' + CSS.escape(e.id)); break; }
      var part = e.tagName.toLowerCase(), par = e.parentElement;
      if (par) {
        var same = Array.prototype.filter.call(par.children, function(c){ return c.tagName === e.tagName; });
        if (same.length > 1) part += ':nth-of-type(' + (same.indexOf(e) + 1) + ')';
      }
      parts.unshift(part);
      if (document.querySelectorAll(parts.join(' > ')).length === 1) break;   // shortest unique path
      e = par; depth++;
    }
    return parts.join(' > ');
  }
  var ql = q.toLowerCase();
  var els = Array.prototype.slice.call(document.querySelectorAll(" + sel + @"));
  var hits = [];
  for (var i = 0; i < els.length; i++) {
    var e = els[i];
    if (!visible(e)) continue;
    if (!matchesText(e)) continue;
    hits.push(e);
  }
  var viaFallback = false;
  // Nothing semantic matched: many apps make plain <div>/<span> rows clickable with a JS
  // handler. Search every element, then climb to the nearest clickable ancestor
  // (semantic clickable selector, or a cursor:pointer box).
  if (!hits.length && " + (clickableOnly ? "true" : "false") + @") {
    var all = document.querySelectorAll('body *'), seenUp = [];
    for (var a = 0; a < all.length; a++) {
      var el = all[a];
      if (el.children.length > 3) continue;   // a leaf-ish text holder, not a whole section
      if (!visible(el) || !matchesText(el)) continue;
      var up = el, hop = 0, target = null;
      while (up && up !== document.body && hop < 8) {
        if (up.matches(" + JsonConvert.SerializeObject(clickableSel) + @") || getComputedStyle(up).cursor === 'pointer') { target = up; }
        else if (target) break;
        up = up.parentElement; hop++;
      }
      if (target && seenUp.indexOf(target) < 0) { seenUp.push(target); }
    }
    hits = seenUp;
    viaFallback = hits.length > 0;
  }
  // Prefer the innermost match: drop any hit that contains another hit.
  var inner = hits.filter(function(e){
    return !hits.some(function(o){ return o !== e && e.contains(o); });
  });
  // Unobstructed matches first (stable), so index 0 is the one a user would actually see.
  var occ = inner.map(occluded);
  inner = inner.map(function(e, i){ return { e: e, o: occ[i], i: i }; })
               .sort(function(a, b){ return (a.o - b.o) || (a.i - b.i); });
  occ = inner.map(function(x){ return x.o; });
  inner = inner.map(function(x){ return x.e; });
  if (pick >= 0 && pick < inner.length && doScroll) {
    inner[pick].scrollIntoView({ block: 'center', inline: 'center' });
  }
  var out = inner.map(function(e, i){
    var r = e.getBoundingClientRect();
    var o = {
      index: i,
      ref: mcpRef(e),
      tag: e.tagName.toLowerCase(),
      text: labelOf(e).slice(0, 120),
      selector: cssPath(e),
      disabled: isDisabled(e),
      x: Math.round(r.left + r.width / 2),
      y: Math.round(r.top + r.height / 2),
      in_viewport: r.top >= 0 && r.left >= 0 && r.bottom <= window.innerHeight && r.right <= window.innerWidth
    };
    if (viaFallback) o.via = 'clickable-ancestor';
    if (occ[i]) o.occluded = true;
    return o;
  });
  return JSON.stringify(out);
})()";
        }

        public static string DecodeJsString(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            try { return JsonConvert.DeserializeObject<string>(raw) ?? raw; }
            catch { return raw; }
        }

        // ---- Form-field targeting by label ----------------------------------

        /// <summary>
        /// Builds JS that locates form fields by their human-visible label. Real pages
        /// attach labels in many ways, so each strategy is tried in order of reliability
        /// and the winning one is reported back as 'matched_by' with a numeric rank.
        /// </summary>
        public static string BuildFindFieldJs(string label, bool exact)
        {
            string q = JsonConvert.SerializeObject(label ?? "");

            return @"(function(){
  var q = " + q + @", exact = " + (exact ? "true" : "false") + @";
  var ql = q.toLowerCase();
  " + AgentScripts.RefHelperJs + @"
  function norm(s){ return (s||'').replace(/\s+/g,' ').trim(); }
  function match(t){
    t = norm(t).toLowerCase();
    if (!t) return false;
    return exact ? (t === ql) : (t.indexOf(ql) >= 0);
  }
  // A caption is short, inert text. Rejecting form controls matters: a <select>'s
  // innerText is its concatenated options, so a neighbouring dropdown would otherwise
  // look like a label reading 'All Types Lend Only Return Only'. Blocks that contain
  // controls are whole sections, not captions.
  function labelish(el){
    if (!el) return false;
    if (/^(INPUT|SELECT|TEXTAREA|BUTTON|OPTION|FORM)$/.test(el.tagName)) return false;
    if (el.querySelector && el.querySelector('input,select,textarea,button')) return false;
    var t = norm(el.innerText || el.textContent);
    return t.length > 0 && t.length <= 200 && match(t);
  }
  function visible(e){
    var r = e.getBoundingClientRect();
    if (r.width <= 0 || r.height <= 0) return false;
    var st = window.getComputedStyle(e);
    return st.visibility !== 'hidden' && st.display !== 'none';
  }
  // A caption-shaped block (short inert text) or a block holding another field: either
  // way, captions further back belong to something else, so the backward scan stops.
  function stopsScan(el){
    if (!el) return true;
    if (/^(INPUT|SELECT|TEXTAREA|BUTTON)$/.test(el.tagName)) return true;
    if (el.querySelector && el.querySelector('input,select,textarea')) return true;
    var t = norm(el.innerText || el.textContent);
    return t.length > 0 && t.length <= 200;
  }
  function cssPath(e){
    if (e.id && document.querySelectorAll('#' + CSS.escape(e.id)).length === 1) return '#' + CSS.escape(e.id);
    var parts = [], depth = 0;
    while (e && e.nodeType === 1 && e !== document.documentElement && depth < 40) {
      if (e.id && document.querySelectorAll('#' + CSS.escape(e.id)).length === 1) { parts.unshift('#' + CSS.escape(e.id)); break; }
      var part = e.tagName.toLowerCase(), par = e.parentElement;
      if (par) {
        var same = Array.prototype.filter.call(par.children, function(c){ return c.tagName === e.tagName; });
        if (same.length > 1) part += ':nth-of-type(' + (same.indexOf(e) + 1) + ')';
      }
      parts.unshift(part);
      if (document.querySelectorAll(parts.join(' > ')).length === 1) break;   // shortest unique path
      e = par; depth++;
    }
    return parts.join(' > ');
  }
  function ownText(el){
    var t = '';
    for (var i = 0; i < el.childNodes.length; i++)
      if (el.childNodes[i].nodeType === 3) t += el.childNodes[i].nodeValue + ' ';
    return t;
  }

  var fields = Array.prototype.slice.call(
    document.querySelectorAll('input:not([type=hidden]),textarea,select,[contenteditable=""true""],[role=""textbox""],[role=""combobox""]'));
  var out = [];

  for (var i = 0; i < fields.length; i++) {
    var e = fields[i];
    if (!visible(e)) continue;

    var why = null, lab = '', rank = 99;

    if (e.id) {
      var l = document.querySelector('label[for=""' + CSS.escape(e.id) + '""]');
      if (l && match(l.innerText)) { why = 'label-for'; lab = norm(l.innerText); rank = 1; }
    }
    if (!why) {
      var anc = e.closest('label');
      if (anc && match(anc.innerText)) { why = 'ancestor-label'; lab = norm(anc.innerText); rank = 2; }
    }
    if (!why && match(e.getAttribute('aria-label'))) {
      why = 'aria-label'; lab = norm(e.getAttribute('aria-label')); rank = 3;
    }
    if (!why) {
      var ab = e.getAttribute('aria-labelledby');
      if (ab) {
        var ael = document.getElementById(ab);
        if (ael && match(ael.innerText)) { why = 'aria-labelledby'; lab = norm(ael.innerText); rank = 3; }
      }
    }
    if (!why && match(e.placeholder)) { why = 'placeholder'; lab = norm(e.placeholder); rank = 4; }
    if (!why && match(e.getAttribute('title'))) { why = 'title'; lab = norm(e.getAttribute('title')); rank = 5; }
    if (!why) {
      // Classic table layouts put the caption in the cell to the left.
      var td = e.closest('td');
      var prev = td ? td.previousElementSibling : null;
      if (labelish(prev)) { why = 'table-cell'; lab = norm(prev.innerText || prev.textContent); rank = 6; }
    }
    if (!why) {
      var sib = e.previousElementSibling, hops = 0;
      while (sib && hops < 3 && !why) {
        if (labelish(sib)) { why = 'preceding-text'; lab = norm(sib.innerText || sib.textContent); rank = 7; }
        else if (stopsScan(sib)) break;     // nearer caption/field: anything further back isn't ours
        sib = sib.previousElementSibling; hops++;
      }
    }
    if (!why) {
      // Very common wrapper pattern: the caption is a sibling of an ANCESTOR of the
      // field, e.g. <div><div>Caption</div><div class=group><input></div></div>.
      // Nearer ancestors rank better, so the closest caption wins.
      var anc = e.parentElement, up = 0;
      while (anc && up < 4 && !why) {
        var s = anc.previousElementSibling, hops2 = 0;
        while (s && hops2 < 3 && !why) {
          if (labelish(s)) {
            why = 'ancestor-preceding-text';
            lab = norm(s.innerText || s.textContent);
            rank = 8 + up;
          }
          else if (stopsScan(s)) { up = 99; break; }   // the nearest caption belongs to this field and isn't a match
          s = s.previousElementSibling; hops2++;
        }
        anc = anc.parentElement; up++;
      }
    }
    if (!why) {
      // Two-column grid forms: the caption sits in its own column to the LEFT of the
      // field, on the same row, with no DOM relationship. Compare geometry within a
      // shared ancestor: vertically overlapping, horizontally before the field.
      var fr = e.getBoundingClientRect(), box = e.parentElement, lvl = 0;
      while (box && lvl < 6 && !why) {
        var texts = box.querySelectorAll('label,span,div,p,td,th,dt');
        for (var k = 0; k < texts.length && !why; k++) {
          var tEl = texts[k];
          if (tEl.contains(e) || !labelish(tEl) || !visible(tEl)) continue;
          var tr = tEl.getBoundingClientRect();
          var midY = tr.top + tr.height / 2;
          if (tr.right <= fr.left + 4 && midY >= fr.top - 6 && midY <= fr.bottom + 6 && fr.left - tr.right < 600) {
            why = 'same-row-text'; lab = norm(tEl.innerText || tEl.textContent); rank = 11;
          }
        }
        box = box.parentElement; lvl++;
      }
    }
    if (!why && e.parentElement && match(ownText(e.parentElement))) {
      why = 'parent-text'; lab = norm(ownText(e.parentElement)); rank = 12;
    }
    if (!why && (match(e.name) || match(e.id))) {
      why = 'name-or-id'; lab = norm(e.name || e.id); rank = 13;
    }
    if (!why) continue;

    var r = e.getBoundingClientRect();
    out.push({
      ref: mcpRef(e),
      tag: e.tagName.toLowerCase(),
      type: (e.getAttribute('type') || '').toLowerCase(),
      name: e.name || '',
      id: e.id || '',
      label: lab.slice(0, 120),
      matched_by: why,
      rank: rank,
      selector: cssPath(e),
      value: e.value !== undefined ? String(e.value).slice(0, 120) : '',
      x: Math.round(r.left + r.width / 2),
      y: Math.round(r.top + r.height / 2)
    });
  }

  // Most reliable strategy first, so index 0 is the best-supported guess.
  out.sort(function(a, b){ return a.rank - b.rank; });
  out.forEach(function(o, i){ o.index = i; });
  return JSON.stringify(out);
})()";
        }
    }
}