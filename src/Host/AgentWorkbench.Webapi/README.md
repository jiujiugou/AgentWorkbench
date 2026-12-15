# AgentWorkbench.Webapi

- **适用侧**：应用 ｜ **寿命**：现状（就近维护） ｜ **最后校准**：2026-11-21

组合根模块：宿主 `Program.cs`、Controllers 与 SignalR Hub。

## 界面投影（本模块独有的职责）

`messages`（`conversations` 子表）是**宿主投影，不是底座能力，也不是模型记忆**。
它只回答「浏览器刷新后该显示什么」：由 `Api/AgentHub.cs` 决定写什么、何时写
（`RunAsync` 里 run 前写 user、`SaveAnswerAsync` 收尾写 assistant 且空答复不写），
`ConversationsController` 读，`web/` 消费。

- **性质**：可裁剪的展示层职责。换 CLI / 定时任务 / 无聊天窗的嵌入调用，它就不存在；
  拿掉它底座照常跑，只是刷新看不到历史。所以**归 Host，不归 Core**。

- `Core/Foundation/Persistence` 里的 `ConversationRepository` 只是被借用的通用表读写机制，
  不认识 `messageId`、不认识「刷新」、不认识流式与前端展示结构。**代码在 Core ≠ 职责归 Core**。

- 它和 `chat_messages`（模型上下文）**没有汇合点，也不做一致性承诺**。由此剩下的两个未定边界
  （失败轮要不要留痕、删会话时模型上下文跟不跟着清）见 `docs/core/状态与记忆.md`。

## 输入身份契约（web 传输模型带来的必答题）

**问题**：HTTP / SignalR 是「调用」不是「事件」。超时重试会让同一次意图送达两次，而判重表只认
`requestId`，所以「哪两次算同一次输入」必须由发起方自报，且服务端要在最前面拒绝没自报的调用。
换 CLI / 定时任务根本没有重放这回事——**这是 web 宿主特有的面，解法只在 Host，不进 `src/Core`**：
换域 diff = 0，非 web 宿主也不必伪造输入号。这条边界是 2026-11-09 定下的。

**落在哪**：`Action/InputIdentity.cs` 是唯一守卫，会起工具环的 web 入口只有 Hub，它调它。

- `Api/AgentHub.cs`：`ChatRequest.ClientMessageId` 必填。判空在 `Generations.TryAdd` **之前**——
  缺了不建会话、不落 user 消息、不探活、不起 run、不建身份作用域。

- `Action/ActionSubjectProvider.cs`：`Begin` 的会话与消息标识改为必填，作用域内身份必非空，
  工具环里的 `IActionOriginProvider` 因而拿得到「这是哪一次输入」。

**已关掉的一条入口**：v1 的 `POST /api/harness/run` 于 2026-11-09 移除。它能绕过会话直接起工具环，
等于给动作执行开了一个没有对话上下文、也不需要审批的侧门。`HarnessController` 只剩
`GET /api/harness/health` 与 `GET /api/harness/runs/{id}` 两个只读口，H11 用反射锁住「该类不得再出现 `[HttpPost]`」。

**没改什么**：`src/Core` 行为零改动。`ActionRequestId.Derive` 的「缺省回退随机号」保留，从这两条 web 入口
都走不到；判重表、结果回放（`replayed_from_idempotency`）、超时只查证一律没动。

**输入级去重（P17）**：`clientMessageId` 让 `requestId` 稳定，`action_idempotency`
按它收敛的是**动作**；Hub 每次调用仍会建会话、落 user 消息、起一次完整 run、写历史与轨迹。
`Generations` 按连接、`ISessionRunGate` 只保同一时刻一个 run，两道都挡不住传输层重发。
所以 Hub 入口另有一层输入回执：`AgentHub.RunAsync` 在建立会话、落 user 消息、探活与起模型 run
**之前**，按（认证主体, 输入号）调用 `IInputReceiptStore.TryAcceptAsync` 在 `input_receipts` 占位。
已占位则直接拒绝（`client_message_id_duplicate`，不建会话、不落消息、不起 run）；回执写入失败
按 fail-closed 拒绝本次 run（`input_receipt_write_failed`），不降级照跑。键里不放会话号——去重发生时
新会话尚未确定；回执落 SQLite，重启后同一输入号再送达仍认得出。
它只回答「这次输入号是否已受理过」，不回放历史答案；动作结果与幂等仍归动作闸。

**新增动作入口前**，先回到本节把身份放进作用域或调用 `InputIdentity.Derive`。
v1 的 Workflow `AgentStepExecutor` 曾绕过 Host 直调 `IAgentHarness.RunAsync`（身份退化成随机号），
该模块已于 2026-11-10 连同 `WorkflowHub` 一并删除，这条已知代价随之消失。

**怎么验**：`dotnet test tests/AgentWorkbench.ApplicationTests/AgentWorkbench.ApplicationTests.csproj --no-restore --filter "FullyQualifiedName~InputIdentityContractTests"`（H1–H8、H11）。
H1/H3 锁「两条入口缺身份零副作用」，H2/H8 锁「身份真的进作用域」，H4 锁「同号重放只执行一次」，
H5 锁「换一次输入仍是新请求」（防误杀真实需求），H6 锁键序 / 参数语义，H7 锁提交体形状，
H11 锁「产品后端不得再暴露 HTTP 起 run 入口」。
输入回执判据在 `AgentHubTests`（同一输入号重复送达只起一次 run、回执写入失败按 fail-closed 拒绝、
换认证主体互不影响）与 `SqliteInputReceiptStoreTests`（真 SQLite 占位唯一、八个并发只成一个）。
负控：删掉任一入口判空 → H1/H3 红；把 `Derive` 改回随机 → H4/H6 红；把 Hub 入口占位改成恒接受 →
`AgentHubTests` 重复送达与写入失败两例红（2026-12-15 实测，已恢复）。
