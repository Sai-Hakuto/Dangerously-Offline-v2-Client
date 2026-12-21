import {useEffect,useId,useRef} from "react";
import {type Atlas,type Camera,type Column,type Layer,type Lod,type Raster,type Star,LIVE_COLOR,ORIGIN,PICK,SECTOR,SPAN_MAX,SPAN_MIN,anchored,axes,
 buildDensity,clearRaster,columnLabel,lodOf,lookFor,makeRaster,moveCamera,planeAxes,ramp,rasterize,sectorColumns,sectorIndex,
 sectorLabel,sectorOf,sectorStart,toWorld} from "./galaxyIndex";

// Addresses are native 64-bit decimals. Keep them out of JS Number, including key lookups.
export type {Star,Camera};
export {axes,moveCamera};
// Event marks are diamonds / rings; live systems (shape set) are squares (own colony), dashed squares (under construction) or triangles (NPC
// change) up close, and per-sector count badges at galaxy and sector zoom.
export type Mark={star:Star,color:string,shape?:"square"|"dashed"|"triangle"|"front"|"survey";label?:string};
export const palette=["#ffb55a","#6bddfb","#f66388","#be8fff","#6fdba0","#ff9092","#68a2ff","#d9c575","#df7350","#e484c7","#91d46a","#8babe7"];
export const blocColor=(name:string)=>({Empire:"#abb8ff",Federation:"#f58281",Alliance:"#72e1a2",Independent:"#f2c77c"} as Record<string,string>)[name]??"#7490ae";
export const starName=(s:Star)=>s[1]||s[0];

// Canvas text cannot read CSS variables: the launcher's fonts (fonts.css) with system fallbacks for the standalone export.
const HUD="#ff7a1a",INK="#e9edf6",SUB="#b3bacb",HALO="#05060b";
const MONO='"JetBrains Mono","Cascadia Mono",Consolas,monospace',SANS='Onest,"Segoe UI",system-ui,sans-serif',DISPLAY='Unbounded,Onest,"Segoe UI",sans-serif';
// Public galactic coordinates (identical to the catalogue rows), drawn even when a filter hides the system.
const LANDMARKS:{en:string,ru:string,at:[number,number,number]}[]=[{en:"Sol",ru:"Солнце",at:[0,0,0]},
 {en:"Colonia",ru:"Колония",at:[-9530.5,-910.28125,19808.125]},{en:"Sagittarius A*",ru:"Стрелец A*",at:[25.21875,-20.90625,25899.96875]}];
const LOD_NAMES:Record<Lod,[string,string]>={galaxy:["Галактика","Galaxy"],sector:["Сектора","Sectors"],local:["Окрестности","Local"],close:["Вблизи","Close"]};
// Haze is full below a 56 px sector and gone once a sector is 1500 px wide.
const LOD_HAZE_FULL=56,LOD_HAZE_OFF=1500;
const LIVE_ICONS=600;
const css=(c:number,a=1)=>`rgba(${(c>>16)&255},${(c>>8)&255},${c&255},${a})`;

type Props={atlas:Atlas;layer:Layer;plane:number;selected:Star|null;camera:Camera;home:Camera;
 onCamera:(c:Camera)=>void;onSelect:(s:Star)=>void;marks:Mark[];ru:boolean};
type Pick={slot:number,count:number,x:number,y:number,label?:string};
type Engine={request:(c:Camera)=>void;snapNext:()=>void;kick:()=>void;dispose:()=>void};

function niceUnit(ly:number){const p=10**Math.floor(Math.log10(ly)),m=ly/p;return (m>=5?5:m>=2?2:1)*p}

// Owns the displayed camera and the frame loop, so panning never re-renders React. The parent's camera is a request the canvas eases to;
// user interaction targets go back through onCamera.
function createEngine(el:HTMLCanvasElement,tip:HTMLDivElement,hud:HTMLDivElement,status:HTMLDivElement,props:{current:Props}):Engine{
 const ctx=el.getContext("2d")!,stars=document.createElement("canvas"),sctx=stars.getContext("2d")!;
 const motion=window.matchMedia?.("(prefers-reduced-motion: reduce)");
 const frontPicks:Pick[]=[];
 let live:Camera={...props.current.camera},target:Camera={...live},anchor:{wx:number,wy:number,sx:number,sy:number}|null=null;
 let reported:Camera|null=null,snap=false,raf=0,last=0,paints=0,hover:Pick|null=null,lod:Lod="local";
 let raster:Raster|null=null,image:ImageData|null=null,lastBox:[number,number,number,number]=[0,0,-1,-1];
 let density:{key:unknown[],canvas:HTMLCanvasElement,bloom:HTMLCanvasElement,u0:number,v1:number,cell:number}|null=null;
 let columns:{key:unknown[],map:Map<number,Column>}|null=null;
 let drag:{x:number,y:number,c:Camera,moved:boolean}|null=null,disposed=false,clickTimer=0;
 const same=(a:unknown[],b:unknown[])=>a.length===b.length&&a.every((v,i)=>v===b[i]);
 const size=()=>({w:el.clientWidth,h:el.clientHeight});
 const report=(c:Camera)=>{reported={x:c.x,y:c.y,span:c.span};props.current.onCamera(reported)};
 const reduced=()=>!!motion?.matches;
 // Screen boxes of the DOM overlays on the map (HUD block, zoom tools, event key, status strip), padded by 6 px: no canvas labels,
 // rings or markers there. Measured each frame, so the boxes follow the launcher's layout and font size.
 function zones(){
  const r0=el.getBoundingClientRect(),host=el.closest(".gd-map")??el.parentElement,out:number[][]=[];
  const overlays:Element[]=[hud,status,...(host?Array.from(host.querySelectorAll(".gd-tools,.gd-key")):[])];
  for(const o of overlays){
   const b=o.getBoundingClientRect();if(!b.width||!b.height)continue;
   out.push([b.left-r0.left-6,b.top-r0.top-6,b.right-r0.left+6,b.bottom-r0.top+6])
  }
  return out
 }

 // Density and sector aggregates are rebuilt in their own tasks (each well under 50 ms) and appear on the next frame.
 const timers:Record<string,number>={};
 function later(name:string,build:()=>void){
  if(timers[name])return;
  timers[name]=window.setTimeout(()=>{delete timers[name];build();kick()},0)
 }
 function getDensity(){
  const {atlas,layer,plane}=props.current,key=[atlas,layer,plane];
  if(density&&same(density.key,key))return density;
  later("density",()=>{
   const {atlas,layer,plane}=props.current,t0=performance.now(),d=buildDensity(atlas,layer,plane),c=document.createElement("canvas");
   c.width=d.w;c.height=d.h;c.getContext("2d")!.putImageData(new ImageData(d.rgba,d.w,d.h),0,0);
   // A 1/6 copy, drawn smoothed and enlarged, blooms into the wide galactic glow.
   const bloom=document.createElement("canvas"),bx=bloom.getContext("2d")!;bloom.width=Math.ceil(d.w/6);bloom.height=Math.ceil(d.h/6);
   bx.imageSmoothingQuality="high";bx.drawImage(c,0,0,bloom.width,bloom.height);
   el.dataset.densityMs=(performance.now()-t0).toFixed(1);
   density={key:[atlas,layer,plane],canvas:c,bloom,u0:d.u0,v1:d.v1,cell:d.cell}
  });
  // While a filter change rebuilds, the previous glow of the same projection stays (no flicker during replay playback).
  return density?.key[2]===plane?density:null
 }
 function getColumns(){
  const {atlas,layer,plane}=props.current,key=[atlas,layer,plane];
  if(columns&&same(columns.key,key))return columns.map;
  later("columns",()=>{
   const {atlas,layer,plane}=props.current,t0=performance.now(),map=sectorColumns(atlas,layer,plane);
   el.dataset.columnsMs=(performance.now()-t0).toFixed(1);
   columns={key:[atlas,layer,plane],map}
  });
  return columns?.key[2]===plane?columns.map:null
 }

 function step(dt:number){
  if(reduced()){live={...target};anchor=null;return false}
  const f=1-Math.exp(-dt/95),ls=Math.log(live.span),lt=Math.log(target.span),span=Math.exp(ls+(lt-ls)*f);
  const {w,h}=size();
  if(anchor&&w)live=anchored(anchor.wx,anchor.wy,anchor.sx,anchor.sy,w,h,span);
  else live={span,x:live.x+(target.x-live.x)*f,y:live.y+(target.y-live.y)*f};
  const done=Math.abs(lt-Math.log(live.span))<.002&&Math.hypot(target.x-live.x,target.y-live.y)<live.span*.0005;
  if(done){live={...target};anchor=null}
  return !done
 }
 function tick(now:number){
  raf=0;const dt=last?Math.min(64,now-last):16;last=now;
  const moving=step(dt);paint();
  if(moving)raf=requestAnimationFrame(tick);else last=0
 }
 function kick(){if(!raf&&!disposed)raf=requestAnimationFrame(tick)}
 function aim(c:Camera,at?:{wx:number,wy:number,sx:number,sy:number}){
  target={x:c.x,y:c.y,span:Math.min(SPAN_MAX,Math.max(SPAN_MIN,c.span))};anchor=at??null;kick()
 }

 function paint(){
  const t0=performance.now(),{w,h}=size();
  if(!w||!h)return;
  const {atlas,layer,plane,selected,marks,ru}=props.current,d=Math.min(2,window.devicePixelRatio||1);
  if(el.width!==Math.round(w*d)||el.height!==Math.round(h*d)){el.width=Math.round(w*d);el.height=Math.round(h*d)}
  if(!raster||raster.w!==w||raster.h!==h){
   stars.width=w;stars.height=h;image=new ImageData(w,h);raster=makeRaster(w,h,new Uint32Array(image.data.buffer));lastBox=[0,0,w-1,h-1]
  }
  ctx.setTransform(d,0,0,d,0,0);ctx.clearRect(0,0,w,h);
  const cam=live,k=w/cam.span,sp=SECTOR*k,[a,b]=planeAxes[plane],ox=w/2-cam.x*k,oy=h/2+cam.y*k,coords=[atlas.x,atlas.y,atlas.z];
  const sx=(u:number)=>ox+u*k,sy=(v:number)=>oy-v*k,fmt=(n:number)=>n.toLocaleString(ru?"ru-RU":"en-US");
  lod=lodOf(cam.span,w);
  const u0=cam.x-w/2/k,u1=cam.x+w/2/k,v0=cam.y-h/2/k,v1=cam.y+h/2/k;
  // 1. Galactic glow from the star density itself.
  const haze=1-ramp(sp,LOD_HAZE_FULL,LOD_HAZE_OFF);
  if(haze>.01){
   const g=getDensity();
   if(g){
    // Screen, not add: overlapping glow layers brighten towards their own hue but never clip the dense core to flat white.
    ctx.globalCompositeOperation="screen";ctx.globalAlpha=haze*.95*(1-.5*ramp(sp,30,140));ctx.imageSmoothingEnabled=true;
    const gx=sx(g.u0),gy=sy(g.v1),gw=g.canvas.width*g.cell*k,gh=g.canvas.height*g.cell*k;
    ctx.drawImage(g.canvas,gx,gy,gw,gh);
    const glow=1-ramp(sp,24,160);
    if(glow>.01){ctx.globalAlpha=glow;ctx.drawImage(g.bloom,gx,gy,g.bloom.width*6*g.cell*k,g.bloom.height*6*g.cell*k);ctx.drawImage(g.bloom,gx,gy,g.bloom.width*6*g.cell*k,g.bloom.height*6*g.cell*k)}
    ctx.globalAlpha=1;ctx.globalCompositeOperation="source-over"
   }
  }
  // 2. Holographic grid: sector walls plus boxel subdivisions (1280 / 2^m ly, down to the 10 ly cells of mass code a).
  const lines=(stepLy:number,stroke:string,width:number)=>{
   ctx.strokeStyle=stroke;ctx.lineWidth=width;ctx.beginPath();
   for(let n=Math.ceil((u0+ORIGIN[a])/stepLy);n*stepLy-ORIGIN[a]<=u1;n++){const x=Math.round(sx(n*stepLy-ORIGIN[a]))+.5;ctx.moveTo(x,0);ctx.lineTo(x,h)}
   for(let n=Math.ceil((v0+ORIGIN[b])/stepLy);n*stepLy-ORIGIN[b]<=v1;n++){const y=Math.round(sy(n*stepLy-ORIGIN[b]))+.5;ctx.moveTo(0,y);ctx.lineTo(w,y)}
   ctx.stroke()
  };
  const m=Math.min(7,Math.floor(Math.log2(sp/48)));
  if(m>=1){const f=ramp(SECTOR/2**m*k,48,96);lines(SECTOR/2**m,`rgba(140,175,215,${.05+.05*f})`,1);if(m<7)lines(SECTOR/2**(m-1),"rgba(140,175,215,.08)",1)}
  if(sp>=8)lines(SECTOR,css(0xff7a1a,lod==="galaxy"?.06+.12*ramp(sp,8,56):lod==="sector"?.3:.22),1);
  // 3. Sector columns: tint by the leading controller, then counts.
  const labelA=ramp(sp,70,130)*(1-ramp(sp,650,900));
  const cols:Column[]=[];
  if(sp>=40){
   for(const c of getColumns()?.values()??[]){
    const l=sx(sectorStart(c.u,a)),t=sy(sectorStart(c.v,b)+SECTOR);
    if(l>w||t>h||l+sp<0||t+sp<0)continue;
    cols.push(c);
    const lead=c.shares[0];
    if(lead&&lod!=="close"){ctx.fillStyle=css(lead[0],(.03+.09*lead[1]/Math.max(1,c.populated))*Math.min(1,c.populated/20+.3));ctx.fillRect(l,t,sp,sp)}
   }
  }
  // 4. Stars.
  const look=lookFor(k),visible=rasterize(atlas,layer,plane,cam,raster,look),box=raster.box;
  const ux=Math.min(box[0],lastBox[0]),uy=Math.min(box[1],lastBox[1]),vx=Math.max(box[2],lastBox[2]),vy=Math.max(box[3],lastBox[3]);
  if(vx>=ux&&vy>=uy)sctx.putImageData(image!,0,0,ux,uy,vx-ux+1,vy-uy+1);
  lastBox=box;clearRaster(raster);
  ctx.globalCompositeOperation="screen";ctx.imageSmoothingEnabled=d%1!==0;ctx.drawImage(stars,0,0,w,h);ctx.globalCompositeOperation="source-over";
  // Screen areas under the DOM overlays: no canvas text, rings or markers.
  const reserved=zones();
  const free=(x0:number,y0:number,x1:number,y1:number)=>!reserved.some(r=>x0<r[2]&&x1>r[0]&&y0<r[3]&&y1>r[1]);
  const hit=(x0:number,y0:number,x1:number,y1:number)=>boxes.some(r=>x0<r[2]&&x1>r[0]&&y0<r[3]&&y1>r[1]);
  // The selection's label (name and sector on a dark plate) is placed and reserved before any other text: right of the reticle,
  // or left of it when the right side runs off the map or under an overlay.
  const chosen=selected?atlas.slot.get(selected):undefined,boxes:number[][]=[];
  let tag:{x:number,y:number,w:number,name:string,sector:string}|null=null;
  const sel=chosen!==undefined?{x:sx(coords[a][chosen]),y:sy(coords[b][chosen])}:null;
  if(sel&&sel.x>-11&&sel.x<w+11&&sel.y>-11&&sel.y<h+11){
   const s=selected!,name=starName(s),sector=sectorLabel(sectorOf(s[2],s[3],s[4]));
   ctx.font=`600 13px ${SANS}`;const nw=ctx.measureText(name).width;ctx.font=`10.5px ${MONO}`;
   const tw=Math.ceil(Math.max(nw,ctx.measureText(sector).width))+14,y=Math.max(14,Math.min(sel.y,h-22));
   let lx=sel.x+15;if(lx+tw>w-4||!free(lx,y-13,lx+tw,y+21))lx=sel.x-15-tw;
   lx=Math.max(4,Math.min(lx,w-4-tw));
   boxes.push([Math.min(sel.x-13,lx),Math.min(sel.y,y)-14,Math.max(sel.x+13,lx+tw),Math.max(sel.y,y)+22]);
   if(free(lx,y-13,lx+tw,y+21))tag={x:lx,y,w:tw,name,sector}
  }
  // 5. Sector labels over the stars, on a dark plate, inside the on-screen part of the cell: moved below an overlay when the cell has
  // room, skipped when the visible cell is narrower than the label.
  if(labelA>.02&&lod!=="close"&&sp>=90){
   ctx.globalAlpha=labelA;
   for(const c of cols){
    const l=sx(sectorStart(c.u,a)),t=sy(sectorStart(c.v,b)+SECTOR),right=Math.min(l+sp,w),bottom=Math.min(t+sp,h),x=Math.max(l,0)+8;
    const fresh=c.live?" · ✦"+fmt(c.live):"";
    const full=fmt(c.count)+(ru?" сист. · ":" sys · ")+fmt(c.populated)+(ru?" насел.":" pop.")+fresh,short=fmt(c.count)+" · "+fmt(c.populated)+fresh;
    ctx.font=`10.5px ${MONO}`;
    // The ✦ count is dropped before the label itself when the cell is narrow: the live badge (7b) still shows it.
    const room=right-x-8,plain=fmt(c.count)+" · "+fmt(c.populated);
    const line=[full,short,plain].find(s=>ctx.measureText(s).width<=room-12)??plain,tw=Math.max(ctx.measureText(line).width,ctx.measureText(columnLabel(plane,c.u,c.v)).width+8);
    if(tw+12>room)continue;
    let y=Math.max(t,0)+8;
    for(const r of reserved)if(x-4<r[2]&&x+tw+8>r[0]&&y<r[3]&&y+34>r[1])y=r[3]+6;
    if(y+34>bottom-4||!free(x-4,y,x+tw+8,y+34)||hit(x-4,y,x+tw+8,y+34))continue;
    ctx.fillStyle="rgba(6,5,11,.72)";ctx.fillRect(x-4,y,tw+12,c.populated?34:28);
    ctx.fillStyle=HUD;ctx.fillRect(x-4,y,2,c.populated?34:28);
    ctx.font=`600 11px ${MONO}`;ctx.fillText(columnLabel(plane,c.u,c.v),x+3,y+12);
    ctx.font=`10.5px ${MONO}`;ctx.fillStyle=SUB;ctx.fillText(line,x+3,y+24);
    const bar=Math.min(tw,140);let at=x+3;
    if(c.populated)for(const [colour,n] of c.shares){const wd=bar*n/c.populated;ctx.fillStyle=css(colour,.95);ctx.fillRect(at,y+28,Math.max(1,wd-1),3);at+=wd}
   }
   ctx.globalAlpha=1
  }
  // 6. Close view: rings in the controlling Power or bloc colour.
  const cellsBest=raster.best,cellsCount=raster.cnt,rings=ramp(10*k,22,40);
  const posOf=(i:number)=>({x:sx(coords[a][i]),y:sy(coords[b][i])});
  if(rings>.02){
   ctx.lineWidth=1.1;ctx.globalAlpha=rings*.8;
   for(let c=0;c<cellsBest.length;c++){
    const i=cellsBest[c]-1;if(i<0||layer.ctrl[i]<0)continue;
    const p=posOf(i);if(!free(p.x-5,p.y-5,p.x+5,p.y+5))continue;
    ctx.strokeStyle=css(layer.ctrl[i]);ctx.beginPath();ctx.arc(p.x,p.y,4,0,Math.PI*2);ctx.stroke()
   }
   ctx.globalAlpha=1
  }
  // 7. Event markers at every zoom level; live systems one by one from the local view in (at most LIVE_ICONS on screen).
  const wide=lod==="galaxy"||lod==="sector";
  let icons=0;
  frontPicks.length=0;
  for(const mk of marks){
   if(mk.shape&&mk.shape!=="front"&&((wide&&mk.shape!=="survey")||icons>=LIVE_ICONS))continue;
   const i=atlas.slot.get(mk.star);if(i===undefined)continue;
   const p=posOf(i);if(p.x<-8||p.x>w+8||p.y<-8||p.y>h+8||!free(p.x-7,p.y-7,p.x+7,p.y+7))continue;
   ctx.strokeStyle=mk.color;ctx.fillStyle=mk.color;ctx.lineWidth=1.6;ctx.beginPath();
   if(mk.shape==="front"){
    // AX fronts remain individually selectable in dense clusters, even when a nearby port is brighter.
    frontPicks.push({slot:i,count:1,x:p.x,y:p.y,label:mk.label});
    const radius=wide?6:9;
    for(let j=0;j<6;j++){
     const angle=j*Math.PI/3;
     ctx.lineTo(p.x+radius*Math.cos(angle),p.y+radius*Math.sin(angle))
    }
    ctx.closePath();ctx.fillStyle=HALO;ctx.globalAlpha=.8;ctx.fill();ctx.globalAlpha=1;ctx.stroke();
    ctx.fillStyle=mk.color;ctx.beginPath();ctx.arc(p.x,p.y,wide?2:3,0,Math.PI*2);ctx.fill()
   }
   else if(mk.shape){
    icons++;
    if(mk.shape==="survey"){const r=wide?3:5;ctx.moveTo(p.x,p.y-r);ctx.lineTo(p.x,p.y+r);ctx.moveTo(p.x-r,p.y);ctx.lineTo(p.x+r,p.y);ctx.stroke()}
    else if(mk.shape==="triangle"){ctx.moveTo(p.x,p.y-7.5);ctx.lineTo(p.x+6.5,p.y+4.5);ctx.lineTo(p.x-6.5,p.y+4.5);ctx.closePath();ctx.stroke()}
    else{
     if(mk.shape==="dashed")ctx.setLineDash([3,2]);
     ctx.rect(p.x-6,p.y-6,12,12);ctx.stroke();ctx.setLineDash([]);
     if(mk.shape==="square"){ctx.globalAlpha=.35;ctx.fillRect(p.x-6,p.y-6,12,12);ctx.globalAlpha=1}
    }
   }
   else if(wide){ctx.moveTo(p.x,p.y-5);ctx.lineTo(p.x+5,p.y);ctx.lineTo(p.x,p.y+5);ctx.lineTo(p.x-5,p.y);ctx.closePath();ctx.globalAlpha=.85;ctx.fill();ctx.globalAlpha=1}
   else{ctx.arc(p.x,p.y,6.5,0,Math.PI*2);ctx.stroke()}
  }
  // 7b. Galaxy and sector view: one badge per sector column with live systems (at their mean position), the count beside it; own colonies
  // colour the badge. Drawn whatever the sector size, so a single new colony stays findable from the whole-galaxy view.
  // Columns closer than a badge on screen are summed into one badge (columns with own colonies first, then the largest count), and a badge is
  // moved off the selection's label instead of hiding under it.
  if(wide&&layer.lives>0){
   ctx.font=`600 10.5px ${MONO}`;
   const groups:{x:number,y:number,live:number,mine:number}[]=[];
   const order=[...getColumns()?.values()??[]].filter(c=>c.live>0).sort((p,q)=>q.mine-p.mine||q.live-p.live);
   for(const c of order){
    const x=sx(c.lu),y=sy(c.lv);if(x<-12||x>w+12||y<-12||y>h+12)continue;
    const near=groups.find(g=>Math.abs(g.x-x)<34&&Math.abs(g.y-y)<18);
    if(near){near.live+=c.live;near.mine+=c.mine}else groups.push({x,y,live:c.live,mine:c.mine})
   }
   const placed:number[][]=[];
   const clear=(x0:number,y0:number,x1:number,y1:number)=>free(x0,y0,x1,y1)&&!hit(x0,y0,x1,y1)&&!placed.some(r=>x0<r[2]&&x1>r[0]&&y0<r[3]&&y1>r[1]);
   for(const g of groups){
    const label=fmt(g.live),lw=ctx.measureText(label).width,bw=22+lw;
    const spot=[[0,0],[0,-20],[0,20],[-bw-4,0],[0,-40],[0,40]].map(([dx,dy])=>[g.x+dx,g.y+dy]).find(([x,y])=>clear(x-8,y-8,x-8+bw,y+8));
    if(!spot)continue;
    const [x,y]=spot,colour=g.mine?LIVE_COLOR.mine:LIVE_COLOR.npc;placed.push([x-8,y-8,x-8+bw,y+8]);
    if(x!==g.x||y!==g.y){ctx.strokeStyle=colour;ctx.globalAlpha=.6;ctx.lineWidth=1;ctx.beginPath();ctx.moveTo(g.x,g.y);ctx.lineTo(x,y);ctx.stroke();ctx.globalAlpha=1}
    ctx.fillStyle="rgba(6,5,11,.78)";ctx.fillRect(x-8,y-8,bw,16);
    ctx.strokeStyle=colour;ctx.lineWidth=1.4;ctx.strokeRect(x-5.5,y-5.5,11,11);
    if(g.mine){ctx.globalAlpha=.45;ctx.fillStyle=colour;ctx.fillRect(x-5.5,y-5.5,11,11);ctx.globalAlpha=1}
    ctx.fillStyle=colour;ctx.fillText(label,x+9,y+4)
   }
   boxes.push(...placed)
  }
  // 8. Names: the most populated systems (best of each pick cell), more of them up close.
  const nameA=ramp(sp,900,1400);
  if(nameA>.02){
   const close=lod==="close",picks:number[]=[];
   for(let c=0;c<cellsBest.length;c++){const i=cellsBest[c]-1;if(i>=0&&i!==chosen&&(close?atlas.pop[i]>0||cellsCount[c]===1:atlas.pop[i]>0))picks.push(i)}
   picks.sort((p,q)=>atlas.pop[q]-atlas.pop[p]);
   const budget=Math.min(close?60:18,Math.ceil(w*h/(close?12000:30000)));let drawn=0;
   ctx.font=`11.5px ${SANS}`;ctx.lineJoin="round";ctx.globalAlpha=nameA;
   for(const i of picks){
    if(drawn>=budget)break;
    const p=posOf(i),name=starName(atlas.rows[i]),tw=ctx.measureText(name).width,x=p.x+7,y=p.y+4;
    if(x+tw>w-4||y<14||y>h-4||!free(x-2,y-12,x+tw+2,y+4)||hit(x-6,y-13,x+tw+6,y+5))continue;
    boxes.push([x,y-11,x+tw,y+3]);drawn++;
    ctx.lineWidth=3;ctx.strokeStyle=HALO;ctx.strokeText(name,x,y);ctx.fillStyle=atlas.pop[i]>0?INK:SUB;ctx.fillText(name,x,y)
   }
   ctx.globalAlpha=1
  }
  // 9. Landmarks at galaxy and sector scale.
  const markA=1-ramp(sp,900,1600);
  if(markA>.02){
   ctx.globalAlpha=markA;ctx.font=`600 10px ${DISPLAY}`;
   for(const lm of LANDMARKS){
    const x=sx(lm.at[a]),y=sy(lm.at[b]);if(x<-20||x>w+20||y<-20||y>h+20)continue;
    ctx.strokeStyle=HUD;ctx.lineWidth=1.3;ctx.beginPath();ctx.moveTo(x,y-6);ctx.lineTo(x+6,y);ctx.lineTo(x,y+6);ctx.lineTo(x-6,y);ctx.closePath();ctx.stroke();
    ctx.fillStyle="#fff3dc";ctx.fillRect(x-1,y-1,2,2);
    const label=(ru?lm.ru:lm.en).toUpperCase(),lw=ctx.measureText(label).width;
    if(hit(x+10,y-16,x+10+lw,y-4)||!free(x+10,y-16,x+10+lw,y-4))continue;
    ctx.lineWidth=3;ctx.strokeStyle=HALO;ctx.strokeText(label,x+10,y-7);ctx.fillStyle="#ffd9b0";ctx.fillText(label,x+10,y-7)
   }
   ctx.globalAlpha=1
  }
  // 10. Hover ring and selection reticle.
  if(hover&&atlas.rows[hover.slot]!==selected){
   const p=posOf(hover.slot);ctx.strokeStyle="rgba(255,255,255,.85)";ctx.lineWidth=1;ctx.beginPath();ctx.arc(p.x,p.y,hover.count>1?9:7,0,Math.PI*2);ctx.stroke()
  }
  if(chosen!==undefined){
   const p=posOf(chosen),r=11,c=5;
   if(p.x>-r&&p.x<w+r&&p.y>-r&&p.y<h+r){
    ctx.strokeStyle=HUD;ctx.lineWidth=1.6;ctx.beginPath();
    for(const [dx,dy] of [[-1,-1],[1,-1],[1,1],[-1,1]]){ctx.moveTo(p.x+dx*r,p.y+dy*(r-c));ctx.lineTo(p.x+dx*r,p.y+dy*r);ctx.lineTo(p.x+dx*(r-c),p.y+dy*r)}
    ctx.stroke();ctx.fillStyle="#fff";ctx.beginPath();ctx.arc(p.x,p.y,1.8,0,Math.PI*2);ctx.fill()
   }
   if(tag){
    const {x,y}=tag,edge=x>p.x?x:x+tag.w-2;
    ctx.fillStyle="rgba(6,5,11,.88)";ctx.fillRect(x,y-13,tag.w,34);ctx.fillStyle=HUD;ctx.fillRect(edge,y-13,2,34);
    ctx.font=`600 13px ${SANS}`;ctx.fillStyle="#fff";ctx.fillText(tag.name,x+7,y+1);
    ctx.font=`10.5px ${MONO}`;ctx.fillStyle=HUD;ctx.fillText(tag.sector,x+7,y+15)
   }
  }
  // HUD: sector column under the camera, position, zoom level; in-view count and scale bar.
  const names="XYZ",unit=niceUnit(110/k);
  const [title,pos,zoom]=hud.children as unknown as HTMLElement[];
  title.textContent=(ru?"Сектор ":"Sector ")+columnLabel(plane,sectorIndex(cam.x,a),sectorIndex(cam.y,b));
  pos.textContent=`${names[a]} ${fmt(Math.round(cam.x))} · ${names[b]} ${fmt(Math.round(cam.y))}`;
  zoom.textContent=`${LOD_NAMES[lod][ru?0:1]} · ${fmt(Math.round(cam.span))} ${ru?"св. л.":"ly"}`;
  const [count,scale]=status.children as unknown as HTMLElement[];
  count.textContent=fmt(visible)+" "+(ru?"систем в кадре":"in view");
  (scale.firstElementChild as HTMLElement).style.width=Math.round(unit*k)+"px";
  (scale.lastElementChild as HTMLElement).textContent=fmt(+unit.toPrecision(3))+(ru?" св. л.":" ly");
  paints++;
  el.dataset.atlasMs=String(atlas.ms);el.dataset.layerMs=String(layer.ms);el.dataset.lod=lod;el.dataset.span=cam.span.toFixed(1);el.dataset.visible=String(visible);
  el.dataset.paintMs=(performance.now()-t0).toFixed(2);el.dataset.paints=String(paints)
 }

 function near(x:number,y:number):Pick|null{
  if(!raster)return null;
  const {atlas,plane}=props.current,[a,b]=planeAxes[plane],c=[atlas.x,atlas.y,atlas.z],k=size().w/live.span,{w,h}=size();
  const cx=Math.floor(x/PICK),cy=Math.floor(y/PICK);let best:Pick|null=null,dist=13*13;
  for(const front of frontPicks){
   const d=(front.x-x)**2+(front.y-y)**2;
   if(d<dist&&d<=81&&props.current.layer.mask[front.slot]){dist=d;best=front}
  }
  if(best)return best;
  for(let j=cy-1;j<=cy+1;j++)for(let i=cx-1;i<=cx+1;i++){
   if(i<0||j<0||i>=raster.cw||j>=raster.ch)continue;
   const cell=j*raster.cw+i,s=raster.best[cell]-1;if(s<0)continue;
   const px=w/2+(c[a][s]-live.x)*k,py=h/2-(c[b][s]-live.y)*k,dd=(px-x)**2+(py-y)**2;
   if(dd<dist){dist=dd;best={slot:s,count:raster.cnt[cell],x:px,y:py}}
  }
  return best
 }
 function showTip(p:Pick|null,x:number,y:number){
  const {atlas,plane,ru}=props.current,[title,sub]=tip.children as unknown as HTMLElement[];
  const [a,b]=planeAxes[plane],{w}=size(),world=toWorld(live,w,size().h,x,y);
  if(!p&&(lod==="galaxy"||lod==="sector")){
   const u=sectorIndex(world.x,a),v=sectorIndex(world.y,b),col=getColumns()?.get(u*4096+v);
   if(!col){tip.hidden=true;return}
   title.textContent=(ru?"Сектор ":"Sector ")+columnLabel(plane,u,v);
   sub.textContent=col.count.toLocaleString(ru?"ru-RU":"en-US")+(ru?" систем":" systems")+(col.live?(ru?" · новых и изменённых ":" · new or changed ")+col.live:"")
    +(ru?" · двойной щелчок — открыть":" · double-click to open")
  }else if(p){
   const s=atlas.rows[p.slot],cluster=p.count>1&&lod!=="close";
   title.textContent=cluster?p.count+(ru?" систем · приблизить":" systems · zoom in"):starName(s);
   sub.textContent=p.label??((cluster?starName(s)+" · ":"")+sectorLabel(sectorOf(s[2],s[3],s[4]))+(s[6]>0?" · "+s[6].toLocaleString(ru?"ru-RU":"en-US"):""))
  }else{tip.hidden=true;return}
  tip.hidden=false;
  tip.style.left=Math.max(0,Math.min(w-230,(p?p.x:x)+14))+"px";tip.style.top=Math.max(0,(p?p.y:y)-46)+"px"
 }
 const local=(e:MouseEvent)=>{const r=el.getBoundingClientRect();return {x:e.clientX-r.left,y:e.clientY-r.top}};

 const onWheel=(e:WheelEvent)=>{
  e.preventDefault();
  const {x,y}=local(e),{w,h}=size(),dy=e.deltaY*(e.deltaMode===1?33:e.deltaMode===2?h:1);
  const world=toWorld(live,w,h,x,y),span=Math.min(SPAN_MAX,Math.max(SPAN_MIN,target.span*Math.exp(Math.max(-1,Math.min(1,dy*.0025)))));
  const next=anchored(world.x,world.y,x,y,w,h,span);aim(next,{wx:world.x,wy:world.y,sx:x,sy:y});report(next)
 };
 const onDown=(e:PointerEvent)=>{
  if(e.button!==0)return;
  // Grabbing the map stops an ease where it is; the parent learns the new camera so its buttons start from here.
  const easing=raf!==0;
  el.setPointerCapture(e.pointerId);drag={x:e.clientX,y:e.clientY,c:{...live},moved:false};target={...live};anchor=null;tip.hidden=true;
  if(easing)report(live)
 };
 const onMove=(e:PointerEvent)=>{
  const {x,y}=local(e);
  if(drag){
   if(Math.hypot(e.clientX-drag.x,e.clientY-drag.y)>4)drag.moved=true;
   if(!drag.moved)return;
   const n=drag.c.span/size().w;live={x:drag.c.x-(e.clientX-drag.x)*n,y:drag.c.y+(e.clientY-drag.y)*n,span:drag.c.span};target={...live};kick();return
  }
  const p=near(x,y);
  if((p?.slot??-1)!==(hover?.slot??-1)){hover=p;kick()}
  showTip(p,x,y)
 };
 const onUp=(e:PointerEvent)=>{
  const d=drag;drag=null;if(!d)return;
  if(d.moved){report(live);return}
  const {x,y}=local(e),p=near(x,y);if(!p)return;
  const {atlas,plane}=props.current,[a,b]=planeAxes[plane],c=[atlas.x,atlas.y,atlas.z];
  if(p.count>1&&lod!=="close"&&live.span>SPAN_MIN){
   // A cluster zoom waits out the double-click interval so a double-click (onDouble cancels it) can open the sector instead.
   const next={x:c[a][p.slot],y:c[b][p.slot],span:Math.max(SPAN_MIN,live.span*.32)};
   clearTimeout(clickTimer);clickTimer=window.setTimeout(()=>{clickTimer=0;aim(next);report(next)},250)
  }
  else props.current.onSelect(atlas.rows[p.slot])
 };
 const onCancel=()=>{if(drag?.moved)report(live);drag=null};
 const onLeave=()=>{tip.hidden=true;if(hover){hover=null;kick()}};
 const onDouble=(e:MouseEvent)=>{
  clearTimeout(clickTimer);clickTimer=0;
  const {x,y}=local(e),{w,h}=size(),world=toWorld(live,w,h,x,y),[a,b]=planeAxes[props.current.plane];
  let next:Camera;
  // Galaxy or sector view: frame the sector under the cursor; once it is framed, or closer in, zoom 3x at the cursor.
  const framing=SECTOR*1.15*Math.max(1,w/h);
  if((lod==="galaxy"||lod==="sector")&&target.span>framing*1.2){
   const u=sectorIndex(world.x,a),v=sectorIndex(world.y,b);
   next={x:sectorStart(u,a)+SECTOR/2,y:sectorStart(v,b)+SECTOR/2,span:framing};aim(next)
  }else{next=anchored(world.x,world.y,x,y,w,h,Math.max(SPAN_MIN,target.span/3));aim(next,{wx:world.x,wy:world.y,sx:x,sy:y})}
  report(next)
 };
 const onKey=(e:KeyboardEvent)=>{
  if(e.ctrlKey||e.metaKey||e.altKey)return;   // browser zoom, history and other shortcuts stay with the WebView
  const t=target,pan=t.span*.2;let next:Camera|null=null;
  switch(e.key){
   case "+":case "=":next=moveCamera(t,.6);break;
   case "-":case "_":next=moveCamera(t,1/.6);break;
   case "ArrowLeft":next={...t,x:t.x-pan};break;
   case "ArrowRight":next={...t,x:t.x+pan};break;
   case "ArrowUp":next={...t,y:t.y+pan};break;
   case "ArrowDown":next={...t,y:t.y-pan};break;
   case "Home":next={...props.current.home};break;
  }
  if(!next)return;
  e.preventDefault();aim(next);report(next)
 };
 el.addEventListener("wheel",onWheel,{passive:false});el.addEventListener("pointerdown",onDown);el.addEventListener("pointermove",onMove);
 el.addEventListener("pointerup",onUp);el.addEventListener("pointercancel",onCancel);el.addEventListener("pointerleave",onLeave);
 el.addEventListener("dblclick",onDouble);el.addEventListener("keydown",onKey);
 const observer=new ResizeObserver(kick);observer.observe(el);
 void document.fonts?.ready.then(kick);
 kick();
 return {
  request(c){
   if(c===reported)return;
   const far=Math.hypot(c.x-live.x,c.y-live.y)>4*Math.max(c.span,live.span);
   if(snap||far||reduced()){live={...c};snap=false}
   aim(c)
  },
  snapNext(){snap=true},
  kick,
  dispose(){
   disposed=true;cancelAnimationFrame(raf);raf=0;clearTimeout(clickTimer);observer.disconnect();for(const t of Object.values(timers))clearTimeout(t);
   el.removeEventListener("wheel",onWheel);el.removeEventListener("pointerdown",onDown);el.removeEventListener("pointermove",onMove);
   el.removeEventListener("pointerup",onUp);el.removeEventListener("pointercancel",onCancel);el.removeEventListener("pointerleave",onLeave);
   el.removeEventListener("dblclick",onDouble);el.removeEventListener("keydown",onKey)
  }
 }
}
export function GalaxyCanvas(props:Props){
 const canvas=useRef<HTMLCanvasElement>(null),tip=useRef<HTMLDivElement>(null),hud=useRef<HTMLDivElement>(null),status=useRef<HTMLDivElement>(null);
 const state=useRef(props);state.current=props;
 const engine=useRef<Engine|null>(null),help=useId();
 const {atlas,layer,plane,selected,marks,ru,camera}=props;
 useEffect(()=>{
  const e=createEngine(canvas.current!,tip.current!,hud.current!,status.current!,state);engine.current=e;
  return ()=>{e.dispose();engine.current=null}
 },[]);
 const first=useRef(true);
 useEffect(()=>{if(first.current)first.current=false;else engine.current?.snapNext()},[plane]);
 useEffect(()=>{engine.current?.request(camera)},[camera]);
 useEffect(()=>{engine.current?.kick()},[atlas,layer,selected,marks,ru,plane]);
 return <div className="gd-plot">
  <canvas ref={canvas} tabIndex={0} aria-label={ru?"Карта звёздных систем":"Galaxy map"} aria-describedby={help}/>
  <p id={help} className="gd-sr">{ru?"Колесо или плюс и минус — масштаб, стрелки и перетаскивание — сдвиг, Home — Пузырь, двойной щелчок — открыть сектор.":
   "Wheel or plus and minus zoom, arrows and drag pan, Home returns to the Bubble, double-click opens a sector."}</p>
  <div ref={hud} className="gd-hud" aria-hidden="true"><b/><span/><span/></div>
  <div ref={status} className="gd-status" aria-hidden="true"><span/><span className="gd-scale"><i/><span/></span></div>
  <div ref={tip} hidden className="gd-tip"><b/><span/></div>
 </div>
}
