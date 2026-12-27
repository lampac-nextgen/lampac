const vm=require('vm'),fs=require('fs'),assert=require('assert/strict');
const src=fs.readFileSync(process.argv[2] || require('node:path').join(__dirname, '../plugins/gst.js'),'utf8').replaceAll('{localhost}','https://lampac.test').replaceAll('{token}','');
function harness(apple=true) {
 const events=()=>{let m=new Map();return {follow:(n,f)=>{if(!m.has(n))m.set(n,[]);m.get(n).push(f)},fire:(n,e)=>{for(const f of m.get(n)||[])f(e)},count:n=>(m.get(n)||[]).length}};
 const pe=events(),ve=events(),de=events(),we=events();
 let video, work=null, opened=false, swaps=[],fetches=[],pending=[], notices=[],destroyed=0;
 function newVideo(){let v=events();return {currentTime:0,duration:125,seeking:false,paused:false,pause(){this.paused=true;},addEventListener:v.follow,removeEventListener(){},fire:v.fire}}
 video=newVideo();
 const doc={hidden:false,addEventListener:de.follow};
 const Lampa={
  Player:{listener:pe,playdata:()=>work,opened:()=>opened},
  PlayerVideo:{listener:ve,video:()=>video,saveParams:()=>({sub:2,track:1}),setParams:p=>assert.equal(p.sub,2),destroy(){destroyed++;},url(u){swaps.push(u);video=newVideo();}},
  Reguest:function(){this.timeout=()=>{};this.native=()=>{}},
  Utils:{putScriptAsync(){},addUrlComponent:(u,q)=>u+(u.includes('?')?'&':'?')+q},
  Storage:{get:(k,d)=>d||''}, Base64:{encode:s=>Buffer.from(s).toString('base64')},
  Noty:{show:m=>notices.push(m)}
 };
 const ctx={Lampa,document:doc,window:{addEventListener:we.follow},navigator:{userAgent:apple?'iPhone':'Linux',platform:'',maxTouchPoints:0},location:{href:'https://lampac.test/'},URL,AbortController,console,Promise, setTimeout:()=>123,clearTimeout(){},setInterval:()=>321,clearInterval(){},
 fetch(url,opt){fetches.push(url);return new Promise((resolve,reject)=>pending.push({url,opt,resolve,reject}));}};
 vm.runInNewContext(src,ctx);
 const direct=(id='11',audio='2')=>({url:'https://lampac.test/gst/'+id+'/master.m3u8?audio='+audio,url_orig:'http://example.test/test.mkv',timeline:{time:42,stop_recording:false}});
 const start=data=>{work=data;opened=true;pe.fire('start',data);pe.fire('ready',data)};
 const close=()=>{opened=false;pe.fire('destroy',{});work=null};
 const reply=(status,url='https://lampac.test/gst/22/master.m3u8?audio=2')=>{assert(pending.length);pending.shift().resolve({ok:status===200,status,url,text:async()=> '#EXTM3U'})};
 return {pe,ve,de,we,doc,ctx,direct,start,close,reply,fetches,pending,notices,swaps,get video(){return video},get destroyed(){return destroyed}};
}
const flush=()=>new Promise(r=>setImmediate(r));
const fatal={fatal:true,error:'details [fragLoadError] fatal [true]'};
(async()=>{
 let h=harness(false);assert.equal(h.pe.count('start'),0);console.log('PASS non-Apple unchanged');
 h=harness();let d=h.direct();h.start(d);h.video.currentTime=42;h.ve.fire('timeupdate',{current:42});
 h.ve.fire('pause',{});h.doc.hidden=true;h.de.fire('visibilitychange');h.doc.hidden=false;h.de.fire('visibilitychange');
 h.reply(404);await flush();assert.equal(h.swaps.length,0);assert.equal(h.fetches.length,1);
 h.video.fire('play');assert.equal(h.fetches.length,2);assert(h.fetches[1].includes('audio=2'));h.reply(200);await flush();
 assert.equal(h.swaps.length,1);assert.equal(d.timeline.stop_recording,true);h.ve.fire('loadeddata',{});assert.equal(h.video.currentTime,42);assert.equal(d.timeline.stop_recording,false);
 h.ve.fire('error',fatal);await flush();assert.equal(h.fetches.length,2);console.log('PASS pause survives background, one recovery with position/track and no loop');
 h=harness();d=h.direct();h.start(d);h.video.currentTime=87;h.ve.fire('timeupdate',{current:87});h.ve.fire('error',fatal);h.ve.fire('error',fatal);
 assert.equal(h.fetches.length,1);h.reply(200);await flush();h.ve.fire('loadeddata',{});assert.equal(h.video.currentTime,87);h.ve.fire('timeupdate',{current:100});h.ve.fire('error',fatal);assert.equal(h.fetches.length,2);console.log('PASS bounded fatal retry resets only after 10s playback');
 h=harness();d=h.direct();h.start(d);h.video.currentTime=26;h.ve.fire('error',fatal);h.close();h.start(h.direct('99'));h.reply(200);await flush();assert.equal(h.swaps.length,0);console.log('PASS stale response after close cannot touch new item');
 h=harness();d=h.direct();h.start(d);h.video.currentTime=66;h.ve.fire('error',fatal);h.ve.fire('pause',{});h.reply(200);await flush();assert.equal(h.swaps.length,0);h.video.fire('play');h.reply(200);await flush();h.ve.fire('loadeddata',{});assert.equal(h.video.currentTime,66);console.log('PASS pause during network recovery respected');
 h=harness();d=h.direct();d.url='https://lampac.test/gst/start.m3u8?linkencode=abc&audio=3';h.start(d);assert.equal(h.fetches.length,1);assert(h.fetches[0].includes('audio=3'));h.reply(200,'https://lampac.test/gst/33/master.m3u8?audio=3');await flush();h.doc.hidden=false;h.de.fire('visibilitychange');assert(h.fetches[1].includes('/33/heartbeat'));h.reply(200);await flush();assert.equal(h.swaps.length,0);console.log('PASS next episode resolves correct current ID without reload');
 h=harness();d=h.direct();delete d.timeline;h.start(d);h.video.currentTime=15;h.ve.fire('error',fatal);h.reply(200);await flush();h.ve.fire('loadeddata',{});assert.equal(h.video.currentTime,15);console.log('PASS no-timeline fallback');
 h=harness();d=h.direct();d.error=()=>{};h.start(d);h.ve.fire('error',fatal);assert.equal(h.fetches.length,0);console.log('PASS existing custom recovery not overridden');
 h=harness();d=h.direct();h.start(d);h.ve.fire('error',fatal);h.reply(200,'https://untrusted.test/gst/22/master.m3u8');await flush();assert.equal(h.swaps.length,0);assert.equal(h.notices.length,1);console.log('PASS rejects foreign redirect');
 console.log('RESULT 9/9 PASS');
})().catch(e=>{console.error(e);process.exit(1)});
