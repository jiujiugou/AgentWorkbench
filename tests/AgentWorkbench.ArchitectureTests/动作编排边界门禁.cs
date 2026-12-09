using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace AgentWorkbench.ArchitectureTests;

/// <summary>
/// 动作编排（链外第二格）的 Negative 边界：只钉「不做什么」，不钉「怎么做」。
///
/// 分工：行为判据在 <c>tests/AgentWorkbench.UnitTests/Core/ActionOrchestration/</c>，
/// 本文件只守那些「跑起来看不见、但一越界就换不了域」的结构事实——
/// 依赖面、禁词、台账语义。结构断言是弱一档的：守得住「有没有出现」，守不住「写得对不对」。
///
/// 七条边界里能落成本门禁的：
///   1. 不碰 MAF Workflows（它的图编的是 agent/function 执行路径，
///      不带审批挂起与派生请求号，不是我们的等价物；三个 csproj 里悬空引用必须清掉）
///   2. 幂等判据不来自台账（编排不许读 workflow_steps.status 做放行）
///   3. 不自动补偿（失败后不许自己调补偿动作）
///   4. 不另起审计表（不许写 action_trace 的替代品）
///   5. 顺序不来自模型（不许从模型输出里读「下一步做什么」）
///   6. 只引用契约层（编译期前提：换域时编排源码才可能 diff 为空）
///   7. 不认识任何具体动作域的名字（业务字段映射归域，不归底座）
///
/// 与 ContextBoundaryTests / 副作用出口门禁同类：零生产引用、扫源码与 csproj 文本，
/// 每条都带负控自证：同一套扫描器遇到故意构造的违规样本必须命中，
/// 否则「零命中」就是恒真断言，没有意义。
/// </summary>
public sealed class 动作编排边界门禁
{
    private const string WorkflowsPackage = "Microsoft.Agents.AI.Workflows";

    /// <summary>走步骤的执行器。补偿禁令只对它生效：一出现补偿就是编排自己发起第二次外部写。</summary>
    private const string OrchestratorPath =
        "src/Core/ActionOrchestration/AgentWorkbench.ActionOrchestration/ActionOrchestrator.cs";

    /// <summary>收场服务所在目录。它可以说补偿，但不许直接碰外部系统。</summary>
    private const string SettlementDir = "src/Core/Actions/AgentWorkbench.ActionSettlement";

    /// <summary>三条不许出现在编排代码里的符号；注释里解释「为什么不用」不算违规。</summary>
    private static readonly (string Symbol, string Reason)[] ForbiddenInOrchestration =
    {
        ("workflow_steps.status", "幂等判据必须来自动作闸的 checkpoint 与 action_trace，不来自台账"),
        ("WorkflowStepStatuses", "台账状态只给人看，不许参与恢复放行"),
        // 补偿：由动作域定义的独立动作，编排执行器不许自动发起。
        // 2026-12-09 收窄口径：流程「定义」可以声明抵消哪一步（ActionFlow.Compensation），
        // 收场「服务」可以把它翻译成一条动作请求（独立项目 ActionSettlement）；
        // 唯一不许出现补偿的是<b>走步骤的执行器</b> ActionOrchestrator.cs ——
        // 那里一出现补偿，就是编排自己在发起第二次外部写。见下方 ⑥。
        ("Compensat", "编排执行器不许自动发起补偿（只扫 ActionOrchestrator.cs）"),
        ("ActionTraceAlternate", "不许写 action_trace 的替代品；审计只有一套"),
        ("NextStepFromModel", "顺序来自业务流程定义，不许从模型输出里读"),
    };

    // ── ① 不碰 MAF Workflows ──────────────────────────────────────

    /// <summary>
    /// 全仓 csproj 零引用 MAF Workflows。
    /// 引用还在时本条红；删掉三个引用后转绿。
    /// </summary>
    [Fact]
    public void 全仓不引用MAF工作流包()
    {
        var (root, projects) = ScanProjects();
        var hits = new List<string>();

        foreach (var project in projects)
        {
            var text = File.ReadAllText(project);
            if (text.Contains(WorkflowsPackage, StringComparison.Ordinal))
                hits.Add(Path.GetRelativePath(root, project).Replace('\\', '/'));
        }

        Assert.True(hits.Count == 0,
            $"发现 MAF Workflows 悬空引用：{string.Join(" | ", hits)}。" +
            "它编的是 agent/function 执行路径，不带审批挂起与派生请求号，不是动作编排的等价物。");

        // 负控：扫描器必须能抓到引用，否则上面的零命中是恒真。
        const string sample = "<PackageReference Include=\"Microsoft.Agents.AI.Workflows\" Version=\"1.23.0\" />";
        Assert.Contains(WorkflowsPackage, sample);
    }

    // ── ②–⑤ 编排代码里的五个禁词 ──────────────────────────────────

    /// <summary>
    /// 编排目录一旦出现，扫它的代码行（注释不算）断言五个禁词零命中。
    /// 目录不存在时本条自检通过——但负控样本仍必须命中，防止扫描器恒返回 0。
    /// </summary>
    [Fact]
    public void 编排代码不含五类越权符号()
    {
        var root = FindRepoRoot();
        var dirs = new[]
        {
            "src/Core/ActionOrchestration/AgentWorkbench.ActionOrchestration",
            // 预留路径：若编排日后改挂在 Actions / Runtime 下，禁令仍覆盖。
            "src/Core/Actions/AgentWorkbench.ActionOrchestration",
            "src/Core/Runtime/AgentWorkbench.Runtime.Orchestration",
        }.Select(d => Path.Combine(root, d)).Where(Directory.Exists).ToList();

        Assert.True(dirs.Count > 0, "编排目录不存在——禁令扫的是空气，请检查路径。");

        var code = string.Join("\n", dirs.SelectMany(d =>
            Directory.GetFiles(d, "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                         && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                .Select(f => StripComments(File.ReadAllText(f)))));

        foreach (var (symbol, reason) in ForbiddenInOrchestration)
        {
            if (string.Equals(symbol, "Compensat", StringComparison.Ordinal))
            {
                // 只扫「执行器」这一个文件：定义（ActionFlow）与收场（ActionSettlement）都能说到补偿，
                // 但发起只能有一个地方，而且不是这里。扫描器仍然要能抓到违规样本（见下方负控）。
                var orchestrator = Path.Combine(root, OrchestratorPath);
                var orchestratorCode = File.Exists(orchestrator)
                    ? StripComments(File.ReadAllText(orchestrator))
                    : "";
                Assert.Equal(0, CountOccurrencesIgnoreCase(orchestratorCode, symbol));
                Assert.True(CountOccurrencesIgnoreCase("// Compensation(a)", symbol) > 0,
                    "负控：扫描器抓不到补偿字样，这条禁令就是恒真。");
            }
            else
            {
                Assert.Equal(0, CountOccurrences(code, symbol)); // reason 见上方注释
            }
        }

        // 负控：同一套扫描器在违规样本上必须命中，否则「零命中」恒真。
        var sample = string.Join("\n", ForbiddenInOrchestration.Select(x => $"var x = {x.Symbol};"));
        Assert.True(CountOccurrences(sample, "workflow_steps.status") > 0);
        Assert.True(CountOccurrences(sample, "WorkflowStepStatuses") > 0);
        Assert.True(CountOccurrencesIgnoreCase(sample, "Compensat") > 0);
        Assert.True(CountOccurrences(sample, "ActionTraceAlternate") > 0);
        Assert.True(CountOccurrences(sample, "NextStepFromModel") > 0);
    }

    /// <summary>
    /// 状态表注释里的「不参与恢复放行」是契约的一部分：
    /// WorkflowStepRecord 若被加了放行语义的符号，本条红。
    /// 这是①定义的硬证据——P4 台账只能看，不能当判据。
    /// </summary>
    [Fact]
    public void 工作流步骤台账仍标注不参与放行()
    {
        var root = FindRepoRoot();
        var file = Path.Combine(root, "src/Implementations/AgentWorkbench.Domain/Workflow/WorkflowRecords.cs");
        Assert.True(File.Exists(file), "找不到 WorkflowRecords.cs，台账边界的证据源消失。");

        var text = File.ReadAllText(file);
        Assert.Contains("不参与恢复放行", text);
        Assert.Contains("恢复放行由 MAF checkpoint 决定", text);
    }

    /// <summary>
    /// 收场服务不直接碰外部系统：目录里不许出现执行体调用。
    ///
    /// 为什么单独立一条：收场要「抵消」，最容易的写法是 resolve 到域、直接
    /// <c>Executor.ExecuteAsync</c>。那样抵消就绕过了五道闸、审批、幂等与审计——
    /// 与「执行只有一条出口」直接冲突。收场只能把请求交给 <c>IActionRunSubmitter</c>。
    ///
    /// 注意这是文本级断言（弱一档）：守得住「有没有出现」，守不住「有没有绕路」。
    /// </summary>
    [Fact]
    public void 收场服务不直接调用执行体()
    {
        var root = FindRepoRoot();
        var dir = Path.Combine(root, SettlementDir);
        Assert.True(Directory.Exists(dir), "收场目录不存在——禁令扫的是空气。");

        var code = string.Join("\n", Directory.GetFiles(dir, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                     && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Select(f => StripComments(File.ReadAllText(f))));

        Assert.Equal(0, CountOccurrences(code, "ExecuteAsync"));
        Assert.Equal(0, CountOccurrences(code, "IActionExecutor"));

        // 负控：同一个扫描器对违规样本必须命中，否则零命中是恒真。
        Assert.True(CountOccurrences("await set.Executor.ExecuteAsync(spec, request, ct);", "ExecuteAsync") > 0);
    }

    // ── ⑥–⑦ 换域不改：编排只认识契约，不认识任何具体域 ────────────

    /// <summary>
    /// 编排项目的 ProjectReference 只允许一个：Core/Ports。
    /// 引用 Domains 就把某一家企业的业务语义写进底座；引用 Persistence 把存储拖进底座；
    /// 引用 ActionGateway 把「一次副作用」的实现和「串多次」绑死，动作闸就换不掉了。
    /// 这是「换域零改动」在编译期唯一能硬验的部分（文档 §7.2 第 2 条）。
    /// </summary>
    [Fact]
    public void 编排项目只引用契约层()
    {
        var root = FindRepoRoot();
        var csproj = Path.Combine(root,
            "src/Core/ActionOrchestration/AgentWorkbench.ActionOrchestration/AgentWorkbench.ActionOrchestration.csproj");
        Assert.True(File.Exists(csproj), "找不到编排项目的 csproj，引用面无从核对。");

        var refs = ParseProjectReferences(File.ReadAllText(csproj));
        Assert.Equal(["AgentWorkbench.Ports"], refs);

        // 负控：解析器必须真读得到引用，否则空集合与「只引用契约层」无从区分。
        Assert.Equal(["AgentWorkbench.Ports"],
            ParseProjectReferences("""<ProjectReference Include="..\..\Ports\AgentWorkbench.Ports.csproj" />"""));
        Assert.Equal(["AgentWorkbench.Erp"],
            ParseProjectReferences("""<ProjectReference Include="..\..\Domains\Erp\AgentWorkbench.Erp.csproj" />"""));
    }

    /// <summary>
    /// 编排源码里不许出现任何具体动作域的名字。出现了说明它开始认识这家企业的业务，
    /// 换一家就要改——AC-01 当场失败。扫的是剔除注释后的源码文本。
    /// </summary>
    [Fact]
    public void 编排源码不含任何具体动作域的名字()
    {
        var root = FindRepoRoot();
        var dir = Path.Combine(root, "src/Core/ActionOrchestration/AgentWorkbench.ActionOrchestration");
        Assert.True(Directory.Exists(dir), "编排目录不存在——禁令扫的是空气，请检查路径。");

        var code = string.Join("\n", Directory.GetFiles(dir, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                     && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Select(f => StripComments(File.ReadAllText(f))));

        string[] domainNames = ["Procurement", "Erp", "Gitea", "FakeActionSet", "LabAction"];
        var hits = domainNames.Where(n => CountOccurrences(code, n) > 0).ToArray();

        Assert.True(hits.Length == 0,
            $"编排源码里出现了具体动作域的名字：{string.Join("、", hits)}。" +
            "底座认识业务名词就换不了域——业务字段映射必须由动作域提供，编排只认 ActionKey 与交接物。");

        // 负控：同一扫描器在违规样本上必须命中。
        Assert.True(CountOccurrences("var set = new ProcurementActionSet();", "Procurement") > 0);
        Assert.True(CountOccurrences("var t = new ErpActionSet();", "Erp") > 0);
        Assert.True(CountOccurrences("var g = new GiteaActionSet();", "Gitea") > 0);
    }

    // ── 工具 ──────────────────────────────────────────────────────

    /// <summary>从 csproj 文本读出引用项目的程序集名（无扩展名的文件名）。</summary>
    private static string[] ParseProjectReferences(string csprojText) =>
        Regex.Matches(csprojText, @"<ProjectReference\s+Include=""([^""]+)""")
            .Select(m => m.Groups[1].Value.Replace('\\', '/'))
            .Select(p => Path.GetFileNameWithoutExtension(p))
            .ToArray();

    private static (string Root, IReadOnlyList<string> Projects) ScanProjects()
    {
        var root = FindRepoRoot();
        var projects = Directory.GetFiles(root, "*.csproj", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                     && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .ToList();
        Assert.True(projects.Count >= 20, $"只扫到 {projects.Count} 个 csproj，扫描器可能失效。");
        return (root, projects);
    }

    private static string FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "AgentWorkbench.slnx")))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        throw new DirectoryNotFoundException("未找到 AgentWorkbench.slnx，无法定位仓库根。");
    }

    private static string StripComments(string source)
    {
        var code = new List<string>();
        foreach (var line in source.Split('\n'))
        {
            var t = line.TrimStart();
            if (t.StartsWith("//", StringComparison.Ordinal) ||
                t.StartsWith("/*", StringComparison.Ordinal) ||
                t.StartsWith("*", StringComparison.Ordinal))
                continue;
            code.Add(line);
        }
        return string.Join("\n", code);
    }

    private static int CountOccurrences(string text, string word)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(word, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += word.Length;
        }
        return count;
    }

    private static int CountOccurrencesIgnoreCase(string text, string word)
    {
        var count = 0;
        var index = 0;
        var comparison = StringComparison.OrdinalIgnoreCase;
        while ((index = text.IndexOf(word, index, comparison)) >= 0)
        {
            count++;
            index += word.Length;
        }
        return count;
    }
}
