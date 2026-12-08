# AGENTS.md

> **校准基线：`b4d5f2c`（2026-11-10）**。本文只写**工作规则、判断、约束**；不写「代码里有什么」。  
> 需要事实时查代码或运行 §1 的命令。**不要相信本文里的路径、数量、版本号、入口名**——它们会漂。  
> 重核方法：`git log b4d5f2c..HEAD --oneline`；非空只说明基线之后又有提交，按 §1 重核相关事实即可，  
> 不必通读全文。  
> 定位与范围以 `docs/产品目标与范围.md`（v4.3）为**唯一正本**；本文不重新定义需求。

## 0. 文档与代码冲突时（最高优先级，先读这条）

> When a repository's documentation and its existing code disagree, follow the conventions used in the existing code, and in your final reply point out each inconsistency you found between the documentation and the code.

本文件是**给 agent 读的指令文件**，不是事实源。它会以「指令」身份进入上下文，而代码只是工具输出——模型被训练成优先听指令，所以一句过期描述足以让 agent 去调一个已删的方法、或不敢执行本来能跑的命令。**先信代码，并把发现的每一处不一致列在最终回复里**，让漂移变成待办，而不是沉默的坑。

这句只对本项目生效。要覆盖所有仓库，把同一句加到用户级 `~/.codex/AGENTS.md`（本文件不改你的主目录）。

注意方向：本规则假定**文档是过期的那一半**。若仓库正处于迁移中、文档写的是目标态而代码是待淘汰的旧态，不要套用——此时由用户明确说明。

## 1. 事实从哪来（别抄进文档）

判定标准一句话：**agent 能靠读代码或跑一条命令发现的，就不写进文档。**

| 想知道什么          | 怎么取                                                                            |
| -------------- | ------------------------------------------------------------------------------ |
| 项目清单 / 依赖方向    | `dotnet sln list`；解析 `*.csproj` 的 `ProjectReference`；门禁见 `DomainSwapAc01Tests` |
| 目录布局 / 文件数     | `ls src`、`git ls-files`                                                        |
| 迁移号、脚本清单       | `ls src/Implementations/AgentWorkbench.Persistence/Migrations/`、`ls scripts/`  |
| 路由与端点          | 在 `src/Host/AgentWorkbench.Webapi/Api/*.cs` 里 grep `[Route` / `[Http`；Hub 方法名看同目录的 `AgentHub.cs` |
| 工具清单与白名单       | `ToolCatalog`、`appsettings.json` 的 `Harness:Tools:Whitelist`                   |
| MCP server 与开关 | `appsettings.json` 的 `Mcp:Servers` / `Mcp:Enabled`                             |
| 种子账号           | `Identity/IdentitySeeder.cs` 的 `SeedDemoIdentityAsync`（`Program.cs` 只调用它）  |
| 当前校准点是否过期      | `git log b4d5f2c..HEAD --oneline`                                              |

文档与契约的对照矩阵用 `python scripts/kb_check.py --list` 现算，不要手写结果表格；`scripts/schema_dump.py` 是现成的结构导出脚本，需要看库结构时扩它。

## 2. 定位（判断，不是能力清单）

**面向企业私有化部署的受控动作执行底座**：把「模型想做什么」变成「系统真的做了什么」，保证不越权、不重复执行、办错了能追回。  
一句话方向：**不做「会聊 ERP 的 AI」，做「能让 AI 安全碰 ERP 的那一层」**。

底座业务完全无关，动作域承载全部业务语义；底座不单独交付。AI 附加到现有产品的前提：**AI 对现有产品的理解必须来自现有产品本身**，手抄的语义会漂移且漂移时不报错。

三条方向判据：换域底座 diff 为空（AC-01）；任一动作能答「谁 / 何时 / 看到什么 / 依据哪条规则 / 那个系统里变成什么」；**拿掉模型，系统还能安全地拒绝**。四条边界、六句成功判据见正本 §3，**不在此复述**。

判断某段代码或某条处置属底座还是属域，只按正本 §1.3「两层结构」、§1.4「底座只问、不理解」与 §1.6 三条验收约束判，不另立标准。（原 `docs/归属判据.md` 已不在仓库，别去找。）

## 3. 事实源与冻结

- 文档卫生**没有测试类**（曾经的 `DocsHygieneTests` 已随 2026-12 的测试重构删除）。现在由三个脚本执行：`kb_check.py`（元数据与事实对账）、`check_doc_refs.py`（引用是否还解析得到）、`doc_consistency_check.py`（口径漂移，只报 WARN）。三个都被 `./scripts/ci.sh` 跑。
- 正本 `docs/产品目标与范围.md`（v4.3，现行；状态位「待确认」）。历史版本查 `git log -- docs/产品目标与范围.md`；v4.0 之前按旧路径存放，已迁移。
- 过程记录：**当前没有过程记录目录**（`docs/plans/` 已不在仓库）。要留过程，先建目录再写，别指向一个不存在的路径。
- ADR 0013–0019 与能力矩阵**不在本仓**，在 `D:\Code\AgentWorkbench.Py\docs\adr\` 与 `docs\架构\`。本仓**也没有** `docs/adr/`——要看决策记录只能去外仓或 git 历史。ADR 0013「双进程」是设计决定，**尚未实施**。
- 冻结、不作判据：v1 功能需求与 33 条 REQ、阶段 1 设计、113 条验证编号（v1 导航 REMADE 与变更台账已删除，原件在 git 历史）。
- 模块 README 是 **explanation**（为什么这么设计），不是事实源；不要拿它确认接口、入口或配置。

## 4. 写文档 / 改代码的规矩

1. **同一次提交改代码与对应文档**。commit message 写明「文档已校准」或「未涉及文档」；单人项目不另设评审流程。
2. 文档只写**判断、取舍、边界、为什么**。凡是「有哪些模块 / 默认值多少 / 哪个类在哪 / 谁调用谁」，删掉或改成 §1 的命令。
3. **只有陈述现行的符号才带反引号**；已移除、待实现、外部系统的端点一律写纯文本或加 `已移除` / `当前不存在` 前缀。这样一致性检查才不会把合法的历史记录误判成失真。
4. 状态位写 **commit hash**，不写裸日期。日期可以被改而不改正文，hash 不能；hash 只作审计线索，不作保证。
5. 文档按 **tutorial / how-to / reference / explanation** 分开；reference 交给脚本生成或指向命令，explanation 手写且很少变。混在一篇里是最常见的失败形态。
6. 改完跑一次测试。三个文档脚本只做**静态对账**（引用在不在、事实对不对得上、口径漂没漂）；**通过它们不等于文档与代码一致**，别拿绿灯当事实核对。
7. 新增边界时**扩展 `ActionGateway/DomainSwapAc01Tests.cs`**，不要新建「检查文档有没有标题」这类门禁。结构约束（引用方向、业务禁词、唯一副作用出口）才放 `ArchitectureTests`，那里扫源码、是弱一档——守得住「有没有写」，守不住「写得对不对」。失败信息必须点名**被违反的那条边**，而不是「缺标签」。
8. 每写一条新能力，先问「有没有能变红的负控」；没有就不写。
9. **改完代码跑一次 `python scripts/kb_check.py --impact <改动的源码路径>`**：它读 `docs/kb/documents/*.toml`（一份文档一个文件），告诉你该核对哪份文档、关联哪些契约（含缺口）、证据是否还在。这是提醒不是门禁；watch 映射只写在 TOML 里，不在文档或脚本里复制第二份。
   **问「这条承诺去哪确认」就跑 `python scripts/kb_check.py --where <契约ID>`**：一次列出文档节、实现符号、每条测试证据的用例名与强度、以及缺口。契约 ID 是名字，文件位置可变；不要靠翻目录找落点。
10. 引用漂移跑 `python scripts/check_doc_refs.py`，元数据对账跑 `python scripts/kb_check.py`，口径漂移跑 `python scripts/doc_consistency_check.py`（WARN 需人裁决，**禁止拿数量当质量分**）。`docs/kb/**/*.toml` 只存关系、证据指针与**带 expect 的事实声明**，**不存 status**——验证结果是跑出来的，不是写进去的。
11. **提交前跑 `./scripts/ci.sh`**（或 `--fast`，只跑文档三件套）：编译 → 后端全部测试（按 TRX 判红，不看控制台语言）→ 前端判据 → `kb_check` 对账 → 引用漂移 → 口径漂移。`KNOWN_REDS` **当前为空**（旧的 5 条指向已被删除的测试类），**只对名单外的红判失败**；名单里若有对不上本次用例的条目会直接判失败，不许只增不减。修好一条就从名单删一行，别把新红直接加进去当"预期"。
12. **core 文档按「生命周期」组织，不按主题罗列**。两种形态，整篇择一、不得混用：
    - **旧八节**（现存五篇）：`一、负责什么 / 不负责什么` → `二、机制形状` → `三、为什么这么定` → `四、配置口径` → `五、失败与恢复语义` → `六、怎么算验收通过` → `七、未决问题` → `八、与其他五个部件`。
    - **生命周期体**（④ 工具执行 已迁移）：整体运行模型 → 能力准备 → 调用执行 → 与业务执行的分界 → 失败与恢复 → 配置与架构约束 → 契约验收 → 安全假设与未决问题 → 与其他五个部件。  
      迁移时整篇一次改完，不为省事半篇混排；不写附录，选型材料写成判断句而不是能力清单。
13. **往 core 文档加内容前先过四问**：
    1. 它解释系统为什么这样设计？→ 留在架构文档。
    2. 它定义跨模块的责任、行为或安全约束？→ 留在架构文档。
    3. 它描述当前代码 / 配置 / 版本 / 符号 / 测试状态？→ 迁到 `docs/kb/` 或对应事实源（`appsettings`、`csproj`、测试）。
    4. 它解释某个局部实现怎么写、怎么排查、还要做什么？→ 进代码注释、`docs/plans/` 或 runbook。
    **「会变」不等于「该迁出」**：能被机器核对、且不属于架构判断的才迁。反过来，不要为减字数把必要的解释删掉——「为什么白名单和审批必须分离」必须留，「白名单现在有哪些工具」必须走。


14. **改任何 core 文档之前，先读它自己的「本文为什么存在」段，并且只按它判断**：每份 core 文档服务于两件事——**交接边界**（告诉要改这段代码的人哪里不能碰）和**局部验收标准**（这一格做到什么算完成）。目的段写在文档头部，两者都留在文档里，不迁到别处。
    **验证标准从文档写**：文档里的边界声明是源头，验收标准逐条从前面的契约推导；测试与 `docs/kb/contracts/*.toml` 是它的执行形式，不得反过来让测试定义边界，也不得从正本六句抄一套下来当部件验收。**部件级验收 ≠ 项目级成功判据**——正本六句回答「项目成了没有」，部件验收回答「这一格做完了没有」，层级不同，不冲突。
    **不随提问重判**：问「会不会漂」就砍到只剩索引、问「能不能推测试」就写成规格书——都是被问题牵着走，不是按目的判断。目的段不随问题变化；如果目的真的变了，先改目的段，再改文档。

## 5. 架构红线（约束，不随代码漂移）

- `Domains → Core.Ports` 单向；`Core` 下任何项目**不得** import `Domains`（ADR 0017）。跨边界不共享业务类型，`ActionSpec` 参数对底座是不透明 JSON。
- 底座五层不得出现业务概念（AC-02 禁词扫描）；换域时底座五层 diff 为空（AC-01）。**这两条由 `DomainSwapAc01Tests` 承担架构门禁**（含源码哈希快照与负控自证）。
- **五道**闸门（Schema / Permission / BusinessRule / Policy / Audit）必经且 fail-closed；
  第 4 道「制度依据」是 2026-12 加的，回答「这个动作依据哪条制度」，判不了就拒（`no_basis` / 未接线），
  `weak` 升级人工而不是放行。**人工审批按  
  `ActionSpec.RequiresApproval` 逐个配置，不是全局铁律**（草稿可能免审批）。  
  **禁止自动重放带副作用的工具调用**。`RiskLevel` 只用于展示，不得参与决策。
- 工具白名单默认拒绝。MCP 工具**直调、不走五道闸门、不入 `action_trace`**：只接只读工具，写工具必须包装成 `ActionSpec` 经 `propose_action` 提出。当前 `appsettings.json` 的 `AllowTools` 里确实列了写工具（`frappe_create_doc` / `frappe_update_doc`），靠 `ExposeToModel=false` 保证模型拿不到——**改这个开关等于把写工具直接交给模型**，必须同时给出绑定与审批。
- `clientMessageId` 是动作判重的起点；新增任何动作入口前先回到 Host 的输入身份契约，把身份放进作用域。

## 6. 构建与验证

```
dotnet build AgentWorkbench.slnx --nologo
dotnet test tests/AgentWorkbench.UnitTests/AgentWorkbench.UnitTests.csproj --no-build --nologo                # 模块级单测（目录镜像 src/）
dotnet test tests/AgentWorkbench.ArchitectureTests/AgentWorkbench.ArchitectureTests.csproj --no-build --nologo  # 结构门禁（零生产引用，只扫源码）
dotnet test tests/AgentWorkbench.ApplicationTests/AgentWorkbench.ApplicationTests.csproj --no-build --nologo    # 动作闸 / 动作域 / 宿主
dotnet test tests/AgentWorkbench.EndToEndTests/AgentWorkbench.EndToEndTests.csproj --no-build --nologo          # S01–S10 两条链
cd web && npm run build && npm test
```

- **四个测试工程按「被验对象」分，不按大小分**：
  - `UnitTests`：单个模块自己的行为，目录**镜像 `src/`**。它**引了 Host 与 Domains**（合并了原 `CoreTests` 与 `HostTests`），所以「Core 侧不得引 Host / Domains」这条边界**不再由 csproj 守**，改由 `ArchitectureTests/单元测试边界门禁.cs` 扫源码——那条门禁只匹配行首 `using`、禁词名单也不全，别把它当充分条件。
  - `ArchitectureTests`：零生产引用，只扫源码文本。守得住「有没有写」，守不住「写得对不对」。
  - `ApplicationTests`：动作闸、动作域、宿主控制器。
  - `EndToEndTests`：**S01–S10 的流程判据在这里**，形态是两条链（`ChainA` 免审批 / `ChainB` 走审批）。`Segments/SxxSegments.cs` 是断言帮助类，**没有独立 [Fact]**，所以「这一格有测试文件」不等于「这一格被验过」——必须被链调用。
- 三个测试工程共用的件（脚本化模型、链装置）在 `tests/AgentWorkbench.TestKit`，不复制第二份。
- 单格状态用 `python scripts/stage_gate.py Sxx`：先查这一格的 Segments 有没有在链里被调用，再跑那两条链。
- 优先用普通 `build`；若本机 restore 环境异常再退回 `--no-restore`（**不要预先假定 restore 一定坏**，用一次试一次）。`scripts/ci.sh` 自己固定用 `--no-restore`。
- 前端热更新走 `npm run dev`（5173），后端 `bash scripts/dev.sh`（8080），两者需同时在线；`curl` 打 localhost 加 `--noproxy '*'`。后端改动必须重启，热更新只管前端。
- 测试双轨：判定型（正例绿 + **负控能红**）与度量型（指标 + 阈值 + 趋势）。LLM / 检索 / 生成类改动必须更新度量指标。**能由脚本判定的禁止用 AI 判定**，LLM 断言用 mock / 回放。
- 验收 = 正本 §3 六句 + AC-01 / AC-02。**功能数、覆盖率、绿灯数、文档篇数一律不是成功标准**；红灯中有一批是「功能未实现」的预期红，不是失败。

## 7. 约束

- `.workbuddy/` 含真名、简历、求职信息，**任何情况下不得提交**；它是本地笔记，不是项目文档。
- 不提交 `bin/` `obj/` `node_modules/`；前端产物由 vite 直接生成到 `Webapi/wwwroot`（已 gitignore）。
- 数据库变更：FluentMigrator 与 EF Core 仓储混用，新增迁移前**先确认当前机制**，别照旧笔记写死迁移号。
- Python 工具侧 MCP server 放**主仓** `tools/` 下，由 C# Webapi 的 `Mcp:Servers` 以 stdio 拉起。当前实际被拉起的是 `tools/mcp-erpnext/`（第三方包 `frappe-mcp-server`），它**只有被 gitignore 的 `.venv`，没有源码也没有 requirements**——clone 后不可复现，这是已知缺口；`tools/mcp-rag/` 才有 `server.py` + `requirements.txt`。`.venv` 一概不入库。
- ADR 仅记录跨模块、且影响后续模块变迁的架构决策；本仓**没有** ADR 目录（见 §3）。

## 8. 运行时入口（会变，以代码为准）

起 run 的产品入口是 SignalR `/hubs/agent`；**方法名、参数体、可用事件一律以 `src/Host/AgentWorkbench.Webapi/Api/AgentHub.cs` 与前端 `stores/agent.ts` 为准**，不要引用本文或旧文档里的名字。硬约束只有一条：**不得再新增用 HTTP 起 run 的入口**，由 `tests/AgentWorkbench.ArchitectureTests/起run入口门禁.cs` 扫源码守着（两条：`HarnessController` 不得出现写动词；`StreamAsync` 的调用点只能是 `AgentHub`）。

动作链走 `/api/actions`（提交 / 待办 / 审批 / 审计反查）；只读运行详情走 `/api/harness/runs/{id}`。端点清单按 §1 取，别抄。

## 9. 参考

- 正本 `docs/产品目标与范围.md`（v4.3）
- ADR：`D:\Code\AgentWorkbench.Py\docs\adr\`（本仓无 ADR 目录）
- 历史与决策过程：`.workbuddy/memory/`（本地笔记，**不提交**）
