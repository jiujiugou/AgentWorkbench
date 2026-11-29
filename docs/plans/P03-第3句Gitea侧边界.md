# P03 · 第3句 Gitea 侧边界

- **适用侧**：公共 ｜ **寿命**：现状 ｜ **最后校准**：2026-11-22 ｜ **状态**：未验

## 现状
ERP 侧同 request_id 只一条已实证（`f1da53e8...`，重放返回 `replayed_from_idempotency`，execute 段 1 个）。

## 试过什么

- 2026-11-22 ERP 侧同 request_id 只一条已实证（`f1da53e8...`，重放返回 `replayed_from_idempotency`，execute 段 1 个），对方系统里只有一条。
- 2026-11-22 Gitea 侧按业务键的读取口尚未接；无 token 时无法真查证。
- 2026-11-29 结论：**尚未在 Gitea 侧做按业务键的独立核对**；随 P02 的 token 到位后一并补。

## 卡在哪
Gitea 侧按业务键的读取口仍缺失。

## 下一步
随 P02 的 token 到位后一并补。

## 判定权
对方按业务键查到的记录条数。见 `docs/验收映射.md` 第 3 句。
