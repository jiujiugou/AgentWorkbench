using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace AgentWorkbench.ArchitectureTests;

/// <summary>
/// 对外写操作必须显式回答「谁可以做」：<b>每个 <c>[HttpPost]/[HttpPut]/[HttpPatch]/[HttpDelete]</c>
/// 要么带 <c>[Authorize(Roles = ...)]</c>，要么显式 <c>[AllowAnonymous]</c>，要么在白名单里并写明理由</b>。
/// </summary>
/// <remarks>
/// <para>
/// 为什么不是「每个类必须有 <c>[Authorize]</c>」：那条已经被 <c>Program.cs</c> 的
/// <c>FallbackPolicy</c>（全局默认拒）解决了——忘了标也是要求登录，所以那条门禁不改变任何行为。
/// 真正的洞在角色层：<c>SettingsController</c> 曾让任何登录用户删掉全部署共用的模型供应商与密钥，
/// 而它「认证通过了」，<c>[Authorize]</c> 一个都拦不住。
/// </para>
/// <para>
/// 白名单是这份断言的<b>审查记录</b>：每条都要能说出「为什么这个写操作不需要角色」。新增端点若不加角色，
/// 就必须改白名单——改白名单这个动作本身会被人看见。白名单里陈旧的条目同样报错，防止它只增不减。
/// </para>
/// <para>
/// <b>弱一档</b>：扫源码文本，守得住「有没有做角色决策」，守不住「角色定得对不对」。
/// 后者是产品口径（谁能上传知识库、谁能改模型），只能靠 review 与文档。
/// </para>
/// </remarks>
public sealed class 写端点授权门禁
{
    /// <summary>写动词特性：<c>[HttpPost]</c> / <c>[HttpPost("{id}/reparse")]</c> 等。</summary>
    private static readonly Regex WriteVerb = new(
        @"^\[\s*Http(?:Post|Put|Patch|Delete)\b",
        RegexOptions.Compiled);

    /// <summary>带角色要求的授权：<c>[Authorize(Roles = "owner,admin")]</c>。无 Roles 的 <c>[Authorize]</c> 不算。</summary>
    private static readonly Regex RolesAttribute = new(
        @"\[\s*Authorize\s*\([^)]*Roles\s*=",
        RegexOptions.Compiled);

    /// <summary>显式公开：<c>[AllowAnonymous]</c>。</summary>
    private static readonly Regex AnonymousAttribute = new(
        @"\[\s*AllowAnonymous\b",
        RegexOptions.Compiled);

    /// <summary>方法签名：<c>public async Task&lt;IActionResult&gt; Name(</c>。</summary>
    private static readonly Regex MethodSignature = new(
        @"^public\s+(?:async\s+)?(?:override\s+)?[\w<>\[\],\.\?]+\s+(?<name>\w+)\s*\(",
        RegexOptions.Compiled);

    /// <summary>类声明：<c>public sealed class Xxx : ControllerBase</c>。</summary>
    private static readonly Regex ClassDeclaration = new(
        @"^public\s+(?:(?:sealed|abstract|partial)\s+)*class\s+(?<name>\w+)",
        RegexOptions.Compiled);

    /// <summary>
    /// 不做角色限制的写操作。key 是 <c>类名.方法名</c>，value 是理由——
    /// 理由写不出来，就说明它本该有角色。
    /// </summary>
    private static readonly Dictionary<string, string> Whitelist = new(StringComparer.Ordinal)
    {
        ["ActionsController.Submit"] =
            "普通成员提交自己的动作请求是正常业务；审批与拒绝才是 owner 的权限（那两个方法自己标了 Roles）",
        ["AuthController.Logout"] =
            "登出自己，没有全局影响",
        ["ConversationsController.Create"] =
            "创建属于自己的会话",
        ["ConversationsController.Delete"] =
            "删除属于自己的会话（仓储按 tenant + user 过滤，越权删返回 404）",
    };

    // 负控：去掉 SettingsController 类上的 [Authorize(Roles=...)] → 本条红，点名 9 个端点；
    // 把 [Authorize(Roles=...)] 降成裸 [Authorize] → 同样红（无 Roles 等于「登录即可」）；
    // 白名单里加一个不存在的方法 → 「陈旧条目」断言红。三条均实跑自证后恢复。
    [Fact]
    public void 写端点必须显式声明角色()
    {
        var root = FindRepoRoot();
        var apiDir = Path.Combine(root, "src", "Host", "AgentWorkbench.Webapi", "Api");
        Assert.True(Directory.Exists(apiDir), $"找不到 Api 目录：{apiDir}");

        var offenses = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var scanned = 0;

        foreach (var file in Directory.EnumerateFiles(apiDir, "*.cs", SearchOption.AllDirectories))
        {
            var lines = StripComments(File.ReadAllText(file)).Split('\n');

            // 类级特性区：类声明行往上连续的 [ ... ] 行。
            var classIndex = Array.FindIndex(lines, l => ClassDeclaration.IsMatch(l.Trim()));
            var className = classIndex >= 0
                ? ClassDeclaration.Match(lines[classIndex].Trim()).Groups["name"].Value
                : Path.GetFileNameWithoutExtension(file);
            var classHasRoles = classIndex >= 0 && AttributeRegion(lines, classIndex).Any(l => RolesAttribute.IsMatch(l));

            var pendingWrite = false;
            var methodAttrs = new List<string>();

            foreach (var raw in lines)
            {
                var line = raw.Trim();

                if (WriteVerb.IsMatch(line))
                {
                    pendingWrite = true;
                    methodAttrs.Clear();
                    continue;
                }

                if (pendingWrite && line.StartsWith("[", StringComparison.Ordinal))
                {
                    methodAttrs.Add(line);
                    continue;
                }

                if (!pendingWrite)
                    continue;

                var sig = MethodSignature.Match(line);
                if (!sig.Success)
                    continue;

                pendingWrite = false;
                scanned++;

                var method = sig.Groups["name"].Value;
                var key = $"{className}.{method}";
                seen.Add(key);

                if (classHasRoles || methodAttrs.Any(l => RolesAttribute.IsMatch(l)))
                    continue;
                if (methodAttrs.Any(l => AnonymousAttribute.IsMatch(l)))
                    continue;
                if (Whitelist.ContainsKey(key))
                    continue;

                offenses.Add($"{Path.GetFileName(file)} → {key}");
            }
        }

        // 恒真的绿等于没验。
        Assert.True(scanned > 0, "没有扫到任何写端点 —— 扫描规则或 Api 目录失效，这条断言此刻是恒真的。");

        Assert.True(
            offenses.Count == 0,
            "以下写操作没有回答「谁可以做」——既没有 [Authorize(Roles = ...)]，也没有 [AllowAnonymous]，"
            + "也不在白名单里：\n  "
            + string.Join("\n  ", offenses)
            + "\n要么加角色，要么显式匿名并写明理由，要么进白名单（白名单每条都要有理由）。");

        var stale = Whitelist.Keys.Where(k => !seen.Contains(k)).OrderBy(k => k).ToList();
        Assert.True(
            stale.Count == 0,
            "白名单有陈旧条目（方法已改名或删除），白名单只能反映现状：\n  "
            + string.Join("\n  ", stale));
    }

    /// <summary>从 <paramref name="declarationIndex"/> 往上收集连续的特性行。</summary>
    private static IEnumerable<string> AttributeRegion(string[] lines, int declarationIndex)
    {
        for (var i = declarationIndex - 1; i >= 0; i--)
        {
            var line = lines[i].Trim();
            if (line.Length == 0)
                continue;
            if (line.StartsWith("[", StringComparison.Ordinal))
            {
                yield return line;
                continue;
            }
            yield break;
        }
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
