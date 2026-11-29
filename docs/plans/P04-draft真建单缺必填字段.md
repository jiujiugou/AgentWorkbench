# P04 · draft 真建单缺必填字段

- **适用侧**：公共 ｜ **寿命**：现状 ｜ **最后校准**：2026-11-22 ｜ **状态**：未验

## 现状
MCP 绑定已补（`frappe_create_doc`，`amount → data.remarks`），离网判据绿。真跑被 Frappe 以 `417 + MandatoryError: supplier, items` 明确拒绝——绑定只写备注，建不了真单。

## 试过什么

- 2026-11-22 MCP 绑定补 `frappe_create_doc`，`amount → data.remarks`，离网判据绿。
- 2026-11-22 真跑被 Frappe 以 `417 + MandatoryError: supplier, items` 明确拒绝——绑定只写备注，建不了真单。
- 2026-11-28 绑定扩了 `supplier` / `items` 与行级白名单，真站上草稿→提交→取消全链路已跑通（`PUR-ORD-2026-00021` 等）。
- 2026-11-29 结论：原「缺必填字段」的卡点已解开；但正本 v4.3 §3.5 要求「Draft 必须是本地提案、审批前不得建外部草稿」，当前 `erp.draft` 仍真建外部草稿，**与正本冲突尚未裁决**（见 `docs/交付落实方案.md` §3 第 1 条）。

## 卡在哪
一张真采购单需要 supplier / items 等必填字段，那是业务语义重量，不是传输绑定。

## 下一步
要么把 Draft 的 InputSchema 扩成能收 supplier/items（改业务契约），要么承认草稿只在本地登记。这个取舍涉及产品边界，先定方向再动代码。

## 判定权
对方系统里有没有真的多出一张草稿单。
