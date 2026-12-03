# Dolibarr 系统验证对照表

- **适用侧**：私有 ｜ **寿命**：现状 ｜ **最后校准**：2026-12-03
- **性质**：对照用，只列验什么与期望结果，外加实测到的对方行为；不写跑法、不写进度
- **载体**：本机 Dolibarr 24.0.3（MariaDB 11.4.14，端口 3307），不是云端实例

动作域 `src/Domains/Dolibarr` 七条能力：`supplier.query` / `product.query` /
`supplierorder.create` / `supplierorder.validate` / `supplierorder.query` /
`reception.create` / `reception.validate`。

## 一、验什么与期望结果

| 验什么 | 期望结果 |
|---|---|
| supplier.query 真通 | `succeeded` / `dolibarr_read`，`Data.name` 非空 |
| product.query 两个口子 | 产品与库存是两次 HTTP；`stock_readable=true` 才算读到 |
| supplierorder.create | 返回草稿 id；此时对方 ref 是临时号 `(PROV1)` |
| supplierorder.validate | 单号由对方生成（`PO2612-xxxx`）；`Data.verified=true` |
| 校验后必须回查 | validate 后紧跟一次 GET；`Data.status` 来自 GET 而不是 POST 回执 |
| supplierorder.query 的行号 | `lines[].id` 非空 —— 这是建收货唯一必须交接的参数 |
| reception.create 自己取产品 | 调用方只传 `order_line_id`；`fk_product`/`socid` 由执行体从采购单读出 |
| 行号不属于该单 | `failed` / `invalid_payload`，且只发生过一次 GET，零建单 |
| reception.validate | 单号 `RCP2612-xxxx`；`Data.status="1"` |
| 超时 | `unknown` / `timeout`（不是 `failed`），上层据此只查证不重放 |
| 假密钥 | `failed` / `not_authenticated`，不重试 |
| 对方业务拒绝 | `failed` / `upstream_rejected`，`Data.reason` 带对方原文 |
| 未配置 / 写未开 | `failed`，`HttpCallCount=0`，零 HTTP |

## 二、对方在 API 层强制什么、不强制什么（2026-12-03 实测）

这一节是这套载体的核心价值：**它的判定不完整**，缺口正好落在我们四道闸的位置上。

| 负控 | 对方结果 | 谁在判 |
|---|---|---|
| 假 API 密钥 | 401 | 对方 |
| 缺 `socid` | 400 `socid field missing` | 对方 |
| `socid` 不存在 | 500 拒绝 | 对方 |
| 空发票去校验 | 500「对象必须有要验证的行」 | 对方 |
| 停用产品进采购单去校验 | 500 `ErrorOneLineContainsADisactivatedProduct` | 对方 |
| 单号前缀 | 草稿 `(PROV1)`；校验后才给 `PO2612-xxxx` | 对方 |
| **空采购单去校验** | **200 通过** | **我们（`supplierorder.create` 业务判据）** |
| **`qty=-5` 建单** | **200 通过，总额变 -565** | **我们（qty > 0）** |
| **超收**（订 10 收 10 再收 5） | **200 通过，库存 15** | **无人判，已知缺口** |
| **重复校验** | **仍返回 200 成功**，不是 304 | **回查才是事实** |

## 三、实测跑通的那条链（真单据号）

```
POST /thirdparties            → socid
POST /products (status_buy=1) → prodid
POST /supplierorders          → 草稿，总额 1130
POST /supplierorders/{id}/validate → PO2612-0003（对方编号模块生成）
POST /receptions (origin_line_id)  → RCP2612-0004
POST /receptions/{id}/validate     → 库存 10 → 15
POST /supplierinvoices + /lines(pu_ht) → SI2612-0002，状态已校验
```

## 四、对方接口的硬事实（写适配层必须知道）

1. 认证头是 `DOLAPIKEY`；Bearer 与 `token` 两种写法都 401。
2. 入口是 `/api/index.php`，不是 `/api`。
3. 采购单行的单价字段叫 `subprice`；发票行的单价字段叫 `pu_ht` —— 两个名字，别复用。
4. 收货行必须带 `fk_entrepot` + `origin_line_id` + `element_type=supplier_order`；少一个就变成「孤立收货」：单能建、能校验，但库存不动。
5. 库存是否入库由常量 `STOCK_CALCULATE_ON_RECEPTION` 决定，默认关。
6. POST 空体会被当 `text/plain` 拒 403，所以无参的 validate 也要发 `{}`。
7. 采购单/发票的「已收/已开票」标记靠 `element_element` 关联，REST 建的单不会自动挂回采购单 —— 所以 `billed` 恒为 0、`receptions` 恒为空。
8. Dolibarr 24 的 sqlite3 驱动是坏的（`sqlite3.class.php:1429` 调不存在的 `dbIF()`），载体必须 MariaDB。

## 五、怎么复跑

```bash
# 起载体（MariaDB 3307 + PHP 内置服务器 8090）
bash /d/resource/_probe/start-dolibarr.sh

# 只读验收（三条）
AW_DOLIBARR_RUN_LIVE=1 AW_DOLIBARR_APIKEY=<密钥> \
  dotnet test tests/AgentWorkbench.ApplicationTests --filter "FullyQualifiedName~DolibarrLiveTests"

# 含写链（会在对方库里留单据）+ 双真域并存
AW_DOLIBARR_RUN_LIVE=1 AW_DOLIBARR_ALLOW_WRITES=1 AW_DOLIBARR_APIKEY=<密钥> \
AW_GITEA_RUN_LIVE=1 AW_GITEA_TOKEN=<token> \
  dotnet test tests/AgentWorkbench.ApplicationTests --filter "FullyQualifiedName~DolibarrLiveTests|FullyQualifiedName~TwoLiveDomainsTests"
```

缺开关时这些测试直接返回，**是「没跑」不是「通过」**。
