// 真前端链路验证：真登录 → 真 SignalR → 真 Send → 模型(脚本化)调 run_action_flow → 真 Gitea 两步编排。
// 唯一回放的部件是模型（fake-openai-flow.py）；其余为生产代码、生产路径、真外部系统。
import { createRequire } from 'node:module';
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';

const require = createRequire(import.meta.url);
const signalR = require(path.join(process.cwd(), 'web/node_modules/@microsoft/signalr'));

const BASE = 'http://127.0.0.1:8080';
const TEXT = '请运行预定义的多步流程，查询仓库信息。';
const events = [];
const t0 = Date.now();
const stamp = () => `+${String(Date.now() - t0).padStart(5)}ms`;

function log(kind, payload) {
  const entry = { at: stamp(), kind, payload };
  events.push(entry);
  console.log(`  ${stamp()}  ${kind}  ${JSON.stringify(payload).slice(0, 300)}`);
}

// 1) 真登录
const login = await fetch(`${BASE}/api/auth/login`, {
  method: 'POST',
  headers: { 'Content-Type': 'application/json' },
  body: JSON.stringify({ userName: 'wang', password: 'Demo1234' }),
});
const setCookie = login.headers.get('set-cookie');
if (!login.ok || !setCookie) throw new Error(`登录失败 ${login.status}`);
const cookie = setCookie.split(';')[0];
console.log(`[1] 登录成功 user=wang cookie=${cookie.split('=')[0]}`);

// 2) 真 SignalR 连接
const conn = new signalR.HubConnectionBuilder()
  .withUrl(`${BASE}/hubs/agent`, { headers: { Cookie: cookie }, skipNegotiation: false, transport: 3 })
  .configureLogging(signalR.LogLevel.Warning)
  .build();

for (const name of ['ReceiveConversation', 'ReceiveDelta', 'ReceiveSources', 'ReceiveTool',
  'ReceiveDone', 'ReceiveStopped', 'ReceiveRefusal', 'Error']) {
  conn.on(name, (p) => log(name, p));
}

await conn.start();
console.log(`[2] SignalR 已连接 state=${conn.state}`);

// 3) 发文本
const clientMessageId = crypto.randomUUID();
console.log(`[3] clientMessageId=${clientMessageId}  text="${TEXT}"`);

const done = new Promise((resolve, reject) => {
  const timer = setTimeout(() => reject(new Error('等待 ReceiveDone 超时 40s')), 40000);
  conn.on('ReceiveDone', (p) => { clearTimeout(timer); resolve(p); });
  conn.on('Error', (p) => { clearTimeout(timer); reject(new Error('收到 Error: ' + JSON.stringify(p))); });
});

await conn.invoke('Send', { conversationId: null, text: TEXT, clientMessageId });
console.log('[4] Send 已 invoke');

const result = await done;
console.log('[5] ReceiveDone:');
console.log(JSON.stringify(result, null, 2));

await conn.stop();
console.log('[6] 连接已关闭');

// 4) 落盘事件流
const out = path.join(process.cwd(), 'artifacts/e2e/flow-live-run.json');
fs.mkdirSync(path.dirname(out), { recursive: true });
fs.writeFileSync(out, JSON.stringify({ clientMessageId, text: TEXT, events, result }, null, 2));
console.log(`[7] 事件流已写入 ${out}`);
