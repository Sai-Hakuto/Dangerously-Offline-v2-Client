// Galaxy map data layer: sector math, spatial index, filter layers, sector aggregates, LOD and the point rasteriser.
// Pure TypeScript (no DOM, no React) so `node --test src/galaxyIndex.test.ts` runs it directly. Erasable syntax only.

// Addresses are native 64-bit decimals. Keep them out of JS Number, including key lookups.
// [address, name, x, y, z, power index (-1 none), population, research queue, allegiance, security]
export type Star=[string,string,number,number,number,number,number,number,string,string];
export type Camera={x:number,y:number,span:number};
export type Lod="galaxy"|"sector"|"local"|"close";

// Sector grid of the game (the same constants as NpcCarrierRouteBuilder.BoxelCentre and DailyDigest.CoordinateOffset on the server):
// 1280 ly cubes, galaxy origin at -49985, -40985, -24105 ly from Sol. Checked against the id64 sector fields of all 162,106 catalogue rows.
export const SECTOR=1280;
export const ORIGIN=[49985,40985,24105] as const;
// Index buckets: 1/8 of a sector on each axis, aligned to the sector grid.
export const BUCKET=160;
// Star tuple columns per projection (XZ, XY, ZY) and the same as axis numbers 0 = x, 1 = y, 2 = z.
export const axes=[[2,4],[2,3],[4,3]] as const;
export const planeAxes=[[0,2],[0,1],[2,1]] as const;
export const SPAN_MIN=3, SPAN_MAX=200000;
// LOD thresholds in screen pixels: a sector narrower than this is the galaxy view, narrower than LOCAL the sector view;
// a 10 ly boxel cell at least CLOSE wide is the close view.
export const LOD_GALAXY_PX=56, LOD_LOCAL_PX=900, LOD_CLOSE_PX=32;

// Permit-locked systems: the same 51 names as Local/data/sights-catalogue.json "permitSystems" (client 334925 permit texts, built by
// testing_tools/sights-catalogue/build_sights_catalogue.py; galaxyIndex.test.ts keeps the two in step). Whether this pilot already holds a
// permit is account state the map does not read, so the badge says "permit required" only.
export const PERMIT_SYSTEMS=["4 Sextantis","Achenar","Alioth","Alpha Hydri","Bellica","Beta Hydri","CD-44 1695","Crom","Exbeur","Facece",
 "HIP 10332","HIP 104941","HIP 22182","HIP 22460","HIP 39425","HIP 48762","HIP 51073","HIP 54530","HIP 87621","Hodack","Hors","HR 4413",
 "Isinor","Jotun","Kamba","LFT 509","LHS 2894","LHS 2921","LHS 3091","LTT 198","Luyten 347-14","Mbooni","Mingfu","Nastrond","Peregrina",
 "Phekda","Pi Mensae","PLX 695","Polaris","Ross 128","Ross 354","Shinrarta Dezhra","Sirius","Sol","Summerland","Terra Mater","Tiliala",
 "Van Maanen's Star","Vega","Witch's Reach","Wolf 262"];
const permits=new Set(PERMIT_SYSTEMS.map(n=>n.toLowerCase()));
export const permitLocked=(s:Star)=>permits.has(s[1].toLowerCase());

export const sectorIndex=(c:number,axis:number)=>Math.floor((c+ORIGIN[axis])/SECTOR);
export const sectorOf=(x:number,y:number,z:number)=>[sectorIndex(x,0),sectorIndex(y,1),sectorIndex(z,2)] as [number,number,number];
// Sol-relative coordinate of the low face of sector `i` on `axis`.
export const sectorStart=(i:number,axis:number)=>i*SECTOR-ORIGIN[axis];
// x:y:z; a projected column has no index on its hidden axis and shows `*` there.
export function sectorLabel(s:readonly (number|null)[]){return s.map(v=>v==null?"*":String(v)).join(":")}
export function columnLabel(plane:number,u:number,v:number){
 const s:(number|null)[]=[null,null,null],[a,b]=planeAxes[plane];s[a]=u;s[b]=v;return sectorLabel(s)
}

export function lodOf(span:number,width:number):Lod{
 const k=width/span;
 if(SECTOR*k<LOD_GALAXY_PX)return "galaxy";
 if(SECTOR*k<LOD_LOCAL_PX)return "sector";
 return 10*k>=LOD_CLOSE_PX?"close":"local"
}
// 0 below `from` px, 1 above `to` px, smooth in log scale between.
export function ramp(px:number,from:number,to:number){
 if(px<=from)return 0;if(px>=to)return 1;
 const t=Math.log(px/from)/Math.log(to/from);return t*t*(3-2*t)
}

const clampSpan=(s:number)=>Math.min(SPAN_MAX,Math.max(SPAN_MIN,s));
// Zoom by `scale`; x and y are the anchor's offset from the centre in widths (the point under the anchor stays put).
export function moveCamera(c:Camera,scale:number,x=0,y=0):Camera{
 const span=clampSpan(c.span*scale);
 return {span,x:c.x+(c.span-span)*x,y:c.y-(c.span-span)*y}
}
export function toWorld(c:Camera,w:number,h:number,sx:number,sy:number){
 const n=c.span/w;return {x:c.x+(sx-w/2)*n,y:c.y-(sy-h/2)*n}
}
// Camera of span `span` that keeps world point (wx, wy) under screen point (sx, sy).
export function anchored(wx:number,wy:number,sx:number,sy:number,w:number,h:number,span:number):Camera{
 const n=span/w;return {span,x:wx-(sx-w/2)*n,y:wy+(sy-h/2)*n}
}

export type Atlas={
 rows:Star[];n:number;x:Float32Array;y:Float32Array;z:Float32Array;glow:Float32Array;pop:Float64Array;slot:Map<Star,number>;
 // Stars sorted by 160 ly bucket; bucket b holds order[start[b]..end[b]) and has grid indexes bi/bj/bk (sector index * 8 + sub-cell).
 order:Int32Array;bi:Int16Array;bj:Int16Array;bk:Int16Array;start:Int32Array;end:Int32Array;buckets:number;
 lo:[number,number,number];hi:[number,number,number];ms:number
};
const bucketOf=(c:number,axis:number)=>Math.floor((c+ORIGIN[axis])/BUCKET);

export function buildAtlas(rows:Star[]):Atlas{
 const t0=Date.now(),n=rows.length;
 const x=new Float32Array(n),y=new Float32Array(n),z=new Float32Array(n),glow=new Float32Array(n),pop=new Float64Array(n);
 const slot=new Map<Star,number>(),lo:[number,number,number]=[Infinity,Infinity,Infinity],hi:[number,number,number]=[-Infinity,-Infinity,-Infinity];
 // Key = bucket coordinates (each < 1024) packed below 2^30; sort key * 2^bits + slot as doubles (exact below 2^53).
 let bits=1;while(2**bits<=n)bits++;
 const keys=new Float64Array(n);
 for(let i=0;i<n;i++){
  const s=rows[i];x[i]=s[2];y[i]=s[3];z[i]=s[4];pop[i]=s[6];slot.set(s,i);
  glow[i]=s[6]>0?1+Math.min(.9,Math.log10(s[6])/10):.3;
  for(let a=0;a<3;a++){const c=s[2+a] as number;if(c<lo[a])lo[a]=c;if(c>hi[a])hi[a]=c}
  const key=(((bucketOf(s[2],0)&1023)*1024+(bucketOf(s[3],1)&1023))*1024+(bucketOf(s[4],2)&1023));
  keys[i]=key*2**bits+i
 }
 keys.sort();
 const order=new Int32Array(n),mask=2**bits;
 const starts:number[]=[],ends:number[]=[],bi:number[]=[],bj:number[]=[],bk:number[]=[];
 let prev=-1;
 for(let p=0;p<n;p++){
  const v=keys[p],key=Math.floor(v/mask);order[p]=v-key*mask;
  if(key!==prev){
   if(starts.length)ends.push(p);
   starts.push(p);bi.push(Math.floor(key/1048576));bj.push(Math.floor(key/1024)%1024);bk.push(key%1024);prev=key
  }
 }
 if(starts.length)ends.push(n);
 return {rows,n,x,y,z,glow,pop,slot,order,bi:Int16Array.from(bi),bj:Int16Array.from(bj),bk:Int16Array.from(bk),
  start:Int32Array.from(starts),end:Int32Array.from(ends),buckets:starts.length,lo,hi,ms:Date.now()-t0}
}

// Buckets whose projection on `plane` overlaps the world rectangle [u0,u1] x [v0,v1].
export function bucketsIn(atlas:Atlas,plane:number,u0:number,u1:number,v0:number,v1:number){
 const [a,b]=planeAxes[plane],grid=[atlas.bi,atlas.bj,atlas.bk],gu=grid[a],gv=grid[b],out:number[]=[];
 const cu0=Math.floor((u0+ORIGIN[a])/BUCKET),cu1=Math.floor((u1+ORIGIN[a])/BUCKET);
 const cv0=Math.floor((v0+ORIGIN[b])/BUCKET),cv1=Math.floor((v1+ORIGIN[b])/BUCKET);
 for(let q=0;q<atlas.buckets;q++){const u=gu[q],v=gv[q];if(u>=cu0&&u<=cu1&&v>=cv0&&v<=cv1)out.push(q)}
 return out
}

// Live systems (the director map reply's `live` member, server DirectorLive.cs): the pilot's own colonies and NPC changes since the atlas.
// A colony system the catalogue lacks is appended as a star; a catalogue system is flagged. Addresses stay strings.
export type LiveRow={system:string;name:string;kind:"colony"|"npc";stage:string;xyz:[number,number,number];est:number;since:number;
 depot?:{name:string;provided:number;required:number};
 port?:{name:string;faction:string;economy:string;population:number;operational:number};
 facilities?:{name:string;planetary:boolean;built:boolean}[];tier?:number;controller?:string;arrived?:string[];captures?:number};
export type Live={rows:LiveRow[];truncated:number};
export type LiveKind="mine"|"building"|"npc";
// Per-slot live codes in Layer.live (0 = none).
export const LIVE_CODE:Record<LiveKind,number>={mine:1,building:2,npc:3};
export const LIVE_COLOR:Record<LiveKind,string>={mine:"#3ef0b0",building:"#ffd84d",npc:"#ff6fd8"};
export const liveKind=(r:LiveRow):LiveKind=>r.kind==="npc"?"npc":r.stage==="established"?"mine":"building";
const ADDRESS=/^[1-9][0-9]{0,19}$/;
const finite=(v:unknown):v is number=>typeof v==="number"&&Number.isFinite(v);
// Tolerant read: an older server sends no `live` (empty); a row without a decimal address or three finite coordinates is dropped.
export function parseLive(value:unknown):Live{
 const v=value as {format?:unknown;rows?:unknown;truncated?:unknown}|null|undefined;
 if(!v||typeof v!=="object"||v.format!==1||!Array.isArray(v.rows))return {rows:[],truncated:0};
 const rows:LiveRow[]=[];
 for(const r of v.rows as Partial<LiveRow>[]){
  if(!r||typeof r.system!=="string"||!ADDRESS.test(r.system)||!Array.isArray(r.xyz)||r.xyz.length!==3||!r.xyz.every(finite))continue;
  if(r.kind!=="colony"&&r.kind!=="npc")continue;
  const text=(v:unknown)=>typeof v==="string"?v:"",count=(v:unknown)=>finite(v)?v:0,d=r.depot,p=r.port;
  rows.push({system:r.system,name:text(r.name),kind:r.kind,stage:text(r.stage),xyz:[r.xyz[0],r.xyz[1],r.xyz[2]],est:count(r.est),since:count(r.since),
   tier:finite(r.tier)?r.tier:undefined,controller:typeof r.controller==="string"?r.controller:undefined,captures:finite(r.captures)?r.captures:undefined,
   depot:d&&typeof d==="object"?{name:text(d.name),provided:count(d.provided),required:count(d.required)}:undefined,
   port:p&&typeof p==="object"?{name:text(p.name),faction:text(p.faction),economy:text(p.economy),population:count(p.population),operational:count(p.operational)}:undefined,
   facilities:Array.isArray(r.facilities)?r.facilities.filter(f=>f&&typeof f==="object").map(f=>({name:text(f.name),planetary:f.planetary===true,built:f.built===true})):undefined,
   arrived:Array.isArray(r.arrived)?r.arrived.filter((n):n is string=>typeof n==="string"):undefined})
 }
 return {rows,truncated:finite(v.truncated)?v.truncated:0}
}
// One pass over the catalogue: existing systems are flagged; a missing own colony is appended (catalogue coordinates win; the live row's own,
// possibly estimated, coordinates place a new system). NPCs never create systems, so an NPC row the catalogue lacks is dropped and counted in
// `skipped` instead of becoming a nameless star at a boxel guess. A colony row wins over an NPC row of the same system. Returns the same array
// when nothing is new.
export function mergeLive(rows:Star[],live:readonly LiveRow[]){
 const flags=new Map<string,LiveRow>();
 for(const r of live){const prior=flags.get(r.system);if(!prior||prior.kind==="npc"&&r.kind==="colony")flags.set(r.system,r)}
 const missing=new Set(flags.keys());
 if(missing.size)for(const s of rows)if(missing.delete(s[0])&&!missing.size)break;
 const added=new Set<string>(),extra:Star[]=[];let skipped=0;
 for(const id of missing){
  const r=flags.get(id)!;
  if(r.kind!=="colony"){flags.delete(id);skipped++;continue}
  added.add(id);extra.push([id,r.name,r.xyz[0],r.xyz[1],r.xyz[2],-1,r.port?.population??0,0,"",""])
 }
 return {rows:extra.length?rows.concat(extra):rows,flags,added,skipped}
}

// Read-only overlays from the running world. Scenarios the pilot can stop stay in the separate events list.
export const FRONT_COLORS={Invasion:"#b6eb61",Controlled:"#ff835d",Alert:"#ffcd62",Incursion:"#db98ff",Rumour:"#9bb4e7",Recovery:"#56e2c3"};
export const SURVEY_COLOR="#73e4ff";
export type FrontStage=keyof typeof FRONT_COLORS;
export type Front={system:string;stage:FrontStage;dynamic:boolean;score:number;threshold:number;due:number;est:number};
type Survey={name:string;at:[number,number,number];local:boolean};
const validAddress=(id:unknown):id is string=>typeof id==="string"&&ADDRESS.test(id)&&BigInt(id)<=36028797018963967n;
const validPosition=(a:unknown):a is Survey["at"]=>Array.isArray(a)&&a.length===3&&a.every((c,i)=>finite(c)&&bucketOf(c,i)>=0&&bucketOf(c,i)<1024);
const mapName=(value:unknown)=>typeof value==="string"&&value.length<=128&&![...value].some(c=>c.charCodeAt(0)<32)?value.trim():"";
const countOf=(v:unknown)=>finite(v)&&v>0&&Number.isSafeInteger(v)?v:0;

export function mergeMap(rows:Star[],live:readonly LiveRow[],surveys:unknown,frontData:unknown){
 const section=surveys as {format?:unknown;rows?:unknown;truncated?:unknown}|null;
 const observed=new Map<string,Survey>();
 if(section?.format===1&&Array.isArray(section.rows))for(const v of section.rows){
  if(!Array.isArray(v)||v.length!==6||!validAddress(v[0])||typeof v[5]!=="boolean")continue;
  const name=mapName(v[1]),at=v.slice(2,5);
  if(name&&validPosition(at)&&(!observed.get(v[0])?.local||v[5]))observed.set(v[0],{name,at,local:v[5]})
 }
 const pending=Array.isArray(frontData)?frontData:[];
 const unresolved=new Set<string>();
 for(const f of pending)if(f?.system===""&&mapName(f.name))unresolved.add(mapName(f.name).toLowerCase());
 const byName=new Map<string,string>();
 const merged=mergeLive(rows,live),added=merged.added;
 let result=merged.rows;
 // Only copy the row vector on the first actual edit. A named atlas always wins; reported coordinates
 // place a missing colony ahead of any boxel estimate. Blank digest names can be filled by a real visit.
 function writable(){if(result===rows)result=rows.slice();return result}
 const missing=new Set(observed.keys()),unplaced=new Set<string>();
 for(const f of pending)if(validAddress(f?.system))unplaced.add(f.system);
 if(missing.size||unplaced.size||unresolved.size)for(let i=0;i<result.length;i++){
  const star=result[i],id=star[0];
  if(unresolved.size&&unresolved.has(star[1].toLowerCase()))byName.set(star[1].toLowerCase(),id);
  unplaced.delete(id);
  if(!missing.delete(id))continue;
  const seen=observed.get(id)!;
  if(added.has(id)||!star[1]){
   const updated:Star=[...star];
   updated[1]=star[1]||seen.name;
   if(added.has(id)){[updated[2],updated[3],updated[4]]=seen.at}
   writable()[i]=updated
  }
 }
 for(const [id,seen] of observed){
  if(unresolved.has(seen.name.toLowerCase())&&!byName.has(seen.name.toLowerCase()))byName.set(seen.name.toLowerCase(),id);
  if(!missing.has(id))continue;
  added.add(id);unplaced.delete(id);
  writable().push([id,seen.name,...seen.at,-1,0,0,"",""])
 }
 const fronts=new Map<string,Front>();
 let unmapped=0;
 for(const f of pending){
  if(!f||typeof f.stage!=="string"||!Object.hasOwn(FRONT_COLORS,f.stage)||typeof f.dynamic!=="boolean")continue;
  const name=mapName(f.name),id=f.system===""?byName.get(name.toLowerCase()):f.system;
  if(!validAddress(id)){unmapped++;continue}
  if(fronts.has(id))continue;
  let est=0;
  if(unplaced.has(id)){
   if(!validPosition(f.xyz)){unmapped++;continue}
   writable().push([id,name,f.xyz[0],f.xyz[1],f.xyz[2],-1,0,0,"",""]);
   added.add(id);est=finite(f.est)&&f.est>0?f.est:0
  }
  fronts.set(id,{system:id,stage:f.stage,dynamic:f.dynamic,score:countOf(f.score),threshold:countOf(f.threshold),due:countOf(f.due),est})
 }
 return {...merged,rows:result,observed,fronts,unmapped,surveyTruncated:countOf(section?.truncated)}
}
export function liveMatch(id:string,only:string,flags:Map<string,LiveRow>|undefined,fronts:Map<string,Front>,observed:Map<string,Survey>){
 if(!only||!flags)return true;
 if(only==="ax")return fronts.has(id);
 if(only==="surveys")return observed.has(id);
 return only==="mine"?flags.get(id)?.kind==="colony":flags.has(id)
}

export type Layer={
 mask:Uint8Array;      // 1 = passes the current filters
 rgb:Int32Array;       // 0xRRGGBB map colour
 ctrl:Int32Array;      // 0xRRGGBB of the controlling Power or bloc; -1 = none (counted in sector shares)
 lead:Int32Array;      // per index bucket: the controller of most visible systems there, -1 = none (tints the dense glow)
 live:Uint8Array;      // LIVE_CODE of a visible live system, 0 = none
 lives:number;         // visible live systems
 count:number;ms:number
};
const hexCache=new Map<string,number>();
export function hex(c:string){
 let v=hexCache.get(c);
 if(v===undefined){v=/^#[0-9a-f]{6}/i.test(c)?parseInt(c.slice(1,7),16):0x7490ae;hexCache.set(c,v)}
 return v
}
export function buildLayer(atlas:Atlas,stars:readonly Star[],colour:(s:Star)=>string,control:(s:Star)=>string,liveOf?:(s:Star)=>number):Layer{
 const t0=Date.now(),mask=new Uint8Array(atlas.n),rgb=new Int32Array(atlas.n),ctrl=new Int32Array(atlas.n).fill(-1),live=new Uint8Array(atlas.n);
 // Filters keep row order, so walk both lists; the slot map covers any other order.
 let count=0,j=0,any=false,lives=0;
 for(const s of stars){
  while(j<atlas.n&&atlas.rows[j]!==s)j++;
  const i=j<atlas.n?j++:atlas.slot.get(s);if(i===undefined)continue;
  mask[i]=1;count++;rgb[i]=hex(colour(s));const c=control(s);if(c){ctrl[i]=hex(c);any=true}
  if(liveOf){const l=liveOf(s);if(l){live[i]=l;lives++}}
 }
 const lead=new Int32Array(atlas.buckets).fill(-1);
 if(any){
  const tally=new Map<number,number>();
  for(let q=0;q<atlas.buckets;q++){
   tally.clear();let top=0;
   for(let p=atlas.start[q],e=atlas.end[q];p<e;p++){
    const o=ctrl[atlas.order[p]];if(o<0)continue;
    const v=(tally.get(o)??0)+1;tally.set(o,v);if(v>top){top=v;lead[q]=o}
   }
  }
 }
 return {mask,rgb,ctrl,lead,live,lives,count,ms:Date.now()-t0}
}
export const isShown=(atlas:Atlas|undefined,layer:Layer|undefined,s:Star)=>{
 const i=atlas?.slot.get(s);return i!==undefined&&!!layer?.mask[i]
};

export type Column={u:number;v:number;count:number;populated:number;hidden:number;shares:[number,number][];
 live:number;mine:number;lu:number;lv:number}; // live systems, own colonies among them, and their mean position on the plane (badge anchor)
// Per projected sector column (sector indexes u, v on the plane axes): visible systems, populated ones, the hidden-axis sector with the most
// systems, controller colour shares among populated systems (largest first) and the live systems in it.
export function sectorColumns(atlas:Atlas,layer:Layer,plane:number){
 const [a,b]=planeAxes[plane],h=3-a-b,c=[atlas.x,atlas.y,atlas.z];
 const out=new Map<number,Column>(),layers=new Map<number,Map<number,number>>(),owners=new Map<number,Map<number,number>>();
 for(let i=0;i<atlas.n;i++){
  if(!layer.mask[i])continue;
  const u=sectorIndex(c[a][i],a),v=sectorIndex(c[b][i],b),key=u*4096+v;
  let col=out.get(key);
  if(!col){col={u,v,count:0,populated:0,hidden:0,shares:[],live:0,mine:0,lu:0,lv:0};out.set(key,col);layers.set(key,new Map());owners.set(key,new Map())}
  col.count++;
  const l=layer.live[i];
  if(l){col.live++;if(l!==LIVE_CODE.npc)col.mine++;col.lu+=(c[a][i]-col.lu)/col.live;col.lv+=(c[b][i]-col.lv)/col.live}
  const hz=sectorIndex(c[h][i],h),m=layers.get(key)!;m.set(hz,(m.get(hz)??0)+1);
  if(atlas.pop[i]>0){col.populated++;const o=layer.ctrl[i];if(o>=0){const w=owners.get(key)!;w.set(o,(w.get(o)??0)+1)}}
 }
 for(const [key,col] of out){
  let best=-1;for(const [hz,n] of layers.get(key)!)if(n>best){best=n;col.hidden=hz}
  col.shares=[...owners.get(key)!].sort((p,q)=>q[1]-p[1])
 }
 return out
}

// Warm tone of dense star fields (the Bubble core, the arms); sparse stars keep their cool map colour.
export const AMBER=0xffa245;
// 0 at `a`, 1 at `b`, smoothstep between.
const smooth=(x:number,a:number,b:number)=>{const t=Math.min(1,Math.max(0,(x-a)/(b-a)));return t*t*(3-2*t)};

// Galactic glow: a log-scaled density histogram on the plane (rows top = highest v), colour = mean map colour, warming to amber with density.
export type Density={w:number;h:number;u0:number;v1:number;cell:number;rgba:Uint8ClampedArray<ArrayBuffer>};
export function buildDensity(atlas:Atlas,layer:Layer,plane:number,size=384):Density{
 const [a,b]=planeAxes[plane],c=[atlas.x,atlas.y,atlas.z],U=c[a],V=c[b],pad=1500;
 const u0=atlas.lo[a]-pad,u1=atlas.hi[a]+pad,v0=atlas.lo[b]-pad,v1=atlas.hi[b]+pad;
 const cell=Math.max(u1-u0,v1-v0,1)/size,w=Math.max(1,Math.ceil((u1-u0)/cell)),h=Math.max(1,Math.ceil((v1-v0)/cell)),n=w*h;
 const R=new Float32Array(n),G=new Float32Array(n),B=new Float32Array(n),N=new Float32Array(n),tmp=new Float32Array(n);
 for(let i=0;i<atlas.n;i++){
  if(!layer.mask[i])continue;
  const px=Math.floor((U[i]-u0)/cell),py=Math.floor((v1-V[i])/cell);
  if(px<0||py<0||px>=w||py>=h)continue;
  const p=py*w+px,col=layer.rgb[i],g=atlas.glow[i];
  R[p]+=((col>>16)&255)*g;G[p]+=((col>>8)&255)*g;B[p]+=(col&255)*g;N[p]+=g
 }
 // Three [1 2 1]/4 passes per axis soften the cells into a haze.
 for(const ch of [R,G,B,N])for(let pass=0;pass<3;pass++){
  for(let y=0;y<h;y++){
   const row=y*w;
   for(let x=0;x<w;x++)tmp[row+x]=(ch[row+x]*2+(x>0?ch[row+x-1]:0)+(x<w-1?ch[row+x+1]:0))*.25
  }
  for(let p=0;p<n;p++)ch[p]=(tmp[p]*2+(p>=w?tmp[p-w]:0)+(p<n-w?tmp[p+w]:0))*.25
 }
 // Exposure: the 99.5th percentile cell is the white point, so the Bubble core keeps its structure instead of one flat blob.
 let nl=0;for(let p=0;p<n;p++)if(N[p]>0.02)nl++;
 const lit=new Float32Array(nl);nl=0;for(let p=0;p<n;p++)if(N[p]>0.02)lit[nl++]=N[p];
 lit.sort();
 const rgba=new Uint8ClampedArray(n*4),norm=Math.log1p(Math.max(1,nl?lit[Math.floor((nl-1)*.995)]:1)*10);
 const [ar,ag,ab]=[(AMBER>>16)&255,(AMBER>>8)&255,AMBER&255];
 for(let p=0;p<n;p++){
  const s=N[p];if(s<=0.02)continue;
  // Sparse haze keeps the mean map colour; dense haze turns amber and only the very peak goes towards white.
  const t=Math.min(1,Math.pow(Math.log1p(s*10)/norm,.75)),warm=.85*t*Math.sqrt(t),white=.35*smooth(t,.9,1),q=p*4;
  const r=(R[p]/s)*(1-warm)+ar*warm,g=(G[p]/s)*(1-warm)+ag*warm,b=(B[p]/s)*(1-warm)+ab*warm;
  rgba[q]=r+(255-r)*white;rgba[q+1]=g+(244-g)*white;rgba[q+2]=b+(228-b)*white;
  rgba[q+3]=255*Math.min(1,0.12+0.88*t)
 }
 return {w,h,u0,v1,cell,rgba}
}

// Point rasteriser: stars are splatted additively (colour, weight and warm tint) into a reusable RGBA buffer, then tone-mapped by
// brightness, not per channel: a log curve whose white point is the 99.5th percentile of this frame's pixel weights, so dense fields keep
// their structure instead of clipping to white. Sparse stars keep their cool map colour; with absolute density the colour warms to amber
// (or, at sector scale, to the leading Power or bloc of the star's index bucket) and only the very peak goes towards white.
// A per-pixel frame stamp replaces clearing; accumulators are indexed by touch order. Also fills the pick grid (PICK px cells: most
// populated star and count).
export const PICK=8;
const ACC=7; // per touched pixel: r, g, b, weight, warm r, g, b (all weighted)
export type Raster={
 w:number;h:number;px:Uint32Array;stamp:Uint32Array;slot:Int32Array;frame:number;
 acc:Float32Array;touched:Int32Array;level:Uint16Array;nt:number;box:[number,number,number,number];cw:number;ch:number;best:Int32Array;cnt:Int32Array;
 exposure:number      // white point of the last frame (pixel weight)
};
export function makeRaster(w:number,h:number,pixels:Uint32Array):Raster{
 const cw=Math.ceil(w/PICK),ch=Math.ceil(h/PICK);
 return {w,h,px:pixels,stamp:new Uint32Array(w*h),slot:new Int32Array(w*h),frame:0,acc:new Float32Array(ACC*16384),touched:new Int32Array(16384),
  level:new Uint16Array(16384),nt:0,box:[w,h,-1,-1],cw,ch,best:new Int32Array(cw*ch),cnt:new Int32Array(cw*ch),exposure:0}
}
export type Look={gain:number;mix:number;kernel:boolean;neutral:number;lead:boolean};
// More saturated and slightly wider points as the view closes in; at galaxy scale colours drift to a cool white.
// Curve knee per zoom (log2 px/ly -> gain): higher lifts faint pixels against the white point.
const GAIN:[number,number][]=[[-7,2.4],[-5,1.8],[-3.3,1.1],[-.5,.9],[1,1],[2,1.4]];
export function lookFor(k:number):Look{
 const l=Math.log2(k);let gain=GAIN[0][1];
 for(let i=1;i<GAIN.length;i++){const [x0,g0]=GAIN[i-1],[x1,g1]=GAIN[i];if(l>=x1)gain=g1;else if(l>x0){gain=g0+(g1-g0)*(l-x0)/(x1-x0);break}}
 // Controller tint of the dense glow from the sector view in (a sector at least 40 px wide).
 return {gain,mix:Math.min(.7,Math.max(0,.7-.35*Math.log10(1+k*30))),kernel:k>=2.5,neutral:0xd8e2ff,lead:SECTOR*k>=40}
}
// Brightness levels: log2(pixel weight) from -4 to 14 in 1/32 octave steps.
const LEVELS=32,LEVEL_MIN=-4,LEVEL_N=18*LEVELS;
const levelWeight=(i:number)=>2**((i+.5)/LEVELS+LEVEL_MIN);
// The white point never drops below about two populated systems on one pixel, so a lone star is not blown up to white.
const EXPOSURE_FLOOR=3;
// A lone star keeps at least this brightness (populated weight ~1.6) however high the white point is.
const LONE=.3;
// Warm tone from 3 to 24 weight units on a pixel (a few systems to a dense field); absolute, so a sparse view stays cool.
const WARM=new Float32Array(LEVEL_N).map((_,i)=>smooth(Math.log2(levelWeight(i)),Math.log2(3),Math.log2(24)));
const bright=new Float32Array(LEVEL_N),hist=new Uint32Array(LEVEL_N);
const TAP_X=[0,-1,1,0,0],TAP_Y=[0,0,0,-1,1];
// Draws the visible stars of `layer` for camera `cam`; returns how many fall on screen. clearRaster() must run between frames.
export function rasterize(atlas:Atlas,layer:Layer,plane:number,cam:Camera,r:Raster,look:Look){
 const {w,h,best,cnt,stamp,slot,cw}=r,k=w/cam.span,[a,b]=planeAxes[plane],c=[atlas.x,atlas.y,atlas.z],U=c[a],V=c[b];
 const {mask,rgb,lead}=layer,{order,glow,pop}=atlas;
 best.fill(0);cnt.fill(0);
 const fid=r.frame=(r.frame+1)>>>0||1;
 const margin=2/k,u0=cam.x-w/2/k-margin,u1=cam.x+w/2/k+margin,v0=cam.y-h/2/k-margin,v1=cam.y+h/2/k+margin;
 const m=look.mix,f=(1-m)/255,nr=((look.neutral>>16)&255)/255*m,ng=((look.neutral>>8)&255)/255*m,nb=(look.neutral&255)/255*m;
 const ox=w/2-cam.x*k,oy=h/2+cam.y*k;
 let visible=0,nt=0,acc=r.acc,touched=r.touched,level=r.level,bx0=w,by0=h,bx1=-1,by1=-1;
 const taps=look.kernel?5:1;
 for(const q of bucketsIn(atlas,plane,u0,u1,v0,v1)){
  // Leading controller blended 70 % over amber, so neighbouring buckets of different Powers do not read as hard colour blocks.
  const lc=look.lead?lead[q]:-1,mx=(s:number)=>(lc>=0?((lc>>s)&255)*.7+((AMBER>>s)&255)*.3:(AMBER>>s)&255)/255,tr=mx(16),tg=mx(8),tb=mx(0);
  for(let p=atlas.start[q],e=atlas.end[q];p<e;p++){
   const i=order[p];if(!mask[i])continue;
   const fx=ox+U[i]*k,fy=oy-V[i]*k;
   if(fx<0||fy<0||fx>=w||fy>=h)continue;
   visible++;
   const x=fx|0,y=fy|0,col=rgb[i],g=glow[i];
   const cr=((col>>16)&255)*f+nr,cg=((col>>8)&255)*f+ng,cb=(col&255)*f+nb;
   // Centre tap, then (close up) four neighbours at 30 %.
   for(let t=0;t<taps;t++){
    const xx=x+TAP_X[t],yy=y+TAP_Y[t];if(xx<0||yy<0||xx>=w||yy>=h)continue;
    const wt=t?g*.3:g,pix=yy*w+xx;
    if(stamp[pix]!==fid){
     if(nt===touched.length){
      const tt=new Int32Array(nt*2);tt.set(touched);touched=tt;const s=new Float32Array(nt*2*ACC);s.set(acc);acc=s;level=new Uint16Array(nt*2)
     }
     stamp[pix]=fid;slot[pix]=nt;touched[nt]=pix;const o=nt*ACC;nt++;
     acc[o]=cr*wt;acc[o+1]=cg*wt;acc[o+2]=cb*wt;acc[o+3]=wt;acc[o+4]=tr*wt;acc[o+5]=tg*wt;acc[o+6]=tb*wt;
     if(xx<bx0)bx0=xx;if(xx>bx1)bx1=xx;if(yy<by0)by0=yy;if(yy>by1)by1=yy
    }else{const o=slot[pix]*ACC;acc[o]+=cr*wt;acc[o+1]+=cg*wt;acc[o+2]+=cb*wt;acc[o+3]+=wt;acc[o+4]+=tr*wt;acc[o+5]+=tg*wt;acc[o+6]+=tb*wt}
   }
   const cell=(y>>3)*cw+(x>>3);
   cnt[cell]++;const prev=best[cell]-1;if(prev<0||pop[i]>pop[prev])best[cell]=i+1
  }
 }
 r.acc=acc;r.touched=touched;r.level=level;r.nt=nt;r.box=[bx0,by0,bx1,by1];
 // Exposure: a histogram of weight levels; the white point is the level of the 99.5th percentile pixel.
 hist.fill(0);
 for(let t=0;t<nt;t++){
  const li=Math.min(LEVEL_N-1,Math.max(0,((Math.log2(acc[t*ACC+3])-LEVEL_MIN)*LEVELS)|0));level[t]=li;hist[li]++
 }
 let need=Math.ceil(nt*.005),top=LEVEL_N-1;
 for(;top>0;top--){need-=hist[top];if(need<=0)break}
 const white=r.exposure=Math.max(EXPOSURE_FLOOR,levelWeight(top)),gain=look.gain,norm=1/Math.log1p(gain*white);
 for(let i=0;i<LEVEL_N;i++){const wt=levelWeight(i);bright[i]=Math.min(1,Math.max(Math.log1p(gain*wt)*norm,LONE*Math.min(1,wt/1.6)))}
 // Opaque pixels; black (untouched) leaves the map unchanged under `screen` compositing.
 const px=r.px;
 for(let t=0;t<nt;t++){
  const o=t*ACC,inv=1/acc[o+3],li=level[t],B=bright[li],warm=WARM[li];
  let cr=acc[o]*inv,cg=acc[o+1]*inv,cb=acc[o+2]*inv;
  if(warm>0){const wm=warm*.85;cr+=(acc[o+4]*inv-cr)*wm;cg+=(acc[o+5]*inv-cg)*wm;cb+=(acc[o+6]*inv-cb)*wm}
  // Brightness from the curve, hue from the colour; dense pixels near the white point fade towards white.
  const s=255*B/Math.max(cr,cg,cb,.05);let R=cr*s,G=cg*s,Bl=cb*s;
  const peak=warm*smooth(B,.86,1)*.8;
  if(peak>0){const v=255*B;R+=(v-R)*peak;G+=(v-G)*peak;Bl+=(v-Bl)*peak}
  px[touched[t]]=(0xff000000|((Bl|0)<<16)|((G|0)<<8)|(R|0))>>>0
 }
 return visible
}
// Zero the pixels the last rasterize() wrote.
export function clearRaster(r:Raster){for(let t=0;t<r.nt;t++)r.px[r.touched[t]]=0}
