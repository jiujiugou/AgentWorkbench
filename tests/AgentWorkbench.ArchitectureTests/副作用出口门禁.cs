using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace AgentWorkbench.ArchitectureTests;

/// <summary>
/// 对应 docs/core/工具执行.md §4.1：propose_action 是普通工具，
/// 不存在绕过工具管线和动作闸的第二条执行路径。
/// </summary>
/// <remarks>
/// <para>这条主张的可证伪形态是：<b>全仓只有 ActionRunService 直接调用 IActionExecutor.ExecuteAsync</b>。
/// 任何工具、宿主端点或领域适配器若自己调执行体，就绕过了五道闸与幂等领取。</para>
/// <para>与 ContextBoundaryTests / HubAuthorizationTests 同类：零生产引用、扫源码文本，是弱一档的结构断言——
/// 守得住「有没有第二处调用」，守不住「这处调用写得对不对」，后者归 S05–S08 的行为判据。</para>
/// </remarks>
public sealed class 副作用出口门禁
{
    /// <summary>执行体调用：_executor / set.Executor / actionExecutor 三种写法都要命中。</summary>
    private static readonly Regex ExecutorCall = new(
        @"\b\w*[Ee]xecutor\s*\.\s*ExecuteAsync\s*\(",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private const string SoleCaller = "ActionRunService.cs";

    [Fact]
    public void 只有动作闸直接调用执行体()
    {
        var (root, files) = ScanSrc();
        var hits = new List<string>();

        foreach (var file in files)
        {
            var code = StripComments(File.ReadAllText(file));
            if (!ExecutorCall.IsMatch(code))
                continue;
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            foreach (var line in code.Split('\n'))
                if (ExecutorCall.IsMatch(line))
                    hits.Add($"{rel}: {line.Trim()}");
        }

        // 防恒真：如果两处调用都被删掉，本条也要红——空集合不能算「唯一出口」。
        Assert.True(hits.Count >= 2,
            $"没扫到执行体调用（命中 {hits.Count} 处），断言已退化成恒真；ActionRunService 应有写动作与查证两次调用。");
        var outsiders = hits.Where(h => !h.Contains("/" + SoleCaller, StringComparison.Ordinal)).ToList();
        Assert.True(outsiders.Count == 0,
            $"发现绕过动作闸的执行体调用：{string.Join(" | ", outsiders)}");
    }

    /// <summary>工具面编译期拿不到审批面：ProposeActionTool 只依赖 IActionRunSubmitter。</summary>
    /// <remarks>端口拆分已由 CoreTests 的负控守过，这里再以结构断言钉住，防止有人把字段类型改回 IActionRunAdmin。</remarks>
    [Fact]
    public void 工具面拿不到审批端口()
    {
        var (root, files) = ScanSrc();
        var tool = files.FirstOrDefault(f => f.EndsWith("ProposeActionTool.cs", StringComparison.Ordinal));
        Assert.NotNull(tool);

        var code = StripComments(File.ReadAllText(tool!));
        Assert.Contains("IActionRunSubmitter", code);
        Assert.DoesNotContain("IActionRunAdmin", code);
        _ = root;
    }

    private static (string Root, IReadOnlyList<string> Files) ScanSrc()
    {
        var root = FindRepoRoot();
        var files = Directory.GetFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                     && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .ToList();
        Assert.True(files.Count > 0, "src 下没扫到任何 .cs，结构断言会恒真。");
        return (root, files);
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
}
