using System.Text.RegularExpressions;
using Xunit;

namespace AgentWorkbench.ArchitectureTests;

/// <summary>
/// 单元测试的目录边界：<c>tests/AgentWorkbench.UnitTests/Core/</c> 下不得出现
/// Host / Domains 的命名空间引用。
/// </summary>
/// <remarks>
/// <para>
/// 这条门禁是<b>补偿</b>：合并 CoreTests 与 HostTests 之前，「内核测试不得引用宿主与业务域」
/// 由 CoreTests 的 csproj 引用本身表达（加一条域引用，架构上立刻说不通）。
/// 合并成一个测试项目后，csproj 必然同时引用 Core 与 Webapi，那条编译期约束消失了。
/// </para>
/// <para>
/// 于是把它降级成源码扫描：弱一档，守得住「有没有写」，守不住「写得对不对」。
/// 位置约定不变：<c>Core/</c> 镜像 <c>src/Core</c> 与 <c>src/Implementations</c>，
/// <c>Host/</c> 镜像 <c>src/Host</c>。测试放在哪个目录，就说明它在测哪一层。
/// </para>
/// </remarks>
public sealed class 单元测试边界门禁
{
    private static readonly string[] ForbiddenInCore =
        ["AgentWorkbench.Webapi", "AgentWorkbench.Erp", "AgentWorkbench.Gitea", "AgentWorkbench.LabBooking"];

    [Fact]
    public void Core目录下的测试不引用宿主与业务域()
    {
        var root = RepoRoot();
        var coreDir = Path.Combine(root, "tests", "AgentWorkbench.UnitTests", "Core");
        Assert.True(Directory.Exists(coreDir), $"目录不存在：{coreDir}");

        var violations = new List<string>();
        foreach (var file in Directory.EnumerateFiles(coreDir, "*.cs", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            foreach (var ns in ForbiddenInCore)
            {
                if (Regex.IsMatch(text, $@"^\s*using\s+{Regex.Escape(ns)}\b", RegexOptions.Multiline))
                    violations.Add($"{Path.GetRelativePath(root, file)} → using {ns}");
            }
        }

        Assert.True(violations.Count == 0,
            "Core/ 下的测试引用了宿主或业务域，说明它测的不是内核：\n  " + string.Join("\n  ", violations));
    }

    // 防恒绿：目录扫不到文件时，上面的循环什么也不查也会过。
    [Fact]
    public void 真的扫到了测试文件_不是空目录恒绿()
    {
        var coreDir = Path.Combine(RepoRoot(), "tests", "AgentWorkbench.UnitTests", "Core");
        var count = Directory.EnumerateFiles(coreDir, "*.cs", SearchOption.AllDirectories).Count();
        Assert.True(count >= 40, $"Core/ 下只扫到 {count} 个文件，边界门禁形同虚设");
    }

    // R0 自证：把一条 forbidden using 塞进临时文件，检查器必须报出来。
    [Fact]
    public void R0自证_违规using能被检出()
    {
        var root = RepoRoot();
        var probe = Path.Combine(root, "tests", "AgentWorkbench.UnitTests", "Core", "__boundary_probe__.cs");
        try
        {
            File.WriteAllText(probe, "using AgentWorkbench.Webapi.Actions;\n");
            var coreDir = Path.Combine(root, "tests", "AgentWorkbench.UnitTests", "Core");
            var hit = Directory.EnumerateFiles(coreDir, "*.cs", SearchOption.AllDirectories)
                .Any(f => Regex.IsMatch(File.ReadAllText(f),
                    @"^\s*using\s+AgentWorkbench\.Webapi\b", RegexOptions.Multiline));
            Assert.True(hit, "探针文件写进去了却没被扫到，检查器不可信");
        }
        finally
        {
            if (File.Exists(probe)) File.Delete(probe);
        }
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AgentWorkbench.slnx")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }
}
