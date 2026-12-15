using Newtonsoft.Json;
using System.Globalization;

namespace MCP_Browser.Browser
{
    /// <summary>
    /// Builds CSP-safe, Shadow-DOM page scripts that render a cute animated AI cursor
    /// for standard MCP interaction tools (click, type, upload/drop).
    /// Uses only inline styles and the Web Animations API (no &lt;style&gt; tags).
    /// </summary>
    internal static class CursorOverlay
    {
        public const string RootId = "__mcp_cursor_root";

        /// <summary>Temporarily hides the cursor overlay (e.g. while taking a screenshot).</summary>
        public const string HideJs =
            "(function(){var r=document.getElementById('" + RootId + "');if(r)r.style.display='none';})()";

        /// <summary>Restores the cursor overlay after a temporary hide.</summary>
        public const string ShowJs =
            "(function(){var r=document.getElementById('" + RootId + "');if(r)r.style.display='';})()";

        /// <summary>
        /// Returns an async JS expression (for CDP Runtime.evaluate with awaitPromise=true)
        /// that glides the AI cursor from (fromX, fromY) to (toX, toY), plays an action
        /// animation (click / double-click / right-click / type / drop), and resolves
        /// once the tap finishes (~240-420ms glide + ~120ms tap).
        /// </summary>
        public static string BuildAnimateJs(
            double? fromX, double? fromY,
            double toX, double toY,
            string action,
            string label = null,
            int glideMinMs = 420,
            int glideMaxMs = 720,
            int tapMs = 120,
            int idleMs = 9000)
        {
            var inv = CultureInfo.InvariantCulture;
            string fx = fromX.HasValue ? fromX.Value.ToString("0.##", inv) : "null";
            string fy = fromY.HasValue ? fromY.Value.ToString("0.##", inv) : "null";
            string tx = toX.ToString("0.##", inv);
            string ty = toY.ToString("0.##", inv);
            string act = JsonConvert.SerializeObject(action ?? "click");
            string lbl = JsonConvert.SerializeObject(label ?? "");

            return @"(function(){
return new Promise(function(resolve){
try{
  var rootId='" + RootId + @"';
  var host=document.getElementById(rootId);
  var st=window.__mcpCursorState;
  if(!host||!st||!st.wrap){
    if(host&&host.parentNode)host.parentNode.removeChild(host);
    host=document.createElement('div');
    host.id=rootId;
    host.setAttribute('data-mcp-ignore','1');
    host.setAttribute('popover','manual');
    host.style.cssText='position:fixed;inset:0;left:0;top:0;width:0;height:0;margin:0;padding:0;border:0;background:transparent;pointer-events:none;z-index:2147483647;overflow:visible;';
    var sh=host.attachShadow({mode:'closed'});
    var wrap=document.createElement('div');
    wrap.style.cssText='position:fixed;left:0;top:0;pointer-events:none;will-change:transform,opacity;opacity:0;transform:translate3d(-100px,-100px,0);';

    var ns='http://www.w3.org/2000/svg';
    var svg=document.createElementNS(ns,'svg');
    svg.setAttribute('width','30');
    svg.setAttribute('height','30');
    svg.setAttribute('viewBox','0 0 32 32');
    svg.style.cssText='display:block;overflow:visible;filter:drop-shadow(0 3px 6px rgba(30,41,59,0.32));transform-origin:4px 4px;';

    var defs=document.createElementNS(ns,'defs');
    var grad=document.createElementNS(ns,'linearGradient');
    grad.setAttribute('id','mcpG');
    grad.setAttribute('x1','0%');grad.setAttribute('y1','0%');
    grad.setAttribute('x2','100%');grad.setAttribute('y2','100%');
    var s1=document.createElementNS(ns,'stop');
    s1.setAttribute('offset','0%');s1.setAttribute('stop-color','#6366f1');
    var s2=document.createElementNS(ns,'stop');
    s2.setAttribute('offset','100%');s2.setAttribute('stop-color','#38bdf8');
    grad.appendChild(s1);grad.appendChild(s2);defs.appendChild(grad);svg.appendChild(defs);

    var ptr=document.createElementNS(ns,'path');
    ptr.setAttribute('d','M5.2 3.8 C4.3 3.4 3.4 4.2 3.7 5.2 L9.6 25.4 C10.0 26.6 11.6 26.8 12.3 25.8 L16.1 20.1 L22.9 19.6 C24.1 19.5 24.6 18.0 23.7 17.2 L5.2 3.8 Z');
    ptr.setAttribute('fill','url(#mcpG)');
    ptr.setAttribute('stroke','#ffffff');
    ptr.setAttribute('stroke-width','2.2');
    ptr.setAttribute('stroke-linejoin','round');
    svg.appendChild(ptr);

    var spark=document.createElementNS(ns,'path');
    spark.setAttribute('d','M24 4 L25.1 6.9 L28 8 L25.1 9.1 L24 12 L22.9 9.1 L20 8 L22.9 6.9 Z');
    spark.setAttribute('fill','#fde047');
    spark.setAttribute('stroke','#ffffff');
    spark.setAttribute('stroke-width','0.7');
    svg.appendChild(spark);

    var pill=document.createElement('div');
    pill.style.cssText='position:absolute;left:22px;top:22px;padding:2px 7px;border-radius:999px;background:rgba(15,23,42,0.84);color:#f8fafc;font:600 10px/1.3 -apple-system,BlinkMacSystemFont,Segoe UI,sans-serif;letter-spacing:0.03em;white-space:nowrap;box-shadow:0 2px 6px rgba(15,23,42,0.25);opacity:0;';

    wrap.appendChild(svg);
    wrap.appendChild(pill);
    sh.appendChild(wrap);
    (document.documentElement||document.body).appendChild(host);
    st=window.__mcpCursorState={sh:sh,wrap:wrap,svg:svg,pill:pill,x:null,y:null,fadeTimer:null,fadeAnim:null,moveAnim:null,tapAnim:null};
  }

  if(st.fadeTimer){clearTimeout(st.fadeTimer);st.fadeTimer=null;}
  if(st.fadeAnim){try{st.fadeAnim.onfinish=null;st.fadeAnim.cancel();}catch(e){}st.fadeAnim=null;}
  if(st.moveAnim){try{st.moveAnim.onfinish=null;st.moveAnim.cancel();}catch(e){}st.moveAnim=null;}
  if(st.tapAnim){try{st.tapAnim.onfinish=null;st.tapAnim.cancel();}catch(e){}st.tapAnim=null;}
  host.style.display='';
  st.wrap.style.visibility='visible';
  st.wrap.style.opacity='1';
  try{if(host.showPopover){try{host.hidePopover();}catch(e){}host.showPopover();}}catch(e){}

  var toX=" + tx + @",toY=" + ty + @";
  var fromX=" + fx + @",fromY=" + fy + @";
  if(fromX===null||fromY===null){
    if(st.x!==null&&st.y!==null){fromX=st.x;fromY=st.y;}
    else{fromX=Math.max(24,Math.min(innerWidth-24,toX-90));fromY=Math.max(24,Math.min(innerHeight-24,toY-70));}
  }

  var action=" + act + @";
  var label=" + lbl + @";
  var dx=toX-fromX,dy=toY-fromY,dist=Math.hypot(dx,dy);
  var minG=" + glideMinMs.ToString(inv) + @",maxG=" + glideMaxMs.ToString(inv) + @";
  var glideMs=dist<4?Math.min(120,minG):Math.round(Math.min(maxG,Math.max(minG,minG-40+dist*0.4)));

  var nx=-dy/(dist||1),ny=dx/(dist||1);
  var curve=Math.min(36,dist*0.14)*(dx>=0?1:-1);
  var midX=(fromX+toX)/2+nx*curve;
  var midY=(fromY+toY)/2+ny*curve;

  st.wrap.style.opacity='1';
  if(label){
    st.pill.textContent=label;
    st.pill.style.opacity='1';
  }else{
    st.pill.style.opacity='0';
  }

  var tipOffX=-4,tipOffY=-4;
  var moveAnim=st.wrap.animate([
    {transform:'translate3d('+(fromX+tipOffX)+'px,'+(fromY+tipOffY)+'px,0)'},
    {transform:'translate3d('+(midX+tipOffX)+'px,'+(midY+tipOffY)+'px,0)',offset:0.5},
    {transform:'translate3d('+(toX+tipOffX)+'px,'+(toY+tipOffY)+'px,0)'}
  ],{duration:glideMs,easing:'cubic-bezier(0.22,1,0.36,1)',fill:'forwards'});
  st.moveAnim=moveAnim;

  moveAnim.onfinish=function(){
    st.moveAnim=null;
    st.x=toX;st.y=toY;
    st.wrap.style.transform='translate3d('+(toX+tipOffX)+'px,'+(toY+tipOffY)+'px,0)';
    try{moveAnim.cancel();}catch(e){}

    var color=action==='type'?'#10b981':(action==='right'?'#f59e0b':(action==='drop'?'#8b5cf6':'#38bdf8'));
    var rings=action==='dblclick'?2:1;

    for(var i=0;i<rings;i++){
      (function(delay){
        var ring=document.createElement('div');
        ring.style.cssText='position:fixed;left:'+(toX-14)+'px;top:'+(toY-14)+'px;width:28px;height:28px;border-radius:50%;border:2.5px solid '+color+';background:'+color+'22;pointer-events:none;box-sizing:border-box;transform:scale(0.25);opacity:0.95;';
        st.sh.appendChild(ring);
        var ra=ring.animate([
          {transform:'scale(0.25)',opacity:0.95},
          {transform:'scale(1.65)',opacity:0}
        ],{duration:360,delay:delay,easing:'cubic-bezier(0.16,1,0.3,1)',fill:'forwards'});
        ra.onfinish=function(){if(ring.parentNode)ring.parentNode.removeChild(ring);};
      })(i*90);
    }

    var tapMs=" + tapMs.ToString(inv) + @";
    var tapAnim=st.svg.animate([
      {transform:'scale(1)'},
      {transform:'scale(0.8)',offset:0.45},
      {transform:'scale(1)'}
    ],{duration:tapMs,easing:'ease-out'});
    st.tapAnim=tapAnim;

    tapAnim.onfinish=function(){
      st.tapAnim=null;
      st.fadeTimer=setTimeout(function(){
        st.fadeTimer=null;
        try{
          var fa=st.wrap.animate([{opacity:1},{opacity:0}],{duration:500,fill:'forwards'});
          st.fadeAnim=fa;
          fa.onfinish=function(){st.fadeAnim=null;st.wrap.style.opacity='0';try{fa.cancel();}catch(e){}};
        }catch(e){}
      }," + idleMs.ToString(inv) + @");
      resolve('ok');
    };
  };
}catch(e){resolve('err');}
});
})()";
        }
    }
}
