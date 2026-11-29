# Gitea 系统验证对照表

- **适用侧**：私有 ｜ **寿命**：现状 ｜ **最后校准**：2026-11-27
- **性质**：对照用，只列验什么与期望结果；不写跑法、结果、缺口

基线 N = 跑前 curl `?state=all` 的议题总数。标「curl」的项须查对方系统，不能只信我们的判定。

| 验什么 | 期望结果 |
|---|---|
| repo.query 真通 | `succeeded` / `gitea_read` |
| 白名单投影 | `Data` 不含 `email`，含 `state_permissions` |
| issue.query 不存在的号 | `failed` / `not_found_or_forbidden` |
| issue.close 的 PATCH 码 | HTTP 201 |
| 真 API 查状态 | create 拿单号 → query 查得到、`state=open`；curl 查得到该号，总数 N+1 |
| 未审批零外呼 | `rejected` / `approval_denied`，`HttpCallCount=0`；curl 总数 N |
| 同 request_id 两次 | 二次 `replayed_from_idempotency`；curl 总数 N+1 |
| 超时只查证不重放 | 写 1 次、查证 1 次、无第二次写；curl 总数 ≤ N+1 |
| 审计五字段 | 轨迹非空，每条 `RequestId`/`Stage`/`Outcome`/`Arguments` 非空；curl 外部单号查得到 |
| 时间标注 | 按实际后缀：`Z`→`utc-rfc3339`，带偏移→`source-offset-rfc3339`，无后缀→`unknown` |
| 401 | 映射 `not_authenticated`，`HttpCallCount=1` |
| 403 | 响应不带 scope 清单 |
| 5xx/429 | 只重试读，不重试写 |
