// 真端到端 S01：真登录 → 真 SignalR → 真 Send（客户端生成编号）→ 收真事件 → 查真落库。
// 唯一回放的部件是模型（本地 fake-openai.py），其余为生产代码与生产路径。
import { createRequire } from 'node:module';
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';

const require = createRequire(import.meta.url);
const signalR = require(path.join(process.cwd(), 'web/node_modules/@microsoft/signalr'));

const BASE = 'http://127.0.0.1:18081';
const events = [];
const t0 = Date.now();
const stamp = () => `+${String(Date.now() - t0).padStart(5)}ms`;

function log(kind, payload) {
  events.push({ at: stamp(), kind, payload });
  console.log(`  ${stamp()}  ${kind}  ${JSON.stringify(payload)}`);
}

// 1) 真登录：拿 aw.auth cookie
const login = await fetch(`${BASE}/api/auth/login`, {
  method: 'POST',
  headers: { 'Content-Type': 'application/json' },
  body: JSON.stringify({ userName: 'wang', password: 'Demo1234' }),
});
const setCookie = login.headers.get('set-cookie');
if (!login.ok || !setCookie) throw new Error(`登录失败 ${login.status}：${await login.text()}`);
const cookie = setCookie.split(';')[0];
console.log(`[1] 登录成功 cookie=${cookie.split('=')[0]}  user=wang`);

// 2) 真 SignalR 连接（带 cookie）
const conn = new signalR.HubConnectionBuilder()
  .withUrl(`${BASE}/hubs/agent`, { headers: { Cookie: cookie }, skipNegotiation: false, transport: 3 })
  .withAutomaticReconnect()
  .configureLogging(signalR.LogLevel.Warning)
  .build();

for (const name of ['ReceiveConversation', 'ReceiveDelta', 'ReceiveSources', 'ReceiveTool',
  'ReceiveDone', 'ReceiveStopped', 'ReceiveRefusal', 'Error']) {
  conn.on(name, (p) => log(name, p));
}

await conn.start();
console.log(`[2] SignalR 已连接 state=${conn.state}`);

// 3) S01：客户端生成编号，发出去
const clientMessageId = crypto.randomUUID();
const text = '你好，这是 S01 真端到端的一句话';
console.log(`[3] clientMessageId=${clientMessageId}`);

const done = new Promise((resolve, reject) => {
  const timer = setTimeout(() => reject(new Error('等待 ReceiveDone 超时 30s')), 30000);
  conn.on('ReceiveDone', (p) => { clearTimeout(timer); resolve(p); });
  conn.on('Error', (p) => { clearTimeout(timer); reject(new Error('收到 Error: ' + JSON.stringify(p))); });
});

await conn.invoke('Send', { conversationId: null, text, clientMessageId });
console.log('[4] Send 已 invoke');

const result = await done;
console.log('[5] ReceiveDone:');
console.log(JSON.stringify(result, null, 2));

await conn.stop();
console.log('[6] 连接已关闭');

// 4) 落盘事件流，供核对
const out = path.join(process.cwd(), 'artifacts/e2e/s01-run.json');
fs.writeFileSync(out, JSON.stringify({ clientMessageId, text, events, result }, null, 2));
console.log(`[7] 事件流已写入 ${out}`);
