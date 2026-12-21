import {useEffect,useMemo,useRef,useState} from "react";
import {createPortal} from "react-dom";
import {Dropdown} from "./Dropdown";
import {GalaxyCanvas,axes,blocColor,moveCamera,palette,starName,type Mark,type Star,type Camera} from "./GalaxyCanvas";
import {FRONT_COLORS,SURVEY_COLOR,LIVE_CODE,LIVE_COLOR,buildAtlas,buildLayer,isShown,liveKind,liveMatch,mergeMap,parseLive,permitLocked,sectorLabel,sectorOf,
 type Atlas as SpatialIndex,type LiveKind,type LiveRow,type FrontStage} from "./galaxyIndex";
import "./galaxy.css";

type Persona={ru:string;en:string;attack:number;disruption:number;diplomacy:number;relief:number;research:number};
type Report={system:string;power:string;kind:string;executor:string;reason:string};
type Week={claims:Report[];results:{system:string;to:string}[];pacts:unknown[];goals:unknown[]};
type Atlas={format:number;rows:Star[];leaders:string[];absent:number;digest?:boolean};
type Campaign={weeks:Week[];personas:Record<string,Persona>;report:{systems:number;claims:number}};
type Event={kind:string;id:string;name:string;system:string;end:number;a:string;b:string;target?:number;accepted?:number};
type Header={version:string;current:string;events:Event[]};
type Detail={name:string;system:string;locked:boolean;conflict:boolean;front:boolean;economy:string;controller:string;goals:boolean;
 factions:{name:string;state:string;allegiance:string;share:number|null}[];
 stations:{id:string;name:string;owner:string;type:string;offers:{id:number;ru:string;en:string}[]}[];live?:LiveRow};
// `live` (map: the section, read by parseLive; detail: the system's own row) is absent from older servers.
export type DirectorReply=Header&Omit<Detail,"live">&{ok:boolean;message?:string;error?:string;catalogue:string;campaign?:string;personas:Record<string,Persona>;live?:unknown;fronts?:unknown;surveys?:unknown};
type Fresh=Omit<ReturnType<typeof mergeMap>,"rows">&{truncated:number};
const SHAPES:Record<LiveKind,Mark["shape"]>={mine:"square",building:"dashed",npc:"triangle"};
export type DirectorRequest=Record<string,unknown>;
export type DirectorCall=(request:DirectorRequest)=>Promise<DirectorReply>;
const origin:Camera={x:0,y:0,span:850};
const moods:Record<string,string>={war:"#ff7b66",invasion:"#b6eb61",goal:"#61e4ea",disaster:"#ffba56",attack:"#ff7b66",defend:"#63caff",undermine:"#df94ff"};
async function unpack<T>(base64:string):Promise<T>{
 const raw=atob(base64),buf=new Uint8Array(raw.length);
 for(let i=0;i<raw.length;i++)buf[i]=raw.charCodeAt(i);
 const data=new Blob([buf]).stream().pipeThrough(new DecompressionStream("gzip"));
 return new Response(data).json() as Promise<T>
}
export function GalaxyDirector({call,ru,onClose,busy=false,preview=false}:{call:DirectorCall;ru:boolean;onClose?:()=>void;busy?:boolean;preview?:boolean}){
 const t=(r:string,e:string)=>ru?r:e;
 const [data,setData]=useState<Atlas>(),[sim,setSim]=useState<Campaign>(),[personas,setPersonas]=useState<Record<string,Persona>>({});
 const [save,setSave]=useState<Header>(),[response,setDetail]=useState<Detail>(),[error,setError]=useState(""),[loading,setLoading]=useState(true);
 const [plane,setPlane]=useState(0),[selected,select]=useState<Star|null>(null),[cam,setCam]=useState<Camera>(origin);
 const [mode,setMode]=useState("power"),[queue,setQueue]=useState(-1),[power,setPower]=useState(""),[query,setQuery]=useState("");
 const [week,setWeek]=useState(0),[replay,setReplay]=useState(preview),[running,setRunning]=useState(false);
 const [kind,setKind]=useState("war"),[a,setA]=useState(""),[b,setB]=useState(""),[hours,setHours]=useState(24);
 const [market,setMarket]=useState(""),[cargo,setCargo]=useState(0),[pending,setPending]=useState(false),[sending,setSending]=useState(false);
 const [notice,setNotice]=useState(""),[refresh,setRefresh]=useState(0);
 const [stopping,setStopping]=useState("");
 // Keep map-only sections across detail replies, which only refresh the pilot header.
 const [fresh,setFresh]=useState<Fresh>(()=>({...mergeMap([],[],null,null),truncated:0})),[only,setOnly]=useState("");
 // Spatial index over every row, built once per catalogue in the load task; filters only rebuild the per-row layer.
 const [atlas,setAtlas]=useState<SpatialIndex>();
 const ref=useRef(call);ref.current=call;
 const close=useRef<HTMLButtonElement>(null);
 const labels:Record<string,string>={war:t("Война","War"),invasion:t("Вторжение таргоидов","Thargoid invasion"),goal:t("Цель сообщества","Community goal"),disaster:t("Катастрофа","Disaster"),attack:t("Атака","Attack"),defend:t("Оборона","Defence"),undermine:t("Подрыв","Undermine")};
 const liveLabels:Record<LiveKind,string>={mine:t("Моя колония","My colony"),building:t("Стройка","Under construction"),npc:t("Изменено фракциями","Changed by NPCs")};
 const frontLabels:Record<FrontStage,string>={Rumour:t("Слухи","Rumour"),Incursion:t("Налёт","Incursion"),Alert:t("Тревога","Alert"),
  Invasion:t("Вторжение","Invasion"),Controlled:t("Под контролем","Controlled"),Recovery:t("Восстановление","Recovery")};
 const stages:Record<string,string>={claimed:t("Заявка, маяк не поставлен","Claimed, no beacon yet"),building:t("Строится","Under construction"),
  complete:t("Достроено, порт ещё не открыт","Built, port not open yet"),established:t("Колония","Colony"),
  arrived:t("Пришла новая фракция","A new faction arrived"),takeover:t("Новая фракция у власти","A newcomer took control"),captured:t("Поселение захвачено","Settlement captured")};
 const rows=data?.rows,leaders=data?.leaders;
 const index=useMemo(()=>new Map(rows?.map(s=>[s[0],s])),[rows]);
 const [u,v]=axes[plane];
 const planeRef=useRef(plane);planeRef.current=plane;
 const pane=useRef<HTMLDivElement>(null);
 function fit(view:Star[],margin=1.1){
  if(!view.length||!pane.current)return;
  let left=Infinity,right=-Infinity,bottom=Infinity,top=-Infinity;
  for(const s of view){left=Math.min(left,s[u]);right=Math.max(right,s[u]);bottom=Math.min(bottom,s[v]);top=Math.max(top,s[v])}
  const ratio=pane.current.clientWidth/Math.max(1,pane.current.clientHeight-80);
  setCam({x:(left+right)/2,y:(bottom+top)/2,span:Math.max(3,right-left,(top-bottom)*ratio)*margin})
 }
 function focus(s:Star,span=46){select(s);setCam({x:s[u],y:s[v],span});setQuery("");setPending(false);setNotice("")}
 function locate(s:Star,span=46){setQueue(-1);setPower("");setOnly("");focus(s,span)}
 useEffect(()=>{close.current?.focus()},[]);
 useEffect(()=>{
  const esc=(e:KeyboardEvent)=>{
   if(e.key!=="Escape"||e.target instanceof Element&&e.target.matches('[role="combobox"][aria-expanded="true"]'))return;
   e.preventDefault();e.stopPropagation();if(!sending)onClose?.()
  };
  window.addEventListener("keydown",esc,true);return ()=>window.removeEventListener("keydown",esc,true)
 },[sending,onClose]);
 useEffect(()=>{
  let stale=false;
  setLoading(true);setError("");
  void (async()=>{
   const reply=await ref.current({action:"map"});
   if(!reply.ok)throw Error(reply.message||reply.error||"Director unavailable");
   const atlas=await unpack<Atlas>(reply.catalogue);
   if(atlas.format!==1||!atlas.rows?.length)throw Error("Invalid catalogue");
   const run=reply.campaign?await unpack<Campaign>(reply.campaign):undefined;
   if(stale)return;
   // Separate tasks for the JSON decode, the index build and the first render keep each under the 50 ms long-task line.
   await new Promise(r=>setTimeout(r,0));if(stale)return;
   // Colonies and NPC changes since the atlas join the same index: new systems appended, catalogue ones flagged.
   const live=parseLive(reply.live),merged=mergeMap(atlas.rows,live.rows,reply.surveys,reply.fronts);
   const built=buildAtlas(merged.rows);
   await new Promise(r=>setTimeout(r,0));if(stale)return;
   setData({...atlas,rows:merged.rows});setAtlas(built);setSave(reply);setSim(run);setPersonas(reply.personas??run?.personas??{});
   setFresh({...merged,truncated:live.truncated});setOnly("");setPower("");setQueue(-1);
   if(!run)setReplay(false);
   if(atlas.digest)setMode("bloc");
   const star=replay&&run?merged.rows.find(s=>s[7]>0)??merged.rows[0]:
    merged.rows.find(s=>s[0]===reply.current)??merged.rows.find(s=>s[1]==="Sol")??merged.rows[0];
   const [i,j]=axes[planeRef.current];select(star);setCam({x:star[i],y:star[j],span:850})
  })().catch(e=>{if(!stale)setError(String(e))}).finally(()=>{if(!stale)setLoading(false)});
  return ()=>{stale=true}
 },[refresh]);
 const current=selected?.[0];
 // Do not render the previous system's action buttons or port list during the selection debounce.
 const detail=!loading&&!replay&&response?.system===current?response:undefined;
 useEffect(()=>{
  setDetail(undefined);setPending(false);setStopping("");setError("");
  // A system only the live section knows has no server detail beyond its live row (the panel shows that row).
  if(!current||preview||replay||fresh.added.has(current))return;
  let stale=false;
  const timer=setTimeout(()=>{void ref.current({action:"detail",system:current}).then(r=>{
   if(stale)return;
   if(!r.ok)throw Error(r.message||r.error||"System unavailable");
   setDetail({...r,live:r.live?parseLive({format:1,rows:[r.live]}).rows[0]:undefined});setSave(r);setA(r.controller||r.factions[0]?.name||"");setB(r.factions.find(f=>f.name!==(r.controller||r.factions[0]?.name))?.name||"");
   const first=r.stations.find(m=>m.offers.length);setMarket(first?.id??"");setCargo(first?.offers[0]?.id??0)
  }).catch(e=>{if(!stale)setError(String(e))})},140);
  return ()=>{stale=true;clearTimeout(timer)}
 },[current,preview,replay,refresh,fresh]);
 useEffect(()=>{
  if(!sim||!running||!replay)return;
  const id=setInterval(()=>setWeek(n=>(n+1)%sim.weeks.length),850);
  return ()=>clearInterval(id)
 },[sim,running,replay]);
 const period=replay?sim?.weeks[week]:undefined;
 const shifts=useMemo(()=>{
  const changes=new Map<string,number>();
  if(replay&&sim&&leaders)for(let w=0;w<week;w++)for(const s of sim.weeks[w].results)changes.set(s.system,leaders.indexOf(s.to));
  return changes
 },[sim,replay,week,leaders]);
 const holder=(s:Star)=>shifts.get(s[0])??s[5];
 // The replay is a fixed historical theatre: live systems are neither filtered nor marked there.
 const flags=replay?undefined:fresh.flags;
 const stars=useMemo(()=>!rows?[]:rows.filter(s=>(!replay||s[7]>0)&&(queue===-1||queue===5&&s[7]>0||queue===s[7])
    &&(!power||leaders?.[shifts.get(s[0])??s[5]]===power)
    &&liveMatch(s[0],only,flags,fresh.fronts,fresh.observed)),[rows,queue,power,leaders,replay,shifts,only,flags,fresh]);
 // Map colour per row plus the controller colour the sector view counts (Power or allegiance of a populated system; none for population).
 const layer=useMemo(()=>atlas&&buildLayer(atlas,stars,s=>mode==="power"?palette[shifts.get(s[0])??s[5]]??"#62809c":
   mode==="bloc"?blocColor(s[8]):s[6]===0?"#435468":s[6]>100000000?"#fff6ba":s[6]>1000000?"#72e7df":"#578ab1",
   s=>mode==="power"?palette[shifts.get(s[0])??s[5]]??"":mode==="bloc"&&s[6]>0&&s[8]?blocColor(s[8]):"",
   flags?.size?s=>{const r=flags.get(s[0]);return r?LIVE_CODE[liveKind(r)]:0}:undefined),[atlas,stars,mode,shifts,flags]);
 const marks=useMemo(()=>{const items=replay?period?.claims??[]:save?.events??[];
   const out:Mark[]=items.flatMap(m=>{const s=index.get(m.system);return s&&isShown(atlas,layer,s)?[{star:s,color:moods[m.kind]??"#fff"}]:[]});
   if(!replay)for(const [id,f] of fresh.fronts){
    const s=index.get(id);if(s&&isShown(atlas,layer,s))out.push({star:s,color:FRONT_COLORS[f.stage],shape:"front",label:"AX · "+frontLabels[f.stage]})
   }
   // Own colonies first, so they keep their icon when the on-screen cap is reached.
   for(const pass of [0,1])for(const [id,r] of flags??[]){
    if((r.kind==="colony")!==(pass===0))continue;
    const s=index.get(id),k=liveKind(r);if(s&&isShown(atlas,layer,s))out.push({star:s,color:LIVE_COLOR[k],shape:SHAPES[k]})
   }
   if(!replay)for(const [id] of fresh.observed){
    const s=index.get(id);if(s&&!flags?.has(id)&&!fresh.fronts.has(id)&&isShown(atlas,layer,s))out.push({star:s,color:SURVEY_COLOR,shape:"survey"})
   }
   return out
 },[period,save,index,atlas,layer,flags,replay,fresh,ru]);
 const results=useMemo(()=>{
  const text=query.trim().toLowerCase();if(!text)return [];
  const matches:Star[]=[];for(const s of stars){
   const name=s[1].toLowerCase();
   if(name===text||s[0]===text)matches.unshift(s);
   else if(matches.length<9&&(name.includes(text)||s[0].startsWith(text)))matches.push(s)
  }
  return matches.slice(0,8)
 },[query,stars]);
 const factionName=selected?leaders?.[holder(selected)]:"";
 const persona=personas[power||factionName||""];
 const existing=save?.events.find(e=>e.system===current&&e.kind!=="goal");
 // The system's live row: detail's own (re-read with the save) over the map's.
 const liveRow=current&&flags?detail?.live??flags.get(current):undefined;
 const activeFront=!replay&&current?fresh.fronts.get(current):undefined;
 const survey=!replay&&current?fresh.observed.get(current):undefined;
 const colonies=useMemo(()=>[...flags?.values()??[]].filter(r=>r.kind==="colony"),[flags]);
 const fmt=(n:number)=>n.toLocaleString(ru?"ru-RU":"en-US");
 function liveSection(r:LiveRow){
  const k=liveKind(r),d=r.depot,share=d&&d.required>0?Math.min(1,d.provided/d.required):0;
  const built=r.facilities?.filter(f=>f.built).length??0,total=r.facilities?.length??0;
  return <section>
   <span className="gd-live-stage" style={{color:LIVE_COLOR[k]}}>{liveLabels[k]}</span>
   <p>{stages[r.stage]??r.stage}{r.since>0?" · "+new Date(r.since*1000).toLocaleDateString(ru?"ru-RU":"en-US"):""}{r.tier?" · "+t("уровень порта ","port tier ")+r.tier:""}</p>
   {r.port&&<p>{r.port.name}<small>{[r.port.economy,r.port.faction,t("население ","population ")+fmt(r.port.population)].filter(Boolean).join(" · ")}</small></p>}
   {d&&<><p>{d.name}<small>{t("Доставлено","Delivered")} {fmt(d.provided)} / {fmt(d.required)} {t("т","t")} · {Math.floor(share*100)}%</small></p>
    <div className="gd-meter" style={{color:LIVE_COLOR[k]}}><b style={{width:(share*100).toFixed(1)+"%"}}/></div></>}
   {total>0&&<p>{t("Объекты","Facilities")}: {built} {t("готово","built")} · {total-built} {t("строится","in progress")}
    <small>{r.facilities!.map(f=>f.name+(f.built?"":" …")).join(" · ")}</small></p>}
   {r.kind==="npc"&&<p>{t("Управляет","Controller")}: {r.controller||"—"}{r.arrived?.length?<small>{t("Новые фракции","Newcomers")}: {r.arrived.join(" · ")}</small>:null}</p>}
   {r.captures?<small>{t("Поселений сменило владельца","Settlements changed hands")}: {r.captures}</small>:null}
   {fresh.added.has(r.system)&&!survey&&r.est>0&&<small>{t("Нет в атласе. Координаты оценены по адресу, ± ","Not in the atlas. Coordinates estimated from the address, ± ")}{Math.round(r.est)} {t("св. л.","ly")}</small>}
  </section>
 }
 const station=detail?.stations.find(s=>s.id===market);
 const disabled=busy||sending||!detail||detail.locked||(kind==="goal"?(!detail.goals||!cargo||!market):!!existing||detail.front||!!activeFront||
   (kind==="war"&&(!a||!b||a===b||detail.conflict))||(kind==="disaster"&&!a));
 async function submit(stop?:Event){
  if(sending||!current||!save||preview||replay||busy)return;
  setSending(true);setError("");setNotice("");
  try{
   const r=await ref.current(stop?{action:"stop",version:save.version,id:stop.id,system:current}:
    {action:"start",kind,system:current,version:save.version,hours,...(kind==="goal"?{market,commodity:cargo}:kind==="invasion"?{}:{a,...(kind==="war"?{b}:{})})});
   if(!r.ok)throw Error(r.message||r.error||"Request rejected");
   setSave(r);setPending(false);setNotice(stop?t("Сценарий завершён","Scenario stopped"):t("Сохранено. Изменения появятся при входе в игру.","Saved. Changes take effect on entering the game."))
  }catch(e){setError(String(e));setPending(false)}
  finally{setSending(false)}
 }
 const status=period?period.claims.filter(c=>c.system===current):[];
 return createPortal(<div className="gd" role="dialog" aria-modal="true" aria-label={t("Карта галактики","Galaxy map")}>
  <header><b>✦ &nbsp;{t("Галактика","Galaxy")}</b>
   <span>{stars.length.toLocaleString(ru?"ru-RU":"en-US")} {t("систем","systems")}</span>
   {sim&&<button disabled={sending} onClick={()=>{setRunning(false);setReplay(!replay);setPower("");setQueue(-1);setOnly("");setQuery("");setNotice("");setCam(origin);
    if(!replay&&selected?.[7]===0)select(null);
    if(replay&&save)select(index.get(save.current)??null)
   }}>{replay?(preview?t("Весь каталог","Full catalogue"):t("Вернуться к пилоту","Back to pilot")):t("Открыть симуляцию","Run replay")}</button>}
   <strong>{replay?t("Симуляция · без записи в игру","Replay · read-only"):preview?t("Каталог · просмотр","Catalogue · read-only"):t("Мир пилота","Pilot world")}</strong>
   <button title={t("Обновить","Reload")} disabled={loading||sending} onClick={()=>setRefresh(n=>n+1)}>↻</button>
   {onClose&&<button ref={close} disabled={sending} onClick={onClose}>✕</button>}
  </header>
  {loading?<div className="gd-load">{t("Загрузка каталога…","Loading catalogue…")}</div>:!data?<div className="gd-load">{error}</div>:
  <div className="gd-main">
   <div className="gd-left">
    <nav><div className="gd-search"><input placeholder={t("Система или адрес","System or address")} value={query} onChange={e=>setQuery(e.target.value)}
      onKeyDown={e=>{if(e.key==="Enter"&&results[0])focus(results[0])}}/>
     {query&&<div>{results.length?results.map(s=><button key={s[0]} onClick={()=>focus(s)}>{starName(s)}</button>):t("Нет в этом фильтре","No match in view")}</div>}</div>
     {!data.digest&&<Dropdown id="gd-catalogue" label={t("Каталог","Catalogue")} value={queue} onChange={setQueue} options={[
      {value:-1,label:replay?t("Все участники","All participants"):t("Весь каталог","All systems")},
      ...(!replay?[{value:5,label:t("Четыре списка","Four lists")}]:[]),
      ...(ru?["Именные","Каталожные","Доколониальные","Постколониальные"]:["Named","Catalogue","Pre-colonial","Post-colonial"])
       .map((label,i)=>({value:i+1,label}))
     ]}/>}
     <Dropdown id="gd-layer" label={t("Слой","Layer")} value={mode} onChange={next=>{setMode(next);setPower("")}} options={[
      ...(!data.digest?[{value:"power",label:t("Суперсилы","Powers")}]:[]),
      {value:"bloc",label:t("Сверхдержавы","Allegiance")},{value:"people",label:t("Население","Population")}
     ]}/>
     {flags&&!!(flags.size||fresh.fronts.size||fresh.observed.size)&&<Dropdown id="gd-live" label={t("Изменения","Live")} value={only} onChange={next=>{
      setOnly(next);if(next==="ax"||next==="surveys"){setPower("");setQueue(-1);setQuery("");
       const view=Array.from((next==="ax"?fresh.fronts:fresh.observed).keys(),id=>index.get(id)).filter((s):s is Star=>!!s);
       if(view.length){focus(view[0],90);if(view.length>1)fit(view,1.45)}}
     }} options={[
      {value:"",label:t("✦ Без отбора","✦ No live filter")},
      ...(fresh.fronts.size?[{value:"ax",label:t("AX · Фронты","AX · Fronts")+" ("+fresh.fronts.size+")"}]:[]),
      ...(fresh.observed.size?[{value:"surveys",label:t("Открытия","Discoveries")+" ("+fresh.observed.size+")"}]:[]),
      ...(flags.size?[{value:"live",label:t("✦ Новые и изменённые","✦ New and changed")},{value:"mine",label:t("✦ Мои колонии","✦ My colonies")}]:[])
     ]}/>}
     <Dropdown id="gd-projection" label={t("Проекция","Projection")} value={plane}
      onChange={p=>{setPlane(p);const [i,j]=axes[p];setCam(selected?{x:selected[i],y:selected[j],span:cam.span}:{x:0,y:0,span:cam.span})}}
      options={["XZ","XY","ZY"].map((label,value)=>({value,label}))}/>
    </nav>
    <div className="gd-map" ref={pane}>
     {atlas&&layer&&<GalaxyCanvas atlas={atlas} layer={layer} marks={marks} plane={plane} camera={cam} home={origin} selected={selected&&isShown(atlas,layer,selected)?selected:null}
       onCamera={setCam} onSelect={s=>{select(s);setNotice("")}} ru={ru}/>}
     <div className="gd-tools">
       <button onClick={()=>setCam(moveCamera(cam,.5))}>＋</button><button onClick={()=>setCam(moveCamera(cam,2))}>−</button>
       <button onClick={()=>setCam(origin)}>{t("Пузырь","Bubble")}</button>
       <button onClick={()=>fit(stars)}>{t("Обзор","Overview")}</button>
       {index.has("3238296097059")&&<button onClick={()=>locate(index.get("3238296097059")!,180)}>{t("Колония","Colonia")}</button>}
       {!preview&&!replay&&save&&index.has(save.current)&&<button onClick={()=>locate(index.get(save.current)!,100)}>{t("Пилот","Pilot")}</button>}
     </div>
     <div className="gd-key">{(period?["attack","defend","undermine"]:["war","invasion","disaster","goal"]).map(k=><span key={k}><i style={{background:moods[k]}}/>{labels[k]}</span>)}
      {!replay&&fresh.observed.size>0&&<span><i className="gd-survey-icon" style={{color:SURVEY_COLOR}}/>{t("Открытия","Discoveries")}</span>}
      {flags&&flags.size>0&&(["mine","building","npc"] as LiveKind[]).map(k=><span key={k}><i className={"gd-live-"+k} style={{background:LIVE_COLOR[k],color:LIVE_COLOR[k]}}/>{liveLabels[k]}</span>)}</div>
    </div>
    {period&&sim&&<footer><button onClick={()=>setRunning(!running)}>{running?"Ⅱ":"▶"}</button><b>{t("Неделя","Week")} {week+1} / {sim.weeks.length}</b>
      <input type="range" min="0" max={sim.weeks.length-1} value={week} onChange={e=>{setRunning(false);setWeek(+e.target.value)}}/>
      <span>{period.claims.length} {t("операций","orders")} · {period.pacts.length} {t("союзов","pacts")}</span></footer>}
    {mode==="power"&&<div className="gd-legend">
     {leaders?.map((p,i)=><button className={power===p?"is-active":""} key={p} onClick={()=>setPower(power===p?"":p)}><i style={{background:palette[i]}}/>{p}</button>)}
    </div>}
    {mode==="bloc"&&<div className="gd-legend">{["Empire","Federation","Alliance","Independent"].map(p=><span key={p}><i style={{background:blocColor(p)}}/>{p}</span>)}</div>}
    {mode==="people"&&<div className="gd-legend">{["0","1 – 1M","1M – 100M",">100M"].map((p,i)=><span key={p}><i style={{background:["#435468","#578ab1","#72e7df","#fff6ba"][i]}}/>{p}</span>)}</div>}
   </div>
   <aside key={current}>
    {error&&<p className="gd-error">{error}</p>}{notice&&<p className="gd-success">{notice}</p>}
    {power&&<button onClick={()=>setPower("")}>× {power}</button>}
    {selected&&<>
     <small>{selected[0]}</small><h2>{detail?.name||starName(selected)}</h2>
     {permitLocked(selected)&&<span className="gd-permit">{t("Нужен пермит","Permit required")}</span>}
     {liveRow&&liveSection(liveRow)}
     <p>{[selected[8],factionName,selected[9],detail?.economy].filter(Boolean).join("  ·  ")}</p>
     <small>{(!fresh.added.has(selected[0])||liveRow?.port)&&<>{t("Население","Population")} &nbsp; {selected[6].toLocaleString()} · </>}{Math.hypot(selected[2],selected[3],selected[4]).toFixed(1)} {t("св. л. от Солнца","ly from Sol")} · {t("сектор","sector")} {sectorLabel(sectorOf(selected[2],selected[3],selected[4]))}</small>
     {survey&&<div className="gd-survey"><b>{survey.local?t("Открыто на сервере","Server discovery"):t("Каталог открытий","Discovery catalogue")}</b>
      <small>{["X","Y","Z"].map((k,i)=>k+" "+(selected[i+2] as number).toFixed(2)).join(" · ")}</small></div>}
     {activeFront&&<div className="gd-ax" style={{color:FRONT_COLORS[activeFront.stage]}}>
      <b>AX · {frontLabels[activeFront.stage]}</b>
      <small>{activeFront.dynamic?t("Динамический фронт","Dynamic front"):t("Постоянный фронт","Static front")}</small>
      {activeFront.dynamic&&activeFront.threshold>0&&<><p>{t("Сопротивление","Resistance")} · {fmt(activeFront.score)} / {fmt(activeFront.threshold)}</p>
       <div className="gd-meter"><b style={{width:Math.min(100,100*activeFront.score/activeFront.threshold)+"%"}}/></div></>}
      {activeFront.dynamic&&activeFront.due>0&&<small>{t("Смена фазы без вмешательства","Next phase if uncontested")} · {new Date(activeFront.due*1000).toLocaleString(ru?"ru-RU":"en-US")}</small>}
      {activeFront.est>0&&<small>{t("Координаты по адресу","Estimated coordinates")} ± {activeFront.est} {t("св. л.","ly")}</small>}
     </div>}
     {!replay&&fresh.fronts.size>0&&<section className="gd-fronts"><h3>{t("Фронты таргоидов","Thargoid fronts")} · {fresh.fronts.size}</h3>
      <div>{[...fresh.fronts.values()].map(f=>{const s=index.get(f.system);return s&&<button className="gd-link" key={f.system}
       aria-current={s[0]===current?"location":undefined} onClick={()=>locate(s,90)}><span>{starName(s)}</span><b style={{color:FRONT_COLORS[f.stage]}}>{frontLabels[f.stage]}</b></button>})}</div></section>}
     {status.map(c=><section key={c.power}><b style={{color:moods[c.kind]}}>{labels[c.kind]} · {c.power}</b><p>{c.executor}</p>{ru&&<small>{c.reason}</small>}</section>)}
     {!replay&&save?.events.filter(e=>e.system===current).map(e=><section key={e.id}>
       <b style={{color:moods[e.kind]}}>{labels[e.kind]}</b><p>{[e.a,e.b].filter(Boolean).join(" · ")} {e.target?e.accepted+" / "+e.target+" t":""}</p>
       <small>{new Date(e.end*1000).toLocaleString()}</small>
       {e.kind!=="goal"&&<button disabled={busy||sending} onClick={()=>{if(stopping===e.id)void submit(e);else setStopping(e.id)}}>{stopping===e.id?t("Подтвердить завершение","Confirm stop"):t("Завершить","Stop")}</button>}</section>)}
     {!replay&&detail&&<section>
      <h3>{t("Управление событиями","Direct events")}</h3>
      {detail.locked?<p>{t("Для сценария нужна обитаемая система с доступным портом и динамической картой.","Scenarios require a populated dynamic system with a port.")}</p>:<>
       <Dropdown id="gd-kind" label={t("Тип события","Event type")} value={kind} disabled={sending} onChange={next=>{setKind(next);setPending(false)}}
        options={["war","disaster","invasion","goal"].map(value=>({value,label:labels[value]}))}/>
       {kind==="goal"?<>
        <Dropdown id="gd-market" label={t("Станция","Station")} value={market} disabled={pending}
         onChange={next=>{setMarket(next);setCargo(detail.stations.find(s=>s.id===next)?.offers[0]?.id??0)}}
         options={detail.stations.filter(s=>s.offers.length).map(s=>({value:s.id,label:s.name}))}/>
        <Dropdown id="gd-cargo" label={t("Товар","Commodity")} value={cargo} disabled={pending} onChange={setCargo}
         options={station?.offers.map(g=>({value:g.id,label:ru?g.ru:g.en}))??[]}/>
        <small>{t("Объём зависит от рынка и бюджета. До 128 т, награда до 512 000 кр.","Market and budget determine quantity. Up to 128 t and 512,000 CR in rewards.")}</small>
       </>:kind!=="invasion"&&<>
        <Dropdown id="gd-faction-a" label={t("Фракция","Faction")} value={a} disabled={pending} onChange={next=>{setA(next);if(b===next)setB(a)}}
         options={detail.factions.map(f=>({value:f.name,label:f.name}))}/>
        {kind==="war"&&<Dropdown id="gd-faction-b" label={t("Противник","Opponent")} value={b} disabled={pending} onChange={setB}
         options={detail.factions.filter(f=>f.name!==a).map(f=>({value:f.name,label:f.name}))}/>}
       </>}
       <Dropdown id="gd-hours" label={t("Длительность","Duration")} value={hours} disabled={pending} onChange={setHours}
        options={[6,24,72].map(value=>({value,label:value+" "+t("ч","h")}))}/>
       {disabled&&!sending&&<small>{busy?t("Сначала выйдите из игры.","Exit the game to edit."):t("Нет доступных условий или уже идёт событие.","Unavailable here or an event is already active.")}</small>}
       {pending&&<p>{labels[kind]} · {detail.name} · {hours} {t("ч. Изменится этот профиль.","h. Changes this profile.")}</p>}
       <button className="gd-primary" disabled={disabled} onClick={()=>pending?void submit():setPending(true)}>{sending?"…":pending?t("Подтвердить","Confirm"):t("Подготовить событие","Prepare event")}</button>
       {pending&&<button disabled={sending} onClick={()=>setPending(false)}>{t("Отмена","Cancel")}</button>}
      </>}
     </section>}
     {persona&&<section><h3>{power||factionName}</h3><p>{ru?persona.ru:persona.en}</p>
      {[persona.attack,persona.disruption,persona.diplomacy,persona.relief,persona.research].map((rating,i)=><div key={i} className="gd-bar">
       {(ru?["Атака","Подрыв","Дипломатия","Помощь","Наука"]:["Attack","Disruption","Diplomacy","Aid","Research"])[i]}<meter min="0" max="100" value={rating}/>{rating}</div>)}</section>}
     {detail&&<details><summary>{t("Фракции и объекты","Factions and facilities")} · {detail.factions.length} / {detail.stations.length}</summary>
       {detail.factions.map(f=><p key={f.name}>{f.name} · {f.state} {f.share!=null?(f.share*100).toFixed(1)+"%":""}</p>)}
       {detail.stations.map(s=><p key={s.id}>{s.name}<small>{s.type} · {s.owner}</small></p>)}</details>}
    </>}
    {period?<section><h3>{t("Заявки недели","Weekly mandates")}</h3>
      {period.claims.filter(c=>!power||power===c.power).map(c=>{const s=index.get(c.system);return s&&<button className="gd-link" key={c.system+c.power} onClick={()=>focus(s)}><i style={{background:moods[c.kind]}}/>{starName(s)} · {c.power}</button>})}</section>:
     !preview&&<section><h3>{t("События пилота","Pilot events")} · {save?.events.length}</h3>
      {save?.events.map(e=><button className="gd-link" key={e.id} onClick={()=>{const s=index.get(e.system);if(s)locate(s)}}>{e.name} · {labels[e.kind]}</button>)}</section>}
    {!period&&colonies.length>0&&<section><h3>{t("Мои колонии","My colonies")} · {colonies.length}</h3>
     {colonies.map(r=>{const s=index.get(r.system),k=liveKind(r);return s&&<button className="gd-link" key={r.system} onClick={()=>{setQueue(-1);setPower("");setOnly("");focus(s,100)}}>
      <i style={{background:LIVE_COLOR[k]}}/>{r.name||r.port?.name||r.system} · {stages[r.stage]??r.stage}</button>})}</section>}
    {!period&&fresh.truncated>0&&<small>{t("Показаны не все изменения: ещё ","Not every change is shown: ")}{fresh.truncated}{t("."," more.")}</small>}
    {!period&&fresh.skipped>0&&<small>{t("Изменения неписей вне атласа не показаны: ","NPC changes outside the atlas not shown: ")}{fresh.skipped}</small>}
    {!replay&&fresh.unmapped>0&&<small>{t("Фронты без координат","Fronts without coordinates")} · {fresh.unmapped}</small>}
    {!replay&&fresh.surveyTruncated>0&&<small>{t("Открытия сверх лимита","Discoveries over the display limit")} · {fresh.surveyTruncated}</small>}
   </aside>
  </div>}
 </div>,document.body)
}
