/* 工作室离线预览用的「假后端」：在浏览器里复刻 StudioApi / WeeklyPlanner / ExamScanner 的单双周逻辑，
 * 让 Web/studio.html 不依赖 ClassIsland 就能运行与截图。仅用于预览，不会被打包进插件。 */
(function(){
const clone=o=>JSON.parse(JSON.stringify(o));
const pad=n=>String(n).padStart(2,'0');
const ymd=d=>d.getFullYear()+'-'+pad(d.getMonth()+1)+'-'+pad(d.getDate());
const parse=t=>{const[a,b,c]=t.split('-').map(Number);return new Date(a,b-1,c)};
const mondayOf=d=>{const x=new Date(d.getFullYear(),d.getMonth(),d.getDate());x.setDate(x.getDate()-((x.getDay()+6)%7));return x};
const addD=(d,n)=>{const x=new Date(d);x.setDate(x.getDate()+n);return x};
const wdOf=d=>(d.getDay()+6)%7+1;
const WN='一二三四五六日';
const t2m=t=>{const[a,b]=t.split(':').map(Number);return a*60+b},m2t=m=>pad(Math.floor(m/60))+':'+pad(m%60);

/* ---- 设置：默认「跟随 ClassIsland」，并假设 ClassIsland 的单周起始日为 2026-02-23 ---- */
const S={WeekParitySource:'classisland',WeekParityBaseDate:'',WeekParityMode:'all',SemesterStart:'2026-02-23',ConflictMinGapMinutes:5,Keywords:'周测,月考',ClassName:'高二(3)班'};
const CI_START=parse('2026-02-23');
function info(date){
 const cur=mondayOf(date);let note='';
 const weekNo=o=>{const n=Math.floor((cur-mondayOf(o))/6048e5)+1;return n>=1?n:null};
 const sem=S.SemesterStart?parse(S.SemesterStart):null;
 if(S.WeekParitySource==='classisland'){const w=Math.floor((cur-CI_START)/6048e5);const pos=((w%2)+2)%2+1;
  return{parity:pos===1?'odd':'even',source:'classisland',sourceText:'ClassIsland 多周轮换（两周）',weekNo:sem?weekNo(sem):null,reliable:true,note:''}}
 const base=S.WeekParityBaseDate?parse(S.WeekParityBaseDate):null;
 if(base||sem){const o=base||sem,w=Math.floor((cur-mondayOf(o))/6048e5);
  return{parity:((w%2)+2)%2===0?'odd':'even',source:base?'custom':'semester',sourceText:base?`自定义基准日 ${S.WeekParityBaseDate}（该周 = 单周）`:`学期开始日 ${S.SemesterStart}（该周 = 单周）`,weekNo:weekNo(sem||o),reliable:true,note}}
 const w=Math.floor((cur-new Date(2001,0,1))/6048e5);
 return{parity:((w%2)+2)%2===0?'odd':'even',source:'default',sourceText:'未设置基准日（按默认连续周次推算，可能与学校实际不符）',weekNo:null,reliable:false,note:'尚未设置基准日，请在「单双周」面板里点击「这周是单周 / 双周」校准。'}}

/* ---- 周计划文档 ---- */
const mk=(weekday,start,duration,subject,parity,extra)=>Object.assign({id:Math.random().toString(36).slice(2,10),weekday,start,duration,subject,title:'',room:'',keywords:'',parity,reminderPlan:'',stageTemplate:'',enabled:true,skipDates:[],forceDates:[],note:'',kind:'周测'},extra||{});
let DOC={version:1,slots:[mk(1,'07:30',20,'英语','all',{title:'英语听写',kind:'听写'}),mk(2,'15:40',40,'语文','all'),mk(3,'14:00',45,'数学','all',{room:'高二3班'}),mk(3,'14:30',45,'生物','odd'),mk(4,'16:00',45,'化学','odd',{room:'实验楼 B2'}),mk(4,'16:00',45,'政治','even'),mk(5,'15:30',30,'英语','odd'),mk(5,'15:30',30,'物理','even')],
 templates:[['周测 45 分钟','周测',45,true],['周测 60 分钟','周测',60,false],['月考 90 分钟','月考',90,false],['随堂测 15 分钟','随堂测',15,true],['限时练 30 分钟','限时练',30,true]].map(([name,kind,duration,favorite])=>({name,kind,duration,favorite,subject:'',parity:'all',reminderPlan:'',stageTemplate:''}))};
let SAVED=clone(DOC);

const normP=r=>{const t=String(r==null?'':r).trim().toLowerCase();return['单','单周','odd','o','1'].includes(t)?'odd':['双','双周','even','e','2'].includes(t)?'even':'all'};
function normalize(doc){const ids=new Set();doc.slots.forEach(x=>{x.weekday=Math.min(7,Math.max(1,x.weekday|0));x.duration=Math.min(600,Math.max(1,x.duration|0));x.subject=(x.subject||'').trim();x.parity=normP(x.parity);
 const cd=a=>[...new Set((a||[]).filter(d=>/^\d{4}-\d{2}-\d{2}$/.test(d)))].sort();x.skipDates=cd(x.skipDates);x.forceDates=cd(x.forceDates);if(!x.id||ids.has(x.id))x.id=Math.random().toString(36).slice(2,10);ids.add(x.id)});return doc}
const end=x=>t2m(x.start)+x.duration;
function status(x,date,parity){const k=ymd(date);if(x.skipDates.includes(k))return'skip';if(x.forceDates.includes(k))return'force';if(!x.enabled)return'off';if(x.weekday!==wdOf(date))return'weekday';if(x.parity!=='all'&&x.parity!==parity)return'parity';return'on'}
const occ=(doc,date,parity)=>doc.slots.filter(x=>x.subject&&['on','force'].includes(status(x,date,parity)));
const PL={all:'每周',odd:'单周',even:'双周'};
function validate(doc){const out=[],gap=S.ConflictMinGapMinutes;
 doc.slots.forEach(x=>{if(!x.subject)out.push({level:'error',slotId:x.id,message:'未填写科目，无法识别（该槽位不会触发考试模式）',fixKind:'delete',fixArg:''});if(end(x)>1440)out.push({level:'error',slotId:x.id,message:`周${WN[x.weekday-1]} ${x.start} 起 ${x.duration} 分钟会跨过午夜`,fixKind:'trim',fixArg:String(1440-t2m(x.start))});
  const both=x.skipDates.filter(d=>x.forceDates.includes(d));if(both.length)out.push({level:'warn',slotId:x.id,message:`「${x.subject}」的 ${both.join('、')} 同时被设为停用与强制启用（停用优先）`,fixKind:'dropforce',fixArg:both.join(',')})});
 const live=doc.slots.filter(x=>x.enabled&&x.subject);
 for(let i=0;i<live.length;i++)for(let j=i+1;j<live.length;j++){const a=live[i],b=live[j];if(a.weekday!==b.weekday)continue;if(a.parity!=='all'&&b.parity!=='all'&&a.parity!==b.parity)continue;
  const scope=a.parity==='all'&&b.parity==='all'?'':`（${PL[a.parity!=='all'?a.parity:b.parity]}）`;
  if(a.start===b.start&&a.subject===b.subject&&a.duration===b.duration){out.push({level:'warn',slotId:b.id,message:`周${WN[a.weekday-1]} ${a.start} 的「${a.subject}」重复安排${scope}`,fixKind:'delete',fixArg:''});continue}
  const[f,s]=t2m(a.start)<=t2m(b.start)?[a,b]:[b,a];
  if(end(f)>t2m(s.start))out.push({level:'error',slotId:s.id,message:`周${WN[a.weekday-1]}${scope} 「${f.subject}」(${f.start}-${m2t(end(f))}) 与「${s.subject}」(${s.start}) 时间重叠`,fixKind:'shift',fixArg:m2t(end(f))});
  else if(gap>0&&t2m(s.start)-end(f)<gap)out.push({level:'warn',slotId:s.id,message:`周${WN[a.weekday-1]}${scope} 「${f.subject}」与「${s.subject}」间隔不足 ${gap} 分钟`,fixKind:'',fixArg:''})}
 const days=[...new Set(doc.slots.filter(x=>x.subject).flatMap(x=>x.forceDates))];
 days.forEach(k=>{const day=parse(k),p=info(day).parity,o=occ(doc,day,p);for(let i=0;i<o.length;i++)for(let j=i+1;j<o.length;j++){const a=o[i],b=o[j];
  const nat=x=>x.enabled&&x.weekday===wdOf(day)&&(x.parity==='all'||x.parity===p);const af=status(a,day,p)==='force'&&!nat(a),bf=status(b,day,p)==='force'&&!nat(b);
  if((!af&&!bf)||!(t2m(a.start)<end(b)&&t2m(b.start)<end(a)))continue;const fo=af?a:b,ot=af?b:a;out.push({level:'error',slotId:fo.id,message:`${k} 强制启用的「${fo.subject}」(${fo.start}) 与当天「${ot.subject}」(${ot.start}) 时间重叠`,fixKind:'dropforce',fixArg:k})}});
 const lim=addD(new Date(),-30);const stale=doc.slots.reduce((n,x)=>n+x.skipDates.concat(x.forceDates).filter(d=>parse(d)<lim).length,0);if(stale)out.push({level:'info',slotId:'',message:`有 ${stale} 个已过去 30 天以上的例外日期，可以清理`,fixKind:'prune',fixArg:'30'});
 return out}
function weekView(doc,any){const mon=mondayOf(any),days=[];for(let i=0;i<7;i++){const d=addD(mon,i),k=ymd(d),inf=info(d),p=inf.parity;
  const items=occ(doc,d,p).sort((a,b)=>a.start.localeCompare(b.start)).map(x=>({id:x.id,subject:x.subject,title:x.title,start:x.start,end:m2t(end(x)),duration:x.duration,room:x.room,kind:x.kind,forced:x.forceDates.includes(k)&&status(x,d,p)==='force'}));
  const states={};doc.slots.forEach(x=>{if(x.weekday===i+1||x.forceDates.includes(k)||x.skipDates.includes(k))states[x.id]=status(x,d,p)});
  const skipped=doc.slots.filter(x=>x.skipDates.includes(k)&&x.enabled&&x.weekday===i+1&&(x.parity==='all'||x.parity===p)).map(x=>({id:x.id,subject:x.subject,start:x.start}));
  days.push({date:k,weekday:i+1,parity:p,parityText:p==='odd'?'单周':'双周',weekNo:inf.weekNo,items,skipped,states})}
 const f=info(mon);return{monday:ymd(mon),parity:f.parity,parityText:PL[f.parity],weekNo:f.weekNo,source:f.source,reliable:f.reliable,days}}
function parityPanel(date){const mon=mondayOf(date),c=info(mon);return{current:{parity:c.parity,text:c.parity==='odd'?'单周':'双周',source:c.source,sourceText:c.sourceText,weekNo:c.weekNo,reliable:c.reliable,note:c.note},source:S.WeekParitySource,baseDate:S.WeekParityBaseDate,semesterStart:S.SemesterStart,mode:S.WeekParityMode,
 weeks:Array.from({length:10},(_,i)=>{const m=addD(mon,(i-2)*7),p=info(m);return{monday:ymd(m),parity:p.parity,weekNo:p.weekNo,current:i===2}})}}
function parseText(text,existing,defPar){const fb=normP(defPar),rows=[],same=(a,b)=>a.weekday===b.weekday&&a.start===b.start&&a.subject===b.subject&&a.duration===b.duration&&a.parity===b.parity;
 const re=/^\s*(周[一二三四五六日天]|星期[一二三四五六日天]|[1-7])\s+(\d{1,2})[:：](\d{2})\s*[-—–~～至]\s*(\d{1,2})[:：](\d{2})\s+([^\s@\[]+)(?:\s*@([^\s\[]+))?\s*(?:\[([^\]]+)\])?\s*$/;
 const wd=t=>{t=t.replace('星期','周');if(/^[1-7]$/.test(t))return+t;const i='一二三四五六日天'.indexOf(t[1]);return i<0?0:i>=6?7:i+1};
 String(text||'').replace(/\uFEFF/g,'').split('\n').forEach((raw,idx)=>{raw=raw.replace(/\r$/,'');if(!raw.trim()||raw.startsWith('#'))return;let slot=null,err='';const m=re.exec(raw);
  if(m){const st=+m[2]*60+ +m[3],en=+m[4]*60+ +m[5];if(!wd(m[1])||en<=st||st>=1440||en>1440||+m[3]>59||+m[5]>59)err='星期或时间不合法';else slot=mk(wd(m[1]),m2t(st),en-st,m[6],m[8]?normP(m[8]):fb,{room:m[7]||''})}
  else{const c=raw.split(/[\t,，;]/).map(x=>x.trim());if(c.length<4)err='列数不足（至少需要：星期、开始、时长、科目）';else{const w=wd(c[0]);if(!w)err=`无法识别星期「${c[0]}」`;else if(!/^\d{1,2}:\d{2}$/.test(c[1]))err=`开始时间「${c[1]}」格式应为 HH:mm`;else if(!(+c[2]>=1&&+c[2]<=600))err='时长应为 1—600 分钟';else if(!c[3])err='科目不能为空';else slot=mk(w,m2t(t2m(c[1])),+c[2],c[3],c[6]?normP(c[6]):fb,{title:c[4]||'',room:c[5]||''})}}
  if(!slot){rows.push({line:idx+1,status:'error',message:err,slot:null});return}
  const dup=existing.slots.some(x=>same(x,slot))||rows.some(r=>r.status==='ok'&&same(r.slot,slot));rows.push(dup?{line:idx+1,status:'skip',message:'已存在相同安排，跳过',slot}:{line:idx+1,status:'ok',message:'可导入',slot})});return rows}

const json=(o,s)=>new Response(JSON.stringify(o),{status:s||200,headers:{'Content-Type':'application/json'}});
const _f=window.fetch.bind(window);
window.fetch=async(url,opts)=>{
 const u=new URL(String(url),'http://mock'),p=u.pathname,q=u.searchParams;if(!p.startsWith('/api/'))return _f(url,opts);
 await new Promise(r=>setTimeout(r,25));
 const B=opts&&opts.body?JSON.parse(opts.body):{};const dateOf=v=>v?parse(v):new Date();
 if(!opts||!opts.method||opts.method==='GET'){
  if(p==='/api/planner')return json({doc:DOC,issues:validate(DOC),week:weekView(DOC,dateOf(q.get('date'))),parity:parityPanel(dateOf(q.get('date'))),migrated:true,hasBackup:false,legacyLines:0,parityMode:S.WeekParityMode,keywords:S.Keywords,migrationPreview:null});
  if(p==='/api/planner/parity')return json(parityPanel(dateOf(q.get('date'))));
  if(p==='/api/planner/week')return json(weekView(DOC,dateOf(q.get('date'))));
  if(p==='/api/state')return json({active:false,subject:'',nextExamText:'下一场：周三 14:00 数学（45 分钟）',today:[]});
  if(p==='/api/v14/config')return json({subjects:{数学:{color:'#9ec5ff',icon:'∑'},英语:{color:'#ffd166',icon:'A'},语文:{color:'#ff9fb0',icon:'文'},物理:{color:'#c4a5ff',icon:'⚛'},化学:{color:'#7be0b2',icon:'⚗'},生物:{color:'#d4e88a',icon:'🧬'}}});
  if(p==='/api/v14/preflight')return json({items:[{status:'ok'},{status:'ok'},{status:'warn'}]});
  if(p==='/api/studio/settings')return json({items:Object.entries(S).map(([name,value])=>({name,label:name,group:'exam',kind:'text',simple:true,value,min:0,max:0,help:''})),mode:'simple',favorites:'',groups:{exam:'考试与提醒'}});
  return json({})}
 if(p==='/api/planner'){const a=B.action;
  if(a==='save'||a==='preview'){const doc=normalize(clone(B.doc));if(a==='save'){DOC=doc;SAVED=clone(doc);if(typeof B.keywords==='string')S.Keywords=B.keywords}
   return json({ok:true,week:weekView(doc,dateOf(B.date)),issues:validate(doc),parity:parityPanel(dateOf(B.date))})}
  if(a==='from-lessons')return json({ok:true,slots:[mk(2,'10:05',40,'数学','odd',{note:'由课表复制'}),mk(4,'10:05',40,'数学','even',{note:'由课表复制'}),mk(1,'16:00',30,'英语','all',{note:'由课表复制'})]});
  if(a==='parity-config'){const anchor=mondayOf(dateOf(B.date));
   if(B.calibrate==='odd'||B.calibrate==='even'){S.WeekParitySource='custom';S.WeekParityBaseDate=ymd(B.calibrate==='odd'?anchor:addD(anchor,-7))}
   if(B.source==='classisland'||B.source==='custom')S.WeekParitySource=B.source;
   if(typeof B.baseDate==='string')S.WeekParityBaseDate=B.baseDate.trim();
   if(['all','odd','even'].includes(B.mode))S.WeekParityMode=B.mode;
   return json({ok:true,parity:parityPanel(anchor),week:weekView(DOC,anchor),issues:validate(DOC)})}
  if(a==='import-preview'||a==='import-apply'){const rows=parseText(B.text,B.mode==='replace'?{slots:[]}:DOC,B.defaultParity);
   if(a==='import-apply'){if(B.mode==='replace')DOC.slots=[];rows.filter(r=>r.status==='ok').forEach(r=>DOC.slots.push(r.slot));SAVED=clone(DOC)}
   return json({ok:true,rows,imported:rows.filter(r=>r.status==='ok').length})}
  if(a==='migrate')return json({ok:true,report:{created:0,keptLines:0,errors:0,notes:[],applied:!!B.apply}});
  return json({ok:false,error:'预览环境不支持该操作'},400)}
 return json({ok:true})};
})();
