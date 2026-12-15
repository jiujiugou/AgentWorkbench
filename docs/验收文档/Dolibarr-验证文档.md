# Dolibarr 验证文档

> 本文解释两件事：Dolibarr 作为一套业务体系，它的语义契约长什么样（业务全局）；我们为接入它做了哪些适配判断、为什么这么做（代码适配）。
> 验证状态如实记录——没真跑过的，绝不写成通过。
> 定位与成功判据以 `docs/产品目标与范围.md` 为准；本文只解释 Dolibarr 这一个动作域，不重新定义需求，也不作为事实源。

## 一、为什么是 Dolibarr，它验什么

Dolibarr 在这套系统里的角色是**第一个被接入的真实业务体系**（替代免费期已过的 ERPNext）。它不是目标，是载体：要证明的是底座不认识任何业务名词，也能让一个动作在对方系统里真的发生、且能独立查证。

它的重量不及 ERPNext：金额档位审批、主子表、制度条文这些它没有。所以这套验证的天花板要说清楚——**能证明「跨两个轻系统的采购动作编排」，证明不了「接住了 ERP 级重系统」**。别把接了 Dolibarr 写成覆盖了 ERPNext。

它能逼出的，是四处真实契约缺口，这四处都已落到代码里（见第三节）：

- 编码来自对方（单号我们编不出来）；
- 状态机来自对方（我们不复制它的状态判定）；
- 对方不设防的地方必须我们补判（空单、负数、超收）；
- 写完必须按业务键回查（对方对重复校验也返回成功）。

## 二、ERP 业务全局：采购链八步

### 2.1 这条链是什么

代码里 Dolibarr 域只做一条完整业务：**采购链**。从找供应商到收货，八个动作串成一条线。别的业务（费用、发票、付款）这个域里不存在——虽然对方系统有那些表，我们没有为它们写动作。

| 步 | 动作键 | 白话 | 读/写 | 要审批 |
| --- | --- | --- | --- | --- |
| 1 | `dolibarr.supplier.query` | 查供应商的名称、编码、启停 | 只读 | 否 |
| 2 | `dolibarr.product.query` | 查产品与库存，确认能不能采购 | 只读 | 否 |
| 3 | `dolibarr.supplierorder.create` | 建一张采购单草稿 | 写 | 是 |
| 4 | `dolibarr.supplierorder.validate` | 校验采购单，草稿转已校验 | 写 | 是 |
| 5 | `dolibarr.supplierorder.query` | 查采购单，取明细行号 | 只读 | 否 |
| 6 | `dolibarr.reception.create` | 建收货单草稿 | 写 | 是 |
| 7 | `dolibarr.reception.validate` | 校验收货，按配置决定是否入库 | 写 | 是 |
| 8 | `dolibarr.reception.query` | 查收货单 | 只读 | 否 |

八步里四步只读（蓝）、四步真写（黄）。真写的四步都要人工审批——`RequiresApproval` 是按动作逐个配的，不是全局铁律。

链的走法是 `1 → 2 → 3 → 4 → 5 → 6 → 7 → 8` 的一个闭环，但真正的**参数交接点只有一处**：第 5 步查采购单返回的明细行 `id`，是第 6 步建收货单必须传的 `order_line_id`。模型不知道这个行号就没法收货，所以这个口必须存在、且必须先查再收。

### 2.2 三个词，就是理解这个 ERP 的全部

不需要懂采购业务，只要认住三件事，它们全是从对方系统里查出来的事实，不是我们编的规则：

- **编码**：单号（如 `PO2612-xxxx`）是 Dolibarr 按自己的编号规则在校验时生成的，我们只传参数，编不出来也不能编。校验完成后回查一次，`Data` 里的 `ref` 才是真的。
- **状态**：采购单从草稿（`0`）到已校验（`1`），**不可回退**；单号由对方生成。写之前要留下「改之前长什么样」，否则审计只能答「改之后是什么」，答不出「这次写造成多大变化」。收货校验也同理。
- **拒绝**：对方在很多地方不设防——空采购单能保存并校验通过、数量 `-5` 能把总额算成负数、超收不拦。这些不会报错，只能由我们的规则补判拦住（见 3.2）。

### 2.3 谁判什么：边界在这里

这是整套系统最重要的一条线——**哪条判断归我们，哪条归对方**。搞混了，要么重复实现对方的状态机（漂移），要么该拦的没拦（事故）。

| 判断 | 归谁 | 落点 |
| --- | --- | --- |
| 参数形状对不对（行数、数量正负、必填字段） | 我们 | `DolibarrSchemaValidator` |
| 谁有读权限、谁有写权限 | 我们前置判 + 对方还有一层 | `DolibarrPermissionPdp` |
| 对方不判的业务盲区（空单、负数、行归属） | 我们 | `DolibarrBusinessRule` |
| 这个动作要不要人点头、谁点的 | 我们（由域注入） | `DolibarrApprovalGate` |
| 状态机怎么流转、单号怎么生成 | **对方引擎** | 我们不复制，只回查 |
| 业务层面拒绝（产品停用、发票为空等） | **对方引擎** | 用 500 表达，我们翻译错误码、原话进审计 |
| 制度依据（依据哪条制度） | **当前是缺口** | Dolibarr 没有制度条文引擎，见第四节 |

## 三、代码适配：九个文件各自守什么判断

适配器代码在 `src/Domains/Dolibarr/`。九个文件不是九层架构，是一个工人的不同零件：菜单、门卫、电线、工人本人。按下表看，不必逐个文件通读。

| 文件 | 它守的判断 |
| --- | --- |
| `DolibarrActionSpecs.cs` | 动作目录：八个动作各自的参数形状、要不要审批、写之前要不要留前像 |
| `DolibarrActionSet.cs` | 组装：把目录、四道闸、执行体拼成一个 `IActionSet` 交给底座 |
| `DolibarrOptions.cs` | 连接参数与只读边界：缺配置或 `AllowWrites=false` 时 fail-closed |
| `DolibarrPolicies.cs` | 第 1/2/3 道闸 + 审批闸的实现，全部不碰 HTTP |
| `IDolibarrTransport.cs` | 传输插座规格（发请求长什么样） |
| `HttpDolibarrTransport.cs` | 真 HTTP：认证头、重试边界、超时与取消分离、POST 补空体 |
| `DolibarrErrorCodes.cs` | 把对方的黑话（500 是好几种东西）翻成我们的错误码 |
| `DolibarrAdapter.cs` | 工人本人：把动作翻成对方请求、把响应翻回 `ActionResult` |
| `GlobalUsings.cs` | 公共 `using`，无逻辑 |

### 3.1 组装关系

组合根只需注入一个 `DolibarrActionSet` 就启用整个域。无参构造是**未配置状态**：任何动作都 fail-closed、零 HTTP；生产必须由组合根显式传入 `DolibarrOptions`。这条设计保证「没配好」不会退化成「悄悄用了假数据」。

域对底座输出的六样东西，正好是底座问的全部：`Specs`（能干什么）、`Schema`/`Permissions`/`Rules`/`Approvals`（四道闸）、`Executor`（唯一副作用出口）。底座拿到这些，不需要认识 Dolibarr。

### 3.2 实测坑 → 适配决策

下面每一条都是 2026-12-03 在本机 Dolibarr 24.0.3 上实测撞出来的，官方文档里查不到。**这正是「AI 对现有产品的理解必须来自现有产品本身」的落点——手抄的语义会在没有报错的情况下漂移。**

| 实测到的坑 | 我们怎么补 |
| --- | --- |
| 认证头是 `DOLAPIKEY`，Bearer / token 两种写法都 401 | 传输层只发 `DOLAPIKEY`，且凭据不进 `TraceEvent` |
| 采购单行的单价字段叫 `subprice`（不是 `unit_price`），金额是字符串 `"100.00000000"` | 按对方字段名翻译，金额用不变量格式；字段名写错对方会静默按 0 存 |
| 收货行必须带 `fk_entrepot` + `origin_line_id` + `element_type=supplier_order`，少一个就变成孤立收货（单能建、库存不动） | 建收货前先读采购单，确认行号属于这张单、取出产品和供应商，再拼这三个字段 |
| 重复校验也返回 200（不是 304） | 写后回查一次，`Data.status` 用回查值；回查失败就标 `verified=false`，不冒充事实 |
| 业务拒绝也用 500，真原因在 `error["0"]`（PHP 数组直接 json_encode），`error.message` 永远是同一句通用话 | 按结构取 `error["0"]` 原话进审计，不翻译、不按文本分类（业务文案走 i18n，按文案匹配会静默失效） |
| 500 里还混着「你少传了字段」（`field missing`） | 只有这一句硬编码常量允许文案匹配（不走 i18n），归 `invalid_payload` 而非业务拒绝 |
| 401/403/404 重试没意义，429/5xx/传输失败才可能恢复 | 只对 GET 重试；写动作绝不自动重放 |
| POST 空体被当 text/plain 直接 403 | 无体 POST 补一个 `{}` |
| 调用方取消和上游超时是两回事 | 取消必须传播，超时才报 `Unknown`（不是 `Failed`），让上层只查证、不重放 |

**对方不判、只能我们判的四条**（第 3 道闸）：空采购单要拒、行数量必须大于 0、收货数量必须大于 0、单价必须显式给出且非负。这些是动作域自己的语义，做成底座通用件就违反 AC-02——底座不能认识「采购单」。

> 说明：注释里写「四条盲区」，当前 `DolibarrBusinessRule` 实际实现三条（空单、建单行数量、收货数量非负）；单价非负落在第 1 道 `SchemaValidator`。超收（订 10 收 10 再收 5）目前只做到「行号属于该单」这层校验，没有拦「累计收货量超过订购量」。这是已知缺口，不算已覆盖。

### 3.3 单元测试守什么

单元测试在 `tests/AgentWorkbench.UnitTests/Domains/Dolibarr/DolibarrDomainTests.cs`，用 `StubTransport` 回放，不碰真 HTTP。它守的是**域自己声明的语义**，不是「HTTP 能不能通」：

- 每种拒绝都必须在**发出请求之前**发生（`HttpCallCount == 0`），否则「五道闸不过零外呼」是空话；
- 参数按对方真实字段名逐字断言（`subprice` / `fk_product` / `origin_line_id`）；
- 校验动作必须回查，否则 `Data.status` 是对方的回执而不是事实；
- 业务拒绝的原话要带进审计，不能被通用话盖掉。

这些测试有负控：删掉某条分支（如 `error["0"]` 读取、`field missing` 归类），对应测试会红。这是判据可证伪的证据。

## 四、验证状态（如实记录）

### 4.1 单元测试：已覆盖

`DolibarrDomainTests.cs` 覆盖八个动作目录、两道 fail-closed 前置、参数校验、业务判据、参数翻译、回查、错误分类、超时归类。这一层是**替身回放**，证明的是「规则代码写得对」。

### 4.2 真跑测试：已在真 Dolibarr 上跑通（5/5）

两个 Live 测试文件走环境变量开关，缺开关时直接 `return`——那种绿是「没跑」不是「通过」。本次显式开了开关，让它们真的打到了云服务器上的 Dolibarr：

- `tests/AgentWorkbench.ApplicationTests/Live/DolibarrLiveTests.cs`
- `tests/AgentWorkbench.ApplicationTests/Live/DolibarrLiveReadTests.cs`

结果 **5/5 通过，全部真执行**（有用例耗时与对方库单据为证）：

- 只读：对方自报版本 24.0.4、查到真实供应商/产品与库存、查不存在的供应商如实报查不到；
- 写链：建采购单 → 校验 → 回查拿单号与行号 → 建收货 → 校验收货，全走真 HTTP。

**按业务键独立查证**（直接读对方库，不看我们的 `ActionResult`）：采购单 `PO2612-0001` 状态 `1`、金额 `20.00`（2×10）；收货单 `RCP2612-0001` 状态 `1`；行、产品、仓库均对。单号是 Dolibarr 按自己的规则生成的。这就是六句里「那个系统里变成什么」的真证据。

**真连暴露过一次假件发现不了的问题**：首跑建收货 403 `Insufficiant rights`，根因是 `reception` 模块没启用、admin 没那个权限位——不是我们的翻译错。启用对方模块后重跑即通。这类问题只有真连才会暴露。

**负控**（判据可证伪的证据）：

- 真系统：假 key 打 status 得 401；手工用错误行号 999 建收货，对方竟返回 200 造出一张单——反证我们适配器里「先读采购单、确认行号属于该单」那道校验不是多余。
- 变异自证：把 `DolibarrBusinessRule` 的「空单拒绝」条件改成恒假，对应单测立刻变红（`Assert.False` Expected False / Actual True）；恢复后 25/25 绿。

### 4.3 从假件到真连：本次做了什么

要让第④层的输出口从假件改接真 Dolibarr（第⑤层），做了三类改动：

1. **客户端侧**：把 `global.json` 的 SDK 版本从机器没有的 `10.0.400` 改回已装的 `10.0.201`（否则 dotnet 起不来）；
2. **连通**：本地起 SSH 隧道 `8090 → 云服务器 127.0.0.1:8081`，Live 测试的地址不用改就打真系统；
3. **对方系统配置**（配置阶段，不是验证阶段作弊）：启用 API 模块并给 admin 设 key；启用产品、供应商、仓库、采购单、收货模块并授权；造最小主数据（供应商 1、可采购产品 1、仓库 1）。

**仍需注意的边界**：以上真跑是 Live 测试**直接构造 `DolibarrActionSet`** 打真 HTTP，证明的是「动作域对真系统的翻译正确」。宿主装配层面要分清两件事：

- **域清单已经切了，不是假件**：`Appsettings` 的 `Actions:ActionSets = "DolibarrActionSet,OdooHrActionSet"` 非空，所以 `ResolveActionSets` 走多域分支、装的是真 Dolibarr + Odoo 两个域。`Actions:ActionSet = "ErpActionSet"` 这个单域键在多域清单非空时**根本不参与装配**，它是「清空多域清单才生效」的回退项，不是当前装配的证据。启动摘要打印的域清单取自 `IActionSetResolver`（装配结果），不看这个键。
- **凭据、写开关和地址原本不在配置里**：`Actions:Dolibarr:ApiKey` 为空、`AllowWrites=false`、`BaseUrl` 指向 `127.0.0.1:8090`（本地隧道，隧道关了就不通）。缺这三项时 `ReadDolibarrOptions` 返回 `Unconfigured`，动作 fail-closed 且零 HTTP——这是安全默认值，不是打到了假件。这三项刻意不放在入库的 json 里（密钥走环境变量或 gitignore 的 `appsettings.Local.json`，代码里已有这条加载）。

这三件配置已在本地 `appsettings.Local.json` 补齐并重启生效，从前端到 Dolibarr 的主链已真连并跑通，证据见 4.4。

### 4.4 前端真实入口全链路：已从 SignalR 一句话跑到 Dolibarr 并独立查证

4.2 的 Live 测试是「测试代码直接构造动作域打真 HTTP」，证明的是翻译正确；但用户要的是**从真正的前端入口进 run**。这一节记的是后一条链，走的是和真人一样的路：浏览器同款 SignalR 客户端带 `aw.auth` cookie 连 `/hubs/agent`，`invoke('Send', {text, clientMessageId})`，不碰任何内部 API。

配置侧：`appsettings.Local.json`（gitignore）把 `Actions:Dolibarr:ApiKey` 设为服务器上 admin 的真 key、`AllowWrites=true`、`BaseUrl` 指向本地隧道；后端**重启后**才读到（json 是启动时加载，改了不重启仍是旧值——这次就先踩了这个坑，execute 一路 `not_authenticated`，重启后同一动作变 `succeeded`）。

证据（一次成功的完整 run，run 252）：

1. **入口**：前端 `Send` 进来，落 `agent_runs`，模型 `Qwen/Qwen3-8B`（端点来自数据库激活供应商，不是 json）；
2. **AI 翻译意图**：模型输出 `propose_action(actionKey=dolibarr.supplier.query, argumentsJson={"supplier_id":1})`。它在 4 次迭代里自己纠了两次空参数，第 3 次填对——这是模型自己在 function-calling 层收敛，底座没有替它补参数；
3. **五道闸 + 审计**：`action_trace` 同一 `request_id` 六阶段齐全（schema/permission/business_rule/policy/audit/execute），其中 policy=`skip`（Dolibarr 无制度条文引擎，见未决）；
4. **真执行**：`execute` = `succeeded / dolibarr_read / external_id=1`——真 HTTP 打到 Dolibarr，拿到对方自己的供应商 ID；
5. **独立查证**：另开一条 curl 直接读 Dolibarr `thirdparties/1`，返回 `id=1, name=AW Live Supplier`，证明这个 ID 不是我们编的；
6. **不重复**：同一 `request_id` 在 `action_trace` 6 行、`action_results` 1 行、`action_idempotency` 1 行，`execute` 阶段恰好 1 条——一次请求一次副作用。

**必须如实说的不稳定**：Qwen3-8B 的 function-calling 不可靠。同一条链，两次自然语言提问（「查编号 1 的供应商」）模型都把能力名 `dolibarr.supplier.query` 当成可直接调用的函数去喊，日志是 `Function 'dolibarr.supplier.query' not found` / `tools=0`，然后凭常识编「资料中未找到」。只有把提示写到「调用 propose_action、actionKey 填 X、argumentsJson 填 Y」才稳定翻对；历史 run 248 也曾自然翻对过一次。这说明**链路是真的、但意图翻译的稳定性取决于模型**，换更强的模型或改提示策略是模型层的取舍，不是底座闸门的漏洞——底座该拒的（喊一个清单外的函数名）确实拒了，没放行。这一点在六句成功标准里不算「已解决」。

### 4.5 已知不一致（写在这里，别当成已解决）

按「文档与代码冲突时先信代码」的原则，逐条列出，不隐瞒：

1. **证据引用指向不存在的文件**：`DolibarrPolicies.cs` 的 `EvidenceRef` 写的是 `系统验证-Dolibarr.md`，本仓没有这个文件；本文按指定命名为 `Dolibarr-验证文档.md`。要让证据链闭合，需把代码里的引用改成新文件名（或另建同名文件）。
2. **两个 Live 测试的环境变量名不一致**（本次以「两个名字都设」绕过，代码未改）：`DolibarrLiveTests.cs` 用 `AW_DOLIBARR_APIKEY` / `AW_DOLIBARR_BASEURL`，`DolibarrLiveReadTests.cs` 用 `AW_DOLIBARR_KEY` / `AW_DOLIBARR_BASE`。真跑时两套都赋值才不会一半空跑。代码层面仍待统一。
3. **动作数量注释漂移**：`DolibarrActionSpecs.cs` 头部和 `DolibarrDomainTests.cs` 注释写「七个能力 / 七能力」，实际 `All` 列表和测试断言都是 **8 个**。以 8 为准。
4. **版本注释漂移**：代码注释写 24.0.3，云服务器上实际装的是 **24.0.4**。实测坑在那两个小版本间未见变化，但注释已过期。
5. **端口漂移**：代码/测试默认 `8090`，云服务器实际 `8081`。本次用 SSH 隧道把本地 8090 转到云的 8081，代码未改。

## 五、未决

- ~~**真连一次**~~：已完成（见 4.2），写链真跑通并按 `ref` 独立查证。
- **负控**：假 key 401、错误行号被我们适配器前置拦截、变异杀死判据均已验（见 4.2）。仍待补：草稿单要求校验被拒的**真系统**用例、超时只查证不重放的真系统用例（目前后者只有替身回放）。
- ~~**运行时主链切换**~~：已完成（见 4.4），本地 `appsettings.Local.json` 补齐凭据/写开关/地址并重启后，前端 SignalR 一句话已真连 Dolibarr 并独立查证。注意这是**本地 gitignore 配置**上的闭环；入库的 `appsettings.json` 仍是安全默认值（空 key、`AllowWrites=false`），换一台机器要重新填这三项。
- **AI 意图翻译的稳定性**：Qwen3-8B 会用能力名当函数名去喊、或凭常识编答案（见 4.4）。这不是底座闸门漏洞（越界的调用被拒了），但「自然语言一句话稳定落地」目前依赖模型能力或强提示。换模型 / 改提示策略是模型层取舍，未定。
- **制度依据缺口**：Dolibarr 没有制度条文引擎，Policy 闸拿不到「来自他们制度」的证据。这一层不会因接了 Dolibarr 补上，只能留 gap 或升级人工。
- ~~**跨系统未开始**~~：已跑通——Odoo 建部门 → Dolibarr 建采购单的跨系统链，成功路径与可追回路径都从真入口跑到并独立查证两边终态。详见 `docs/验收文档/跨系统-验收文档.md`。本文只验 Dolibarr 单域；跨系统这一格由那份文档承担。
