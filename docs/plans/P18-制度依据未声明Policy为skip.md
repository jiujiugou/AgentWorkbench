# P18 没有任何动作声明制度依据，Policy 闸恒为 skip

**状态**：已知缺陷
- 登记：2026-12-15
- 来源：2026-12-15 跨系统验收缺口清单；契约 `ORCH-SETTLE-001` 缺口；`ActionRunService` / `FailClosedActionGateway` 的制度闸路径

## 现象

- 所有动作域的 `ActionSpec` 都没有声明 `PolicyBasis`（全仓域规格中零声明）。
- `FailClosedActionGateway` 在 `spec.PolicyBasis` 为空时走 `else` 分支：trace 写 `policy / skip / no basis declared`，然后继续。所以真实跑的 `action_trace` 里 policy 行都是 `skip`。
- 闸门本身是 fail-closed 的：声明了依据但 `IPolicyBasisGate` 未接线 → `policy_unavailable`；判定 `NoBasis` → `policy_no_basis`；`Weak` 升级人工而不是放行。问题不在闸，在于没人声明依据。
- 已注册的 `KnowledgePolicyBasisGate`（`Knowledge.Local/Policy/`）会把 `PolicyBasis.Query` 送知识库检索并用充分性判定映射到 `Answered / Weak / NoBasis / Unavailable`，但目前从未被真实动作触发。

## 影响

六句成功判据里的「依据哪条规则」答不出来：trace 里有 policy 这一行，但内容是 skip。权限、审批、幂等不受影响；受影响的是定位里最独特的一点——制度条文来自对方系统，以及拒绝/升级时能给出依据引用。

## 现在有什么

- 端口与数据：`PolicyBasis(Query, Description?)`、`PolicyBasisQuery`、`IPolicyBasisGate`、`PolicyOutcomes` 四个值、拒绝码 `policy_no_basis` / `policy_unavailable`。
- 实现：`KnowledgePolicyBasisGate`（检索 + `SufficiencyGate` 判定 + 证据引用），已注册进 DI。
- 网关：五道闸中 Policy 闸的四种结论分支与 trace 记录已实现，有对应测试（见动作闸测试）。

## 缺什么

1. **制度条文数据**：把对方系统（Odoo / Dolibarr）的适用制度条文作为文档放进知识库并建索引，条文要能支撑检索判定（不是我们编的规则）。
2. **动作声明**：为至少一个真实写动作声明 `PolicyBasis`（Query 要在知识库中能检索到该条文）；并定覆盖范围——只给跨系统链两个写动作，还是所有写动作。
3. **真实路径验证**：声明后真跑该动作，确认 trace 的 policy 行出现 `allow` + 引用（文件名#序号），而非 skip；无依据动作仍能区分「没声明」与「声明了但库里没有」。
4. **发布/审批口径**：判定为 `Weak` 时升级人工，审批页要能看到引用；制度改版后挂起中的请求复查按现行条文重判（`ActionRunService` 已按此声明，需在真实声明后补验）。

## 判据（做完怎么算成）

- 至少一个真实写动作带 `PolicyBasis`；正常执行时 trace 的 policy 行是 `allow` 且带引用，不再是 `skip`。
- 把对应条文从知识库移除/改成不相关 → 同一动作被拒 `policy_no_basis`（或按 `Weak` 升级人工），不静默放行。
- 声明了依据但制度闸未接线 → 被拒 `policy_unavailable`（补测试覆盖）。
- 变异自证：去掉该动作的 `PolicyBasis` 声明 → 「依据哪条规则」断言变红（实跑后恢复）。
