# P06 `Draft` 原语的口径冲突：到底有没有外部记录

**状态**：已关闭

**解决**：补第五原语 `Stage`（外部草稿），不重定义 `Draft`。`Draft` 保留“本地提案、零外部记录”的原义，假域装置不动；Dolibarr 的 `OrderCreate` / `ReceptionCreate` 改标 `Stage`——它们真在对方建草稿单，标 `Draft` 才是名不副实。底座仍只透传原语，不据此决策。判据：`ActionPrimitiveTests` P06-1/2/3；负控实测把 `OrderCreate` 改回 `Draft` → P06-2 红，恢复转绿。正本 §4.9、§4.11、§5.5 已校准。
- 登记：2026-12-09
- 来源：`docs/产品目标与范围.md` §4.9；B1

## 现象

正本 §4.9 写「`Draft` 绝不产生外部记录，`Cancel` 不被当成『本地取消任务』」。而 Dolibarr 的 `dolibarr.supplierorder.create` 标的是 `ActionPrimitives.Draft`、`SideEffecting=true`：它**真的在对方系统建一张草稿单**，只是还没校验。

同一个词在两处指两件事：底座文档里的 Draft 是「本地提案」（还没碰对方），Dolibarr 域的 Draft 是「对方系统里的草稿单据」（已经碰了）。

## 影响

- 按文档口径读代码会得出「Dolibarr 违约」；按代码读文档会得出「文档过时」。两种都不对——真正的问题是原语只有四个，撑不住「外部草稿」这个中间态。
- 影响面不止 Dolibarr：任何有「草稿→提交」状态机的系统都会撞上。ERPNext 的 docstatus=0、Odoo 的 draft 都是这一类。

## 现在有什么

四原语在跑，`SideEffecting` 与 `RequiresApproval` 已能表达「有外部副作用、要审批」。真正缺的是**命名**：`Draft` 一词同时表示「本地提案」与「外部草稿」。

## 缺什么

1. 先定术语：`Draft` 到底是本地还是外部。如果保留「本地提案」，Dolibarr 的 create 应改标 `Submit` 之外的另一原语，或新增第五个原语「外部草稿」。
2. 改完之后，`ActionSpec.Primitive` 的用法与 `docs/core/动作闸.md` 的口径要同步；`Draft` 相关的判据（若有）要重跑。

## 判据（做完怎么算成）

同一个动作在文档、`ActionSpecs`、审计与前端里只有一个原语名；「本地提案零外部调用」与「外部草稿已在对方系统留痕」各有一条判据，且不互相冒充。
