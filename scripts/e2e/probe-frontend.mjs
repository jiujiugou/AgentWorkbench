import { createRequire } from 'node:module';
import path from 'node:path';
const require = createRequire(import.meta.url);
const { HubConnectionBuilder } = require(path.join(process.cwd(), 'web/node_modules/@microsoft/signalr'));
const BASE='http://127.0.0.1:8080';
const login=await fetch(BASE+'/api/auth/login',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({userName:'wang',password:'Demo1234'})});
const cookie=login.headers.get('set-cookie')?.split(';')[0] ?? '';
console.log('LOGIN',login.status,'cookie=',cookie.slice(0,20));
const conn=new HubConnectionBuilder().withUrl(BASE+'/hubs/agent',{headers:{Cookie:cookie}}).build();
const events=[];
for(const n of ['ReceiveConversation','ReceiveTool','ReceiveDelta','ReceiveCitations','ReceiveDone','Error'])
  conn.on(n,p=>{events.push({t:Date.now(),n,p:JSON.stringify(p).slice(0,180)});});
await conn.start();
const mid=crypto.randomUUID();
await conn.invoke('Send',{conversationId:null,text:'关闭 awadmin 仓库 aw-live-probe 的第 19 条议题',clientMessageId:mid});
await new Promise(r=>setTimeout(r,18000));
console.log('EVENTS',events.length);
for(const e of events) console.log(e.n,e.p);
await conn.stop();
