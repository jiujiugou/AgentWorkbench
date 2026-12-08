# ERPNext 系统验证

- **适用侧**：私有 ｜ **寿命**：现状 ｜ **最后校准**：2026-11-28
- **性质**：可执行 runbook——照本文能完整跑一遍，并判断每一步算不算过
- **不回答**：产品是否完成、有没有人要、AC-01 是否成立（见 §6）

本文回答一件事：**在真 ERPNext 上，我们的层能不能把「采购到付款」这条链完整走完 —— 下单 → 收货 → 开票 → 付款 ——
并且每一环都能被我们自己的闸拦住超额、事后能被外部核对。**

---

## 0. 这份文档怎么用

三步，缺一步都不算验过：

1. **跑**：执行 §2 的命令，装置自己打印 PASS / FAIL / SKIP，退出码即结论（0 全过 / 1 有失败 / 2 配置错）。
2. **核**：对写过的单，用 §3 的 curl 去对方系统查一遍——**装置说成功不算数，对方系统里真变成那样才算**。
3. **记**：把结果填进 §4 的表。失败项留着，不许删掉重跑一条绿的。

判据分三层，别混：

| 层 | 问什么 | 谁回答 |
|---|---|---|
| 接口与链路 | 请求发得出去、回得来吗 | 装置 + curl |
| 业务动作 | 建单 / 提交 / 取消真的发生了吗、只发生一次吗 | 装置 + curl |
| 闸门 | 该拒的拒了吗、该零外呼的零外呼了吗 | 装置数工具调用次数 |

---

## 1. 前置

### 1.1 站点

| 项 | 值 |
|---|---|
| 地址 | `https://erpnext-eei-ilm.s.frappe.cloud` |
| 应用 | `erpnext` + `singapore_compliance` |
| 公司 | `123`（Singapore，本位币 USD，258 个会计科目，永续盘存已开） |
| 默认仓库 / 应付 / 收款 | `Stores - 1` / `Creditors - 1` / `Debtors - 1` |
| 认证 | HTTP Basic，`FRAPPE_API_KEY` / `FRAPPE_API_SECRET` |

**凭据规矩**：只从环境变量或本地文件读，**不写进本文、不进版本库、不进轨迹**。

```bash
export FRAPPE_URL=https://erpnext-eei-ilm.s.frappe.cloud
export FRAPPE_API_KEY=...      # 值不写进本文
export FRAPPE_API_SECRET=...
```

装置支持回落：环境变量缺省时读 `D:\DownLoad\frappe_api_keys (2).csv`（两列：api_key, api_secret）。
**坑**：该文件是带引号的 CSV，C# 侧要 `Trim('"')`，否则认证被拒，而报错信息看起来像 key 填错了。

### 1.2 MCP server

执行体是第三方包 `frappe-mcp-server 1.2.0`，入口 `tools/mcp-erpnext/.venv/Lib/site-packages/frappe_mcp/server.py`。

它提供 **7 个工具**，我们只放行 **3 个**：

| 工具 | 只读 | 破坏性 | 幂等 | 放行 |
|---|---|---|---|---|
| `frappe_ping` | 是 | 否 | 是 | 否（诊断用） |
| `frappe_get_doc` | 是 | 否 | 是 | **是** |
| `frappe_search_docs` | 是 | 否 | 是 | 否（当前无需求） |
| `frappe_create_doc` | 否 | 否 | 否 | **是** |
| `frappe_update_doc` | 否 | 是 | 是 | **是** |
| `frappe_delete_doc` | 否 | 是 | 否 | 否（不可逆） |
| `frappe_run_method` | 否 | 是 | 否 | 否（逃逸口，能绕过绑定直接调任意白名单方法） |

**为什么 `run_method` 必须排除**：它不经过字段绑定，能一次调用提交或取消任意单据，
甚至改金额。放行它等于把「一个动作只改一个字段」的保证作废。

### 1.3 装置与命令

```bash
# 只读（不动站点）
dotnet run --project tools/erp-live-probe/erp-live-probe.csproj

# 含写（建单 → 提交 → 取消 → 幂等）
ERP_LIVE_ALLOW_WRITES=true dotnet run --project tools/erp-live-probe/erp-live-probe.csproj
```

**装置走的路**：`ActionRunService → 五道闸 → ErpActionSet → McpActionExecutor → 绑定 → McpToolInvoker
→ stdio → frappe_mcp/server.py → 真 Frappe`。**不直连 REST、不注入 HttpMessageHandler 替身。**

写动作会在共享站上留下**不可删**的东西，跑之前先记一下当前 PO / PR / PI / PE 总数：

- 采购单：可取消，留下 `docstatus=2` 的记录
- 收货单、采购发票、付款单：一旦提交就有库存与账务影响，**不会也不需要取消** ——
  每次跑都会真的留下一条已提交的收货、一张已结清的发票、一笔已付的款

---

## 2. 验证步骤

### 2.1 接口与链路（只读，不产生写）

| # | 验什么 | 怎么跑 | 期望 | 失败意味着 |
|---|---|---|---|---|
| 1.1 | 链路真通到真站 | 装置 `erp.query` 一张已知单号 | `succeeded`、`externalId` 有值、工具调用 1 次 | 通路或翻译有问题 |
| 1.2 | 业务键来自对方 | 比对 `externalId` 与返回体 `data.name` | 两者相同 | 我们在自己编单号 |
| 1.3 | 返回真单全字段 | 检查返回体 | `docstatus` / `status` / `supplier` / `modified` / `grand_total` 五项都在 | 投影漏字段 |
| 1.4 | 不存在的单不冒充成功 | 查 `PUR-ORD-9999-99999` | `failed` + 非空错误码 | 把不存在当成功 |
| 1.5 | `doctype` 不可被请求覆盖 | 请求里塞 `doctype=User` | `failed` + `mcp_invalid_arguments`，**零外呼** | 一次查询能指到别的表 = 越权读 |

### 2.2 五道闸

| # | 验什么 | 怎么跑 | 期望 | 失败意味着 |
|---|---|---|---|---|
| 3.2 | 未审批零外呼 | `ApprovalGate.Approved=false` 后提交 | `rejected` / `approval_denied`，**工具调用 0 次** | 未批也能写 = 最严重的一类 |

### 2.3 写链路（要 `ERP_LIVE_ALLOW_WRITES=true`）

按顺序跑，每步都要能停住：

| # | 验什么 | 期望 | 失败意味着 |
|---|---|---|---|
| 2.1 | `erp.draft` 经绑定建草稿 | `succeeded`，`externalId` 是新单号 | 绑定写不进 `supplier` / `items`（曾直接 417） |
| 2.2 | 草稿状态 | `docstatus=0` | 建出来就是提交态 |
| 2.3 | `erp.submit` | `succeeded` | 写不进 `docstatus=1` |
| 2.4 | 提交后状态 | `docstatus=1`、`status=To Receive and Bill` | 状态没联动 |
| 2.5 | `erp.cancel` | `succeeded` | 写不进 `docstatus=2` |
| 2.6 | 取消后状态 | `docstatus=2`、`status=Cancelled` | 取消没生效 |
| 2.8 | 同 `request_id` 只一条 | 第二次同一单号，**零新增外呼** | 重放会重复建单 |
| 2.7 | 写链路审计 | 轨迹五条：`schema → permission → business_rule → audit → execute`，四字段非空 | 写动作没留痕 |

**顺序注意**：编号 2.8 在装置输出里排在 2.7 之前（幂等在审计之前跑），按输出顺序读即可。

### 2.4 收货单（第二个业务对象，跨对象链路）

这一节验的是**架构**：加第二个对象时，`src/Core` 是否一行不动。

| # | 验什么 | 怎么跑 | 期望 | 失败意味着 |
|---|---|---|---|---|
| 3.0 | 本次自建采购单 | 装置先用 `erp.draft` + `erp.submit` 建一张新 PO | 两个动作都 `succeeded`，拿到新单号 | 链上起点都得借站上的旧单，跑不了第二次 |
| 3.1 | `erp.pr.create` 建收货单 | 先 `erp.query` 采购单取 `items[].name`（行 ID），再带 `purchase_order_item` 建单 | `succeeded`，`externalId` 是新收货单号 | 行级白名单没覆盖引用字段 |
| 3.4 | **超收被拒**（负控） | 收 `订购量 + 1000` | `rejected` / `receipt_exceeds_pending`，零外呼 | 我们的闸没守，靠对方兜底 |
| 3.2 | `erp.pr.submit` 提交 | 用上一步返回的单号 | `succeeded` | 写不进 `docstatus=1` |
| 3.3 | 跨对象结转 | 再查一次采购单 | `per_received` 变正数（本次齐全 → 100%） | 收货没真正落到采购单上 |

**为什么 3.0 要用自己新建的单**：链上四环都是消耗性的 —— 收货吃掉待收量、开票吃掉已收未开、付款吃掉未结。
借一张站上的历史单跑第二遍，会被**我们自己的守卫**拒掉（那是它该做的事），但装置就再也跑不出绿。
探针必须可重跑，否则「上次跑过了」会伪装成一个失败原因。

**行 ID 是这一步的关键**：`purchase_order_item` 不是单号，是采购单那一行的内部 ID（如 `93lf8ajv7e`），
必须先查采购单才拿得到。这和人在界面上「打开采购单 → 创建 → 收货」是同一条路径；
不走 `make_purchase_receipt` 这类服务端方法——那是被排除的逃逸口。

**架构证据**：这一步只改了 `src/Domains/Erp/`，`src/Core` **零改动**（按文件修改时间可核）。

### 2.5 采购发票（第三个业务对象）

| # | 验什么 | 怎么跑 | 期望 | 失败意味着 |
|---|---|---|---|---|
| 4.1 | `erp.pi.create` 建发票 | 带 `po_detail`（采购单行 ID）+ `qty` + `rate` | `succeeded`，`externalId` 是新发票号 | 行 ID 字段名写错（发票叫 `po_detail`，收货单叫 `purchase_order_item`） |
| 4.2 | **超开票被拒**（负控） | 开 `可开量 + 1000` | `rejected` / `invoice_exceeds_received` | 开票不受「已收未开」约束 |
| 4.3 | `erp.pi.submit` 提交 | 用 4.1 的单号 | `succeeded` | 提交失败 = 没有形成应付 |
| 4.4 | 形成应付 | `erp.pi.query` 查这张发票 | `docstatus=1` 且 `outstanding_amount > 0` | 发票没挂上应付 |
| 4.5 | 跨对象结转 | 再查采购单 | `per_billed` 变正数（本次齐全 → 100%，`status=Completed`） | 发票没指回采购单 |

**4.1 不需要顶层金额**：发票金额由 `qty × rate` 算出来，我们不再算一遍。
金额档位并没漏 —— 开票量受「已收未开」约束，已收量受采购单约束，而采购单提交时已经过了 5 万档位，
档位是**传递**下来的。

### 2.6 付款单（第四个业务对象）

| # | 验什么 | 怎么跑 | 期望 | 失败意味着 |
|---|---|---|---|---|
| 5.1 | **超付被拒**（负控） | 核销额 = 未结 + 1000 | `rejected` / `payment_exceeds_outstanding`，零外呼 | 付款不受未结金额约束 |
| 5.2 | **付给别家被拒**（负控） | `party` 改成另一家供应商，核销同一张发票 | `rejected` / `payment_party_mismatch` | 付款对象与发票供应商对不上也没人管 |
| 5.3 | `erp.pe.create` 建付款单 | `paid_amount` = `received_amount` = 未结额，`references` 指那张发票 | `succeeded`，`externalId` 是新付款单号 | 缺 `received_amount`（对方 417）或账户字段被请求改掉 |
| 5.4 | `erp.pe.submit` 提交 | 用 5.3 的单号 + `paid_amount` | `succeeded` | 钱没真正出账 |
| 5.5 | 跨对象核对 | `erp.pi.query` 再查那张发票 | `outstanding_amount` 归零 | 付款没核销到发票上 |

**付款单没有 `items`**：钱不是按物料付的，是按**发票引用**付的，子表叫 `references`。
`payment_type` / `party_type` / `paid_from` / `paid_to` 四个字段由绑定写死，请求连看都看不到。
**为什么要求 `received_amount`**：对方两个金额都要。我们不把 `paid_amount` 复制一份冒充 `received_amount`
（那等于我们实现一遍对方的金额规则），而是让调用方两个都声明，我们只校验二者相等 ——
同币种的供应商付款就是同一个数，不等说明算错了或者在试跨币种。

### 2.7 上游上限守卫（新机制，单列出来）

第 3 道闸只看请求参数，看不到上游现在收了多少、开了多少票、还欠多少。
「超收 / 超开 / 超付」恰恰是链上最常见的错，只靠对方兜底等于我们的闸没守。

于是 `ErpUpstreamLimitGuard` 包在 `IActionExecutor` 外层（**不改 `src/Core`**）：

| 动作 | 判据 | 拒绝码 |
|---|---|---|
| `erp.pr.create` | 收货量 ≤ 采购单该行 `qty − received_qty` | `receipt_exceeds_pending` |
| `erp.pi.create` | 开票量 ≤ 该行 `received_qty − billed_amt / rate` | `invoice_exceeds_received` |
| `erp.pe.create` | 核销额 ≤ 发票 `outstanding_amount` | `payment_exceeds_outstanding` |
| `erp.pe.create` | `party` 必须等于发票的 `supplier` | `payment_party_mismatch` |
| 以上 | 上游读不到 / 行 ID 找不到 | `upstream_unreadable`（**fail-closed**） |

读上游走的是同一个只读工具 `frappe_get_doc`，只读、不改、不产生副作用。
**读不到就拒**，把「不知道」当成「不许」，而不是放行。

守卫装在 `ErpActionSet` 里，不装在组合根里 —— 换宿主不会漏装一次（漏装的症状是「闸看上去在，其实没判」）。

### 2.8 主子表

| # | 验什么 | 期望 |
|---|---|---|
| 6.1 | `net_total` 由明细算出 | `Σ(items.amount) == net_total`（误差 < 0.01） |
| 6.2 | `grand_total = net_total + 税` | 差额 < 0.01（tax=0 时这条**等于没验**，见 §2.11） |

### 2.9 逆序取消（四个对象都能撤销）

四环走完后按**逆序**取消：付款 → 发票 → 收货 → 采购单。顺序不是我们挑的，是单据引用关系决定的。

| # | 验什么 | 期望 | 失败意味着 |
|---|---|---|---|
| 7.1 | `erp.pe.cancel` | `succeeded`，`docstatus=2` | 写不进取消状态 |
| 7.2 | **取消付款后回查发票** | `outstanding_amount` 从 0 **回到 45** | 只有状态变了、账没冲 —— 比不改更危险 |
| 7.3 | `erp.pi.cancel` | `succeeded` | 应付没冲回 |
| 7.4 | 回查采购单 | `per_billed` 回退到 0 | 发票没指回采购单 |
| 7.5 | `erp.pr.cancel` | `succeeded` | 库存没冲回 |
| 7.6 | 回查采购单 | `per_received` 回退到 0 | 收货没指回采购单 |
| 7.7 | `erp.cancel` 取消采购单 | `succeeded` | — |
| 7.8 | 最终状态 | `docstatus=2`、`Cancelled` | — |

取消和提交用同一个工具，区别只在绑定写死的 `docstatus`：请求只能给单号，
不可能把「取消」变成「再提交一次」，也不可能顺手改金额。

### 2.10 部分收货（待收量随每次收货递减）

| # | 验什么 | 期望 |
|---|---|---|
| 8.1 | 建一张 10 件的采购单 | `succeeded` |
| 8.2 | 先收 4（待收 10） | `succeeded` |
| 8.3–8.4 | 提交 + 回查 | `per_received=40%` |
| 8.5 | 再收 6（待收已降到 6） | **仍通过** |
| 8.6–8.7 | 提交 + 回查 | `per_received=100%` |
| 8.8 | 再收 1（待收已归零） | `rejected` / `receipt_exceeds_pending` |

这一节验的是：守卫读的是**上游当前状态**，不是请求里的某个数字。
只用一次收齐的链路，看不出「待收量递减」有没有真的实现。

### 2.11 带税单（让 6.2 真正触发非零税）

以前跑的单 `tax=0`，§2.8 的 6.2 其实什么都没验到。站点上有现成模板 `Singapore Tax - 1`（On Net Total 7%）。

| # | 验什么 | 期望 |
|---|---|---|
| 9.1 | 带 `taxes_and_charges` 建单 | `succeeded` |
| 9.2 | 提交 | `succeeded` |
| 9.3 | 税额真的生效 | `tax > 0`，`taxes` 子表 1 行 |
| 9.4 | `net_total` 仍由明细算 | 45 |
| 9.5 | `grand_total = net + 税` | `45 + 3.15 = 48.15` |

**这里有个真问题，值得单说**：Frappe 的 REST 建单**不会**像网页表单那样按模板名自动展开税额子表，
只传 `taxes_and_charges` 建出来的单税额是 0（在真站上量到过）。

做法是 `ErpTaxTemplateResolver`：调用方只给模板名，我们**读对方模板**取税额行（只留
`charge_type/account_head/rate/description/category` 五列），注入后再交给执行体；
税额仍由 Frappe 算。**调用方自带 `taxes` 一律拒** —— 税率不能有两个来源。
模板读不到或没有税额行也拒（fail-closed）。

这是「判定依据来自对方制度条文」的一个真实落点：模板就是对方的制度条文，
和写死在我们代码里的 5 万档位形成对照。

---

## 3. 外部核对（必做，不是可选）

装置说成功不算数。用 curl 直接查对方系统：

```bash
# 单张单据：看 docstatus / status / 金额
curl -s --noproxy '*' -u "$FRAPPE_API_KEY:$FRAPPE_API_SECRET" \
  "https://erpnext-eei-ilm.s.frappe.cloud/api/resource/Purchase%20Order/<单号>" \
  | python -c "import sys,json;d=json.load(sys.stdin)['data'];print(d['name'],d['docstatus'],d['status'],d['grand_total'],d['supplier'])"
```

要核的三件事：

1. 装置报的单号在真站存在，字段与装置返回一致
2. 取消后 `docstatus=2`、`status=Cancelled`
3. 幂等测试只留下**一张**单（按 `remarks` 或时间窗筛，别按标题）

四环链要额外核（2026-11-28 这一轮的实际核法）：

```bash
for x in "Purchase%20Order/PUR-ORD-2026-00044:status,per_received,per_billed,grand_total" \
         "Purchase%20Receipt/MAT-PRE-2026-00008:docstatus,supplier" \
         "Purchase%20Invoice/ACC-PINV-2026-00010:docstatus,grand_total,outstanding_amount,credit_to" \
         "Payment%20Entry/ACC-PAY-2026-00006:docstatus,paid_from,paid_to,paid_amount"; do
  url="${x%%:*}"; fields="${x##*:}"
  curl -s --noproxy '*' -u "$FRAPPE_API_KEY:$FRAPPE_API_SECRET" \
    "https://erpnext-eei-ilm.s.frappe.cloud/api/resource/$url" \
    | python -c "import sys,json;d=json.load(sys.stdin)['data'];print(d['name'],[d.get(k) for k in '$fields'.split(',')])"
done
```

看四件事：`per_received` 与 `per_billed` 是不是被真的推进、发票 `outstanding` 是不是归零、
付款单的 `paid_from`/`paid_to` 是不是绑定写死的那两个科目（不是请求给的）。

---

## 4. 当前结果（2026-11-28 17:55 复跑）

**53 PASS / 0 FAIL / 5 SKIP，工具调用 57 次；退出码 0。**

本轮跑的是**完整采购到付款四环**，用的是装置自己在本次运行里建的那张采购单：

| 环 | 单据 | 结果 |
|---|---|---|
| 下单 | `PUR-ORD-2026-00044` | `erp.draft` → `erp.submit` → `docstatus=1` |
| 收货 | `MAT-PRE-2026-00008` | 建 + 提交 → 采购单 `per_received` **100%** |
| 开票 | `ACC-PINV-2026-00010` | 建 + 提交 → `outstanding=45`，采购单 `per_billed` **100%** |
| 付款 | `ACC-PAY-2026-00006` | 建 + 提交 → 发票 `outstanding` **45 → 0** |

外部核对（curl 直查，2026-11-28 16:41）：

| 单据 | 对方系统里的事实 |
|---|---|
| `PUR-ORD-2026-00044` | `status=Completed`、`per_received=100`、`per_billed=100`、`grand_total=45`（10 × 4.5）、`docstatus=1` |
| `MAT-PRE-2026-00008` | `status=Completed`、`docstatus=1`、`supplier=AW Test Supplier` |
| `ACC-PINV-2026-00010` | `status=Paid`、`docstatus=1`、`grand_total=45`、`outstanding=0`、`credit_to=Creditors - 1` |
| `ACC-PAY-2026-00006` | `docstatus=1`、`Pay` / `Supplier`、`Petty Cash - 1` → `Creditors - 1`、`paid_amount=45`、`unallocated=0` |

**`credit_to` / `paid_from` / `paid_to` 三个值都是绑定里写死的常量**，请求从未提供过它们 ——
这是「安全性来自绑定，不来自工具」在真站上的一次可核对证据。

**五条负控全部被我们自己的闸拒掉**（不是靠对方兜底）：

| 负控 | 我们的拒绝码 |
|---|---|
| 收 `订购量 + 1000` | `receipt_exceeds_pending` |
| 开 `可开量 + 1000` | `invoice_exceeds_received` |
| 付 `未结 + 1000` | `payment_exceeds_outstanding` |
| 付给别家却核销本单 | `payment_party_mismatch` |
| 两次收货收齐后再收 1 | `receipt_exceeds_pending` |

**本轮补的三处（对应 §2.9–§2.11）**，外部核对：

| 项 | 对方系统里的事实 |
|---|---|
| 逆序取消 `PUR-ORD-2026-00047` 链 | 四张单全 `docstatus=2` / `Cancelled`；发票未结 **0 → 45**；PO `per_received` / `per_billed` **100 → 0** |
| 部分收货 `PUR-ORD-2026-00051` | 两张收货单分别 +4 / +6；库存流水 60 → 64 → 70；PO `per_received` 40% → 100% |
| 带税单 `PUR-ORD-2026-00062` | `taxes_and_charges=Singapore Tax - 1`，税额行 `rate=7`，`net=45` / `tax=3.15` / `grand=48.15` |

**SKIP 的 5 项（不是通过）**：

| 项 | 为什么没验 |
|---|---|
| 超时只查证不重放 | 需要注入真实超时，本轮未做 |
| `docstatus` 不可逆（2 改回 1） | 属于故意违规写，未做 |
| 编码规则 / 工作流 / 制度条文 / 行级权限 | 站点未配置，或需要第二个受限用户 |
| 审计「依据哪条规则 / approver / externalId」 | 目前只验四字段 |
| AC-01（换体系零改动） | 只在同一个 ERPNext 上接了四个对象，拿不到「换体系」的空 diff |

---

## 5. 什么算通过

**全部满足才算这一轮通过（2026-11-28 16:40 这一轮全部满足）：**

- [x] 装置 0 FAIL、退出码 0（53 PASS / 5 SKIP）
- [x] 四环单据在真站查得到，跨对象结转真的发生了（`per_received` / `per_billed` / `outstanding` 都对）
- [x] 五条负控都被**我们的**拒绝码拒掉，且零外呼
- [x] 写死字段（应付科目、出账账户）在对方系统里就是绑定值，请求改不动
- [x] 逆序取消不只改状态：发票未结、PO 结转都真的回退了
- [x] 带税单的税率来自对方模板，税额由对方算，我们没写 `grand_total`
- [x] 未审批那条的工具调用次数是 0（装置打印「新增外呼=0」）
- [x] 失败项照实记录，没有删掉重跑成绿（5 项 SKIP 逐条写明理由）

**不算通过的情况：**

- 只跑装置看 stdout 全绿，没做 §3 的外部核对
- 不设 `ERP_LIVE_ALLOW_WRITES` 就跑，然后宣称写链路通过
- 用 stub 或假件结果代替真站
- 把「几个 API 调通了」当成六句成立
- 把四环跑通当成 AC-01 成立 —— 换体系要换一次真载体，这次没换

---

## 6. 边界

**本文覆盖四个业务对象、16 个动作：**

| 对象 | 动作 |
|---|---|
| `Purchase Order` | `erp.query` / `erp.draft` / `erp.submit` / `erp.cancel` |
| `Purchase Receipt` | `erp.pr.query` / `erp.pr.create` / `erp.pr.submit` / `erp.pr.cancel` |
| `Purchase Invoice` | `erp.pi.query` / `erp.pi.create` / `erp.pi.submit` / `erp.pi.cancel` |
| `Payment Entry` | `erp.pe.query` / `erp.pe.create` / `erp.pe.submit` / `erp.pe.cancel` |

**每个对象都带自己的查询动作**：一条查询只能看一张表（`doctype` 写死在绑定里）。
让一个查询按参数换目标表，等于把「一次查询指到别的表」这个洞重新打开。

销售订单、工单、资产卡、报价单等，我们的层**读都读不到**——不是没验，是没有对应动作。

**ERPNext 全量业务远未覆盖**：站点上有 868 个 DocType、78 个可提交单据，我们接了 4 个。

**四环通不等于业务完整**：这条链是「标准采购」。本轮补齐了三处（见 §2.9–§2.11），
但仍有缺口：没有多币种、没有预付款、没有采购申请/询价/报价、没有到岸成本。
取消只验了「整单走完再逆序撤销」，没有验「部分收货后取消其中一张」这种交叉情形。

AC-01 要求：换第二个体系，S 判据不改、`src/Core` diff 为空、前五句仍成立。
这需要第二个真体系和一条空 diff，**本文拿不到**。四环用的是同一个 ERPNext，只能证明「同一体系内加对象不动底座」。
