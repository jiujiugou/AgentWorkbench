using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace AgentWorkbench.ArchitectureTests;

/// <summary>
/// **起 run 的入口只能是 SignalR Hub。** 这条约束以前由一个反射测试守着，那个测试随
/// 2026-12 的测试重构被删掉了，而 AGENTS.md 与 Host 的 README 一直写着「H11 用反射锁住」——
/// 文档说有门禁、代码里没有，比没有门禁更糟：它会让人相信这件事已经被守住了。
///
/// <para>
/// 本文件把它补回来，并且换成**扫源码**而不是反射：特征工程项目的门禁应当能扫
/// <c>src/</c>，因为「新增一个 HTTP 入口」这件事在特性上就看得出来，不需要先把项目跑起来。
/// 两条断言各守一半：
/// </para>
/// <list type="number">
/// <item><c>HarnessController</c> 不得出现任何写动词特性——HTTP 一挂上 POST，就是第二条对话路径。</item>
/// <item><c>IAgentHarness.StreamAsync</c> 的调用点只能是 <c>AgentHub</c>。前一条只管一个文件，
/// 这条管全仓：换一个控制器偷偷调它，第一条看不见。</item>
/// </list>
/// <para>
/// <b>两条都带反例自证</b>：判定函数先在合成字符串上跑一遍，确认它能认出违规写法。
/// 只看「今天没扫到问题」是恒真的绿——正则写错、路径写错、文件改空，结果都是绿。
/// </para>
/// </summary>
public sealed class 起run入口门禁
{
    /// <summary>HTTP 写动词特性：<c>[HttpPost]</c> / <c>[HttpPost("run")]</c> / <c>[HttpDelete]</c> 等。</summary>
    private static readonly Regex WriteVerb = new(
        @"\[\s*Http(?:Post|Put|Patch|Delete)\b",
        RegexOptions.Compiled);

    /// <summary>只读动词特性，用来证明这个文件确实被读到了、而且不是空的。</summary>
    private static readonly Regex ReadVerb = new(
        @"\[\s*HttpGet\b",
        RegexOptions.Compiled);

    /// <summary>
    /// <c>StreamAsync</c> 的调用与定义都认：调用写作 <c>_harness.StreamAsync(</c>，
    /// 定义写作 <c>IAsyncEnumerable&lt;…&gt; StreamAsync(</c>。两者都要能认出来——
    /// 只认带点的调用，会把定义那行漏掉，而那正是允许名单要覆盖的文件。
    /// </summary>
    private static readonly Regex StreamCall = new(
        @"\bStreamAsync\s*\(", RegexOptions.Compiled);

    // 负控：给 HarnessController 加一个 [HttpPost("run")] → 本条红；把 StreamAsync 的调用搬到一个
    // 新的控制器里 → 第二条红；把两个判定函数改坏（比如把 Http 前缀去掉）→ 自证那条红。
    // 三条都在合成分支上验过，不需要改动仓库就能证明判定有效。

    [Fact]
    public void Harness控制器不得出现写动词()
    {
        // 判定函数先自证：它必须能认出违规写法。
        Assert.True(WriteVerb.IsMatch("[HttpPost(\"run\")]"), "判定失效：认不出 [HttpPost]");
        Assert.True(WriteVerb.IsMatch("[HttpDelete]"), "判定失效：认不出 [HttpDelete]");
        Assert.False(WriteVerb.IsMatch("[HttpGet(\"health\")]"), "判定失效：把只读动词误判成写");

        var root = FindRepoRoot();
        var path = Path.Combine(root, "src", "Host", "AgentWorkbench.Webapi", "Api", "HarnessController.cs");
        Assert.True(File.Exists(path), $"找不到 HarnessController：{path}");

        var text = StripComments(File.ReadAllText(path));

        // 恒真的绿等于没验：文件被读空了、或路径指到了别的文件，下面的断言都会通过。
        Assert.True(text.Length > 200, "HarnessController 内容过短——可能读错了文件，本条此刻是恒真的。");
        Assert.True(ReadVerb.IsMatch(text), "HarnessController 里没有任何 [HttpGet]——扫描对象或判定规则失效。");

        var hits = WriteVerb.Matches(text).Select(m => m.Value).ToList();
        Assert.True(
            hits.Count == 0,
            "HarnessController 出现了写动词特性：" + string.Join("、", hits)
            + "\n起 run 的唯一产品入口是 SignalR /hubs/agent。HTTP 起 run 会绕过输入级去重、"
            + "拿不到增量、Stop 找不到目标，并且要单独维护一份身份作用域。"
            + "\n需要程序化起 run 时：产品路径走 Hub，测试内直接调 IAgentHarness.RunAsync。");
    }

    [Fact]
    public void 只有AgentHub可以调用StreamAsync()
    {
        // 判定函数自证：认得出调用，也认得出「定义」——两者都要出现在允许名单里。
        Assert.True(StreamCall.IsMatch("await foreach (var e in _harness.StreamAsync(request, ct))"),
            "判定失效：认不出 StreamAsync 调用");
        Assert.True(StreamCall.IsMatch("public async IAsyncEnumerable<X> StreamAsync("),
            "判定失效：认不出 StreamAsync 的定义");

        var root = FindRepoRoot();
        var srcRoot = Path.Combine(root, "src");
        Assert.True(Directory.Exists(srcRoot), $"找不到 src 目录：{srcRoot}");

        // 允许名单写的是文件名：定义在 Harness 服务里，唯一调用方是 Hub。
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "AgentHarnessService.cs", // StreamAsync 的定义
            "AgentHub.cs",            // 唯一调用方
        };

        var offenders = new List<string>();
        var scanned = 0;

        foreach (var file in Directory.EnumerateFiles(srcRoot, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                continue;

            var name = Path.GetFileName(file);
            if (allowed.Contains(name))
                continue;

            scanned++;
            var text = StripComments(File.ReadAllText(file));
            if (StreamCall.IsMatch(text))
                offenders.Add(name);
        }

        Assert.True(scanned > 0, "一个源文件都没扫到 —— 扫描规则或目录结构失效，本条此刻是恒真的。");

        Assert.True(
            offenders.Count == 0,
            "以下文件调用了 IAgentHarness.StreamAsync，而不是经由 AgentHub："
            + string.Join("、", offenders)
            + "\n起 run 的唯一入口是 SignalR Hub。新增调用方等于新增第二条起 run 的路径，"
            + "它会绕过输入级去重（clientMessageId）与连接级防抖。"
            + "\n确实需要第三个入口时，先回到 Host 的输入身份契约，把身份放进作用域，再改这份允许名单。");
    }

    /// <summary>去掉 <c>//</c> 行注释与 <c>/* */</c> 块注释，只留代码。</summary>
    private static string StripComments(string text)
    {
        var noBlock = Regex.Replace(text, @"/\*.*?\*/", " ", RegexOptions.Singleline);
        return string.Join("\n", noBlock.Split('\n').Select(line =>
        {
            var i = line.IndexOf("//", StringComparison.Ordinal);
            return i >= 0 ? line[..i] : line;
        }));
    }

    /// <summary>从测试输出目录 / 当前目录逐级向上找 AgentWorkbench.slnx，返回其所在目录。</summary>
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
}
