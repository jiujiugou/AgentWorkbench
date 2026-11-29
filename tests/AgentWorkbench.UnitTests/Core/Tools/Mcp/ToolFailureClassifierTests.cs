using System.Net.Http;
using AgentWorkbench.Tools.Mcp;
using Xunit;

namespace AgentWorkbench.UnitTests.Core.Tools.Mcp;

/// <summary>
/// ToolFailureClassifier：判断一次失败到底是「不知道有没有写成」还是「对方明确没接受」。
/// 失败方向是刻意选的——宁可把未知判成失败（不查证、不重放），
/// 也不能把对方的明确拒绝判成未知（会诱人去重试，造成重复副作用）。
/// </summary>
public sealed class ToolFailureClassifierTests
{
    // 负控：把三种异常类型从判断里去掉 → 对应行红。
    public static TheoryData<Exception> 连接类异常 => new()
    {
        new HttpRequestException("connection refused"),
        new TimeoutException("timed out"),
        new IOException("socket closed"),
        new TaskCanceledException("cancelled"),
    };

    [Theory]
    [MemberData(nameof(连接类异常))]
    public void 连接超时与中断都按传输故障(Exception ex)
        => Assert.True(ToolFailureClassifier.IsTransportFailure(ex, ""));

    // 负控：删掉任一关键字 → 对应行红。
    [Theory]
    [InlineData("Cannot reach Frappe")]
    [InlineData("request timed out after 30s")]
    [InlineData("ReadTimeout")]
    [InlineData("FrappeConnectionError: cannot connect")]
    [InlineData("httpx.ConnectError")]
    [InlineData("tool_unavailable")]
    public void 已知的传输故障文案按传输故障(string message)
        => Assert.True(ToolFailureClassifier.IsTransportFailure(null, message));

    // 负控：把 IsTransportFailure 改成默认 true → 本条红。这是最要紧的一个方向：
    // 对方明确拒绝（4xx / 权限 / 校验）必须留在 Failed，不能变成「状态未知」。
    [Theory]
    [InlineData("401 Unauthorized")]
    [InlineData("403 permission denied")]
    [InlineData("422 validation error")]
    [InlineData("Document not found")]
    [InlineData("Duplicate entry 'PUR-001'")]
    public void 对方明确拒绝不按传输故障(string message)
        => Assert.False(ToolFailureClassifier.IsTransportFailure(null, message));

    // 负控：把空消息改成返回 true → 本条红。
    [Fact]
    public void 没有异常也没有消息时不留成未知()
    {
        Assert.False(ToolFailureClassifier.IsTransportFailure(null, ""));
        Assert.False(ToolFailureClassifier.IsTransportFailure(null, "   "));
    }
}
