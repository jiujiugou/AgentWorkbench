using AgentWorkbench.Runtime.Session;
using Xunit;

namespace AgentWorkbench.UnitTests.Core.Runtime.Session;

/// <summary>
/// 记忆类别归一化：写入时统一口径，避免 <c>"Fact"</c> / <c>"fact "</c> / <c>"FACT"</c>
/// 在库里变成三个类别，导致按类别过滤（<see cref="MemoryQuery.Kinds"/>）时漏掉本该命中的记忆。
/// </summary>
public sealed class MemoryKindsTests
{
    // 负控：把 Session 里的 IsNullOrWhiteSpace 换成 IsNullOrEmpty → 空白串原样返回，三条用例里的空白那条红。
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void 空值回落到fact类别(string? kind)
    {
        Assert.Equal(MemoryKinds.Fact, MemoryKinds.Normalize(kind));
    }

    // 负控：删掉 Trim() → 首尾带空白的那条红；删掉 ToLowerInvariant() → 两处大小写断言红。
    [Fact]
    public void 去掉首尾空白并转成小写()
    {
        Assert.Equal("fact", MemoryKinds.Normalize(" FACT "));
        Assert.Equal("preference", MemoryKinds.Normalize("Preference"));
        Assert.Equal("decision", MemoryKinds.Normalize("Decision\r\n"));
    }

    // 负控：给 Normalize 加上「不在 MemoryKinds.All 里就回落 fact」的白名单校验 → 本条红。
    // 类别是调用方可扩展的标签，不是封闭枚举（见 MemoryKinds.cs 注释），擅自收窄会让自定义类别静默变成 fact。
    [Fact]
    public void 自定义类别不被白名单改写()
    {
        Assert.Equal("company-policy", MemoryKinds.Normalize("Company-Policy"));
    }
}
