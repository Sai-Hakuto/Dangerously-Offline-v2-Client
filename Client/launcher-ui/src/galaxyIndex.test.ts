// Run: node --test src/galaxyIndex.test.ts (Node 22.18+/24: type stripping). No browser, no catalogue.
import {test} from "node:test";
import assert from "node:assert/strict";
import {readFileSync} from "node:fs";
import {BUCKET,PERMIT_SYSTEMS,permitLocked,anchored,bucketsIn,buildAtlas,buildLayer,clearRaster,columnLabel,isShown,lodOf,lookFor,makeRaster,moveCamera,
 rasterize,sectorColumns,sectorLabel,sectorOf,sectorStart,toWorld,type Star,LIVE_CODE,liveKind,mergeLive,mergeMap,liveMatch,parseLive,type LiveRow} from "./galaxyIndex.ts";

const star=(address:string,name:string,x:number,y:number,z:number,pop=0,power=-1):Star=>[address,name,x,y,z,power,pop,0,"",""];
// Catalogue coordinates (director-galaxy rows 10477373803, 3238296097059, 20578934).
const SOL=[0,0,0] as const,COLONIA=[-9530.5,-910.28125,19808.125] as const,SGR=[25.21875,-20.90625,25899.96875] as const;

test("sector of Sol, Colonia and Sagittarius A* (game grid: 1280 ly, origin -49985/-40985/-24105)",()=>{
 assert.deepEqual(sectorOf(...SOL),[39,32,18]);
 assert.deepEqual(sectorOf(...COLONIA),[31,31,34]);
 assert.deepEqual(sectorOf(...SGR),[39,32,39]);
});

test("Sol's sector spans x [-65,1215), y [-25,1255), z [-1065,215)",()=>{
 assert.deepEqual([sectorStart(39,0),sectorStart(32,1),sectorStart(18,2)],[-65,-25,-1065]);
 assert.deepEqual(sectorOf(-65,-25,-1065),[39,32,18]);
 assert.deepEqual(sectorOf(-65.001,-25.001,-1065.001),[38,31,17]);
 assert.deepEqual(sectorOf(1214.999,1254.999,214.999),[39,32,18]);
 assert.deepEqual(sectorOf(1215,1255,215),[40,33,19]);
});

test("labels: x:y:z, projected columns show * on the hidden axis",()=>{
 assert.equal(sectorLabel([39,32,18]),"39:32:18");
 assert.equal(columnLabel(0,39,18),"39:*:18");
 assert.equal(columnLabel(1,39,32),"39:32:*");
 assert.equal(columnLabel(2,18,32),"*:32:18");
});

test("LOD by on-screen scale",()=>{
 assert.equal(lodOf(155000,900),"galaxy");     // a sector is 7 px
 assert.equal(lodOf(20000,900),"sector");      // 57.6 px
 assert.equal(lodOf(21000,900),"galaxy");      // 54.9 px
 assert.equal(lodOf(6500,900),"sector");
 assert.equal(lodOf(850,900),"local");
 assert.equal(lodOf(300,900),"local");         // 10 ly = 30 px
 assert.equal(lodOf(250,900),"close");         // 10 ly = 36 px
 assert.equal(lodOf(46,900),"close");
});

test("camera: zoom keeps the anchor fixed; toWorld inverts anchored",()=>{
 const c={x:100,y:-50,span:800},w=1000,h=600,sx=730,sy=120;
 const before=toWorld(c,w,h,sx,sy),after=anchored(before.x,before.y,sx,sy,w,h,200),back=toWorld(after,w,h,sx,sy);
 assert.ok(Math.abs(back.x-before.x)<1e-9&&Math.abs(back.y-before.y)<1e-9);
 const m=moveCamera(c,.5,sx/w-.5,(sy-h/2)/w),again=toWorld(m,w,h,sx,sy);
 assert.ok(Math.abs(again.x-before.x)<1e-9&&Math.abs(again.y-before.y)<1e-9);
 assert.equal(moveCamera({x:0,y:0,span:4},.1).span,3);
});

// Deterministic pseudo-random catalogue around the Bubble and Colonia, plus points on sector and bucket faces.
function catalogue(n:number){
 let seed=7;const rnd=()=>(seed=(seed*1103515245+12345)%2147483648)/2147483648;
 const rows:Star[]=[];
 for(let i=0;i<n;i++){
  const far=i%5===0,cx=far?COLONIA[0]:0,cz=far?COLONIA[2]:0;
  rows.push(star(String(10477373803n+BigInt(i)*977n),"S"+i,cx+(rnd()-.5)*3000,(rnd()-.5)*800,cz+(rnd()-.5)*3000,i%3?0:Math.floor(rnd()*1e9),i%4-1))
 }
 rows.push(star("1","Face",sectorStart(40,0),sectorStart(32,1),sectorStart(18,2)),star("2","Bucket face",-65+BUCKET,-25,-1065+BUCKET*3));
 return rows
}

test("atlas: every star in exactly one bucket, and that bucket holds its coordinates",()=>{
 const rows=catalogue(5000),atlas=buildAtlas(rows),seen=new Uint8Array(rows.length);
 assert.equal(atlas.n,rows.length);
 for(let q=0;q<atlas.buckets;q++)for(let p=atlas.start[q];p<atlas.end[q];p++){
  const i=atlas.order[p],s=rows[i];seen[i]++;
  assert.equal(Math.floor((s[2]+49985)/BUCKET),atlas.bi[q]);
  assert.equal(Math.floor((s[3]+40985)/BUCKET),atlas.bj[q]);
  assert.equal(Math.floor((s[4]+24105)/BUCKET),atlas.bk[q]);
 }
 assert.ok(seen.every(v=>v===1));
 assert.equal(atlas.slot.get(rows[42]),42);
 // 64-bit addresses stay strings.
 assert.equal(typeof atlas.rows[0][0],"string");
});

test("view query returns every star inside the rectangle, on every projection",()=>{
 const rows=catalogue(4000),atlas=buildAtlas(rows),cols=[[2,4],[2,3],[4,3]];
 for(const [plane,[u0,u1,v0,v1]] of [[0,[-700,900,-1200,400]],[1,[-200,300,-100,250]],[2,[18000,21000,-600,0]]] as [number,number[]][]){
  const got=new Set<number>();
  for(const q of bucketsIn(atlas,plane,u0,u1,v0,v1))for(let p=atlas.start[q];p<atlas.end[q];p++)got.add(atlas.order[p]);
  const [a,b]=cols[plane];
  rows.forEach((s,i)=>{const u=s[a] as number,v=s[b] as number;if(u>=u0&&u<=u1&&v>=v0&&v<=v1)assert.ok(got.has(i),`plane ${plane} misses ${s[1]}`)});
 }
});

test("layer: filters mask rows, colours and controllers are packed per row",()=>{
 const rows=catalogue(300),atlas=buildAtlas(rows),stars=rows.filter((_,i)=>i%2===0);
 const layer=buildLayer(atlas,stars,s=>s[5]>=0?"#ffb55a":"#62809c",s=>s[5]>=0?"#ffb55a":"");
 assert.equal(layer.count,stars.length);
 assert.ok(isShown(atlas,layer,rows[0])&&!isShown(atlas,layer,rows[1]));
 assert.equal(layer.rgb[2],rows[2][5]>=0?0xffb55a:0x62809c);
 assert.equal(layer.ctrl[2],rows[2][5]>=0?0xffb55a:-1);
 // Any order still resolves through the slot map.
 const reversed=buildLayer(atlas,[...stars].reverse(),()=>"#ffffff",()=>"");
 assert.deepEqual(reversed.mask,layer.mask);
});

test("sector columns count visible systems, populated ones and controller shares",()=>{
 const rows=[star("1","A",0,0,0,10,0),star("2","B",100,900,100,0,0),star("3","C",10,-30,10,5,1),star("4","D",-9530,0,19808,1,2)];
 const atlas=buildAtlas(rows),layer=buildLayer(atlas,rows,()=>"#123456",s=>["#ff0000","#00ff00",""][s[5]]??"");
 const cols=sectorColumns(atlas,layer,0),sol=cols.get(39*4096+18)!;
 assert.equal(cols.size,2);
 assert.equal(sol.count,3);assert.equal(sol.populated,2);
 assert.equal(sol.hidden,32);                       // y sector with most systems (A, B in 32; C at y -30 is 31)
 assert.deepEqual(sol.shares,[[0xff0000,1],[0x00ff00,1]]);
 assert.equal(cols.get(31*4096+34)!.shares.length,0);
});

test("rasteriser: counts on-screen stars, fills pick cells, leaves the buffer clean",()=>{
 const rows=catalogue(3000),atlas=buildAtlas(rows),layer=buildLayer(atlas,rows,()=>"#ffffff",()=>"");
 const w=400,h=300,cam={x:0,y:0,span:2000},px=new Uint32Array(w*h),r=makeRaster(w,h,px);
 const visible=rasterize(atlas,layer,0,cam,r,lookFor(w/cam.span));
 const k=w/cam.span,expect=rows.filter(s=>{const x=w/2+s[2]*k,y=h/2-s[4]*k;return x>=0&&y>=0&&x<w&&y<h}).length;
 assert.equal(visible,expect);
 assert.equal(r.cnt.reduce((a,b)=>a+b,0),expect);
 assert.ok(r.nt>0&&px.some(v=>v!==0));
 clearRaster(r);
 assert.ok(px.every(v=>v===0));
 assert.equal(rasterize(atlas,layer,0,{x:1e6,y:0,span:100},r,lookFor(4)),0);
});

test("tone map: dense fields keep structure below white and turn warm, a lone star stays cool",()=>{
 // 400 systems on one pixel, 40 on another, one alone; plain white map colour, 1 px per ly.
 const rows:Star[]=[];
 for(let i=0;i<400;i++)rows.push(star(String(i),"A"+i,0,0,0,1000));
 for(let i=0;i<40;i++)rows.push(star(String(1000+i),"B"+i,100,0,0,1000));
 rows.push(star("5000","C",-100,0,0,1000));
 const w=400,h=300,px=new Uint32Array(w*h),r=makeRaster(w,h,px),at=(x:number)=>{const v=px[150*w+200+x];return [v&255,(v>>8)&255,(v>>16)&255]};
 const atlas=buildAtlas(rows),plain=buildLayer(atlas,rows,()=>"#ffffff",()=>"");
 assert.equal(rasterize(atlas,plain,0,{x:0,y:0,span:w},r,lookFor(1)),441);
 const [core,cluster,lone]=[at(0),at(100),at(-100)];
 assert.ok(r.exposure>=400);                                 // white point from the densest pixel, not a fixed sum
 assert.ok(cluster[0]<235&&cluster[0]>cluster[2]+40);        // 40 systems: amber, well below white
 assert.ok(core[0]>cluster[0]);                              // the core stays the brightest
 assert.ok(lone[2]>=lone[0]&&lone[2]>40);                     // a lone system: visible and cool
 clearRaster(r);
 // With a controller layer the dense glow takes the bucket's leading Power colour at sector scale.
 const green=buildLayer(atlas,rows,()=>"#ffffff",()=>"#00ff00");
 assert.equal(green.lead[0],0x00ff00);
 rasterize(atlas,green,0,{x:0,y:0,span:w},r,lookFor(1));
 const tinted=at(100);assert.ok(tinted[1]>tinted[0]&&tinted[1]>tinted[2]);
 clearRaster(r);
 assert.ok(buildLayer(atlas,rows,()=>"#ffffff",()=>"").lead.every(v=>v===-1));
});

test("permit list matches the catalogue fixture and lookup is exact, case-insensitive",()=>{
 const doc=JSON.parse(readFileSync(new URL("./permit-names.fixture.json",import.meta.url),"utf8")) as {permitSystems:string[]};
 assert.deepEqual([...PERMIT_SYSTEMS].sort(),[...doc.permitSystems].sort());
 assert.ok(permitLocked(star("10477373803","Sol",0,0,0)));
 assert.ok(permitLocked(star("1","shinrarta dezhra",0,0,0)));
 assert.ok(!permitLocked(star("2","Polaris Australis",0,0,0)));
});
// ---- live systems (director map reply `live`, server DirectorLive.cs)
const NEW="18032015633685171",FAR="18014398509482001";   // above 2^53: two addresses one apart as doubles would collide
const liveReply=(rows:unknown[])=>({format:1,now:1,truncated:2,rows});
const colony=(system:string,stage:string,xyz:[number,number,number],extra:Partial<LiveRow>={})=>({system,name:"",kind:"colony",stage,xyz,est:0,since:1,...extra});

test("parseLive tolerates an older server and drops malformed rows",()=>{
 for(const old of [undefined,null,{},{format:2,rows:[]},{format:1,rows:"x"}])assert.deepEqual(parseLive(old),{rows:[],truncated:0});
 const live=parseLive(liveReply([colony(NEW,"building",[1,2,3]),colony("12.5","building",[1,2,3]),colony("0","building",[1,2,3]),
  {...colony("77","building",[1,2,3]),system:77},colony("78","building",[1,Number.NaN,3]),{...colony("79","x",[1,2,3]),kind:"bank"},colony("80","claimed",[1,2] as never)]));
 assert.deepEqual(live.rows.map(r=>r.system),[NEW]);
 assert.equal(live.truncated,2);
 // Nested members are rebuilt with safe types, so the panel never calls a method on a wrong one.
 const odd=parseLive(liveReply([{...colony("5","building",[0,0,0]),arrived:"x",facilities:[null,{name:7,built:"yes"}],port:{population:"many"},depot:{provided:"4"}}])).rows[0];
 assert.deepEqual([odd.arrived,odd.facilities,odd.port?.population,odd.depot?.provided],[undefined,[{name:"",planetary:false,built:false}],0,0]);
});

test("map discovers new stars and fills missing names without overwriting known stars or duplicating colonies",()=>{
 const data=[star("1","Published",0,0,0),star("2","",1,2,3)];
 const live=parseLive(liveReply([colony("9007199254740993","building",[1,2,3],{name:"New home"})])).rows;
 const surveys={format:1,rows:[
  ["1","Another name",90,90,90,true],["2","Filled",7,8,9,false],["9007199254740993","Seen here",30,40,50,true],
  ["9","First visit",0,0,20,true],["9","Earlier",2,3,4,false],["9","Last visit",20,-1,40,true],
  ["3","Sky",20,30,40,false],["4","",1,2,3,true],["5","Wrong",0,NaN,0,true],[6,"Numeric",0,0,0,true],
  ["7","Invalid",0,0,150000,false],["36028797018963968","Not a system",0,0,0,false]],truncated:5};
 const merged=mergeMap(data,live,surveys,null);
 assert.equal(merged.rows[0],data[0]);assert.equal(data[1][1],"");
 assert.deepEqual(merged.rows.slice(1).map(s=>s.slice(0,5)),[["2","Filled",1,2,3],["9007199254740993","New home",30,40,50],["9","Last visit",20,-1,40],["3","Sky",20,30,40]]);
 assert.deepEqual([...merged.added],["9007199254740993","9","3"]);assert.equal(merged.surveyTruncated,5);
 assert.equal(merged.observed.get("9")?.local,true);
 assert.equal(liveMatch("9","surveys",merged.flags,merged.fronts,merged.observed),true);
 assert.equal(liveMatch("9","mine",merged.flags,merged.fronts,merged.observed),false);
 assert.equal(mergeMap(data,[],undefined,undefined).rows,data)
});

test("AX fronts resolve exact addresses or names, deduplicate, keep estimates explicit and stay out of replay",()=>{
 const data=[star("1","Deciat",2,3,4),star("2","Asterope",100,0,10)];
 const m=mergeMap(data,[],undefined,[
  {system:"",name:"deCIat",stage:"Invasion",dynamic:false},{system:"1",stage:"Alert",dynamic:true},
  {system:"2",stage:"Incursion",dynamic:true,score:2,threshold:4,due:101},
  {system:"3",stage:"Recovery",dynamic:true,name:"New",xyz:[30,0,90],est:8},
  {system:"4",stage:"Alert",dynamic:false},{system:"",name:"Unmapped",stage:"Alert",dynamic:false},
  {system:"1",stage:"__proto__",dynamic:true},{system:"5",stage:"Bogus",dynamic:true},{}]);
 assert.equal(m.fronts.size,3);assert.equal(m.unmapped,2);assert.equal(m.fronts.get("1")?.stage,"Invasion");
 assert.equal(m.fronts.get("2")?.threshold,4);assert.equal(m.fronts.get("3")?.est,8);
 assert.deepEqual(m.rows[2],["3","New",30,0,90,-1,0,0,"",""]);
 assert.equal(m.rows[2][7],0);assert.equal(liveMatch("2","ax",m.flags,m.fronts,m.observed),true);
 assert.equal(liveMatch("9","ax",m.flags,m.fronts,m.observed),false);
 assert.equal(liveMatch("9","ax",undefined,m.fronts,m.observed),true)
});

test("mergeLive appends new systems, flags catalogue ones and keeps 64-bit addresses exact",()=>{
 const rows=[star("10477373803","Sol",0,0,0,1),star("9007199254740993","Orchid",1.5,-2,3,10)];
 const live=parseLive(liveReply([
  colony(NEW,"established",[30,-1,40],{name:"Fresh Start",port:{name:"P",faction:"F",economy:"Colony",population:12000,operational:1}}),
  colony("9007199254740993","building",[99,99,99]),                       // in the catalogue: its catalogue coordinates win
  {system:"9007199254740993",name:"",kind:"npc",stage:"arrived",xyz:[0,0,0],est:17,since:1,arrived:["Wanderers"]},  // a colony row wins
  {system:FAR,name:"",kind:"npc",stage:"takeover",xyz:[-100,5,200],est:17.32,since:1,controller:"Raiders"},
 ])).rows;
 const merged=mergeLive(rows,live);
 // NPCs never create systems: the NPC row the catalogue lacks is dropped and counted, never drawn as a nameless guess.
 assert.equal(merged.rows.length,3);
 assert.deepEqual([[...merged.added],merged.skipped,merged.flags.has(FAR)],[[NEW],1,false]);
 const fresh=merged.rows.find(s=>s[0]===NEW)!;
 assert.deepEqual(fresh,[NEW,"Fresh Start",30,-1,40,-1,12000,0,"",""]);
 assert.equal(merged.rows.find(s=>s[0]===FAR),undefined);
 assert.equal(merged.flags.get("9007199254740993")!.kind,"colony");
 assert.deepEqual(merged.rows.filter(s=>s[0]==="9007199254740993"),[rows[1]]);
 assert.deepEqual([NEW,"9007199254740993"].map(a=>liveKind(merged.flags.get(a)!)),["mine","building"]);
 assert.equal(liveKind(live[3]),"npc");
 // Nothing new: the very same array, so the index is not rebuilt for flags alone.
 assert.equal(mergeLive(rows,[live[1]]).rows,rows);
 assert.equal(mergeLive(rows,[]).rows,rows);
});

test("live systems enter the spatial index once and sector columns count them",()=>{
 const rows=[star("10477373803","Sol",0,0,0,1),star("2","Near",5,0,5)];
 const live=parseLive(liveReply([colony(NEW,"established",[20,0,20]),colony("3","claimed",[40,0,40]),
  {system:"2",name:"",kind:"npc",stage:"arrived",xyz:[5,0,5],est:0,since:1},colony(FAR,"building",[-9530,-910,19808])])).rows;
 const merged=mergeLive(rows,live),atlas=buildAtlas(merged.rows);
 assert.equal(atlas.n,5);
 const code=(s:Star)=>{const r=merged.flags.get(s[0]);return r?LIVE_CODE[liveKind(r)]:0};
 const layer=buildLayer(atlas,merged.rows,()=>"#ffffff",()=>"",code);
 assert.equal(layer.lives,4);
 assert.equal(layer.live[atlas.slot.get(merged.rows.find(s=>s[0]===NEW)!)!],LIVE_CODE.mine);
 const cols=sectorColumns(atlas,layer,0),sol=cols.get(39*4096+18)!,colonia=cols.get(31*4096+34)!;
 assert.deepEqual([sol.count,sol.live,sol.mine],[4,3,2]);
 assert.deepEqual([colonia.live,colonia.mine],[1,1]);
 assert.ok(Math.abs(sol.lu-65/3)<1e-9&&Math.abs(sol.lv-65/3)<1e-9);   // badge anchor: mean of 5, 20 and 40 on x and z
 // A filter that hides a live system removes it from the counts.
 const hidden=buildLayer(atlas,merged.rows.filter(s=>s[0]!=="3"),()=>"#ffffff",()=>"",code);
 assert.deepEqual([sectorColumns(atlas,hidden,0).get(39*4096+18)!.live,hidden.lives],[2,3]);
});

test("thousands of live rows merge in linear time",()=>{
 const rows:Star[]=[];for(let i=0;i<150000;i++)rows.push(star(String(10_000_000_000+i),"",i%900,0,i%700));
 const live=[];for(let i=0;i<5000;i++)live.push({system:String(i%2?10_000_000_000+i*7:20_000_000_000+i),name:"",kind:i%3?"npc":"colony",stage:"arrived",xyz:[i,0,i],est:1,since:1});
 const t0=Date.now(),merged=mergeLive(rows,parseLive(liveReply(live)).rows);
 assert.deepEqual([merged.rows.length,merged.skipped],[150834,1666]);   // 834 colonies appended, 1666 NPC rows outside the catalogue dropped
 assert.ok(Date.now()-t0<500,String(Date.now()-t0));
});
