namespace AgentWorkbench.ApplicationTests.ActionGateway;

using Xunit;

/// <summary>
/// 「会读写 <c>src/</c> 源码树」的测试共用的集合：<b>彼此不得并行</b>。
///
/// <para>
/// 为什么需要它：<see cref="DomainSwapAc01Tests"/> 为证明快照扫描器非恒真，会临时往
/// <c>src/Core</c> 写一个探针文件再删掉；而 <see cref="CapabilityDirectoryTests"/> 在同一时刻
/// 正扫这棵树。两边并行时，扫描器会读到那个探针（或把它占住导致删除被判权限拒绝），
/// 表现是「单跑全绿、整包偶发红」——那不是被测代码坏了，是两条用例在抢同一个目录。
/// </para>
/// <para>
/// 归到同一个非并行集合，比放宽断言或加重试诚实：这两条本来就该串行。
/// </para>
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SourceScanCollection
{
    public const string Name = "src-scan";
}
