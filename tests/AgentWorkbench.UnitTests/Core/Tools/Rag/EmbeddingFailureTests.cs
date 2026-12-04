using AgentWorkbench.Knowledge.Abstractions.Embedding;
using Xunit;

namespace AgentWorkbench.UnitTests.Core.Tools.Rag;

/// <summary>
/// <see cref="EmbeddingFailure.Classify"/>：把异常归成「重试有没有意义」。
/// </summary>
/// <remarks>
/// 它只回答一件事：<b>这次失败该不该重试</b>。业务链要不要继续（文档转失败、检索降级）
/// 由调用边界决定，不归这里。
///
/// 误判的代价不对称：把永久失败当暂时，会白等 N 次并推迟暴露配置错误；
/// 把暂时当永久，会让一次网络抖动变成一次索引失败。所以两个方向都要有判据。
/// </remarks>
public sealed class EmbeddingFailureTests
{
    private static EmbeddingFailure Classify(Exception ex) => EmbeddingFailure.Classify(ex);

    [Fact]
    public void 鉴权失败是永久的()
    {
        var failure = Classify(new HttpRequestException("unauthorized", null, System.Net.HttpStatusCode.Unauthorized));

        Assert.Equal(EmbeddingFailureCode.Unauthorized, failure.Code);
        Assert.Equal(FailureKind.Permanent, failure.Kind);
        Assert.False(failure.IsTransient);
    }

    [Fact]
    public void 模型不存在是永久的()
    {
        var failure = Classify(new HttpRequestException("not found", null, System.Net.HttpStatusCode.NotFound));

        Assert.Equal(EmbeddingFailureCode.ModelNotFound, failure.Code);
        Assert.False(failure.IsTransient);
    }

    [Fact]
    public void 限流是暂时的()
    {
        var failure = Classify(new HttpRequestException("too many", null, System.Net.HttpStatusCode.TooManyRequests));

        Assert.Equal(EmbeddingFailureCode.RateLimited, failure.Code);
        Assert.True(failure.IsTransient);
    }

    [Fact]
    public void 上游五百是暂时的()
    {
        var failure = Classify(new HttpRequestException("boom", null, System.Net.HttpStatusCode.InternalServerError));

        Assert.Equal(EmbeddingFailureCode.Unavailable, failure.Code);
        Assert.True(failure.IsTransient);
    }

    [Fact]
    public void 没有状态码的连接失败是暂时的()
    {
        // StatusCode 为空表示没走到 HTTP 层：连接拒绝、DNS 失败。这些都值得重试一次。
        var failure = Classify(new HttpRequestException("connection refused"));

        Assert.Equal(EmbeddingFailureCode.Unavailable, failure.Code);
        Assert.True(failure.IsTransient);
    }

    [Fact]
    public void 超时是暂时的()
    {
        var failure = Classify(new TimeoutException("timed out"));

        Assert.Equal(EmbeddingFailureCode.Timeout, failure.Code);
        Assert.True(failure.IsTransient);
    }

    [Fact]
    public void 调用方取消不算失败()
    {
        // 用户中断被记成系统故障，会让健康检查长期显示「有过失败」，掩盖真正的问题。
        var failure = Classify(new OperationCanceledException());

        Assert.Equal(EmbeddingFailureCode.Cancelled, failure.Code);
        Assert.Equal(FailureKind.NotFailure, failure.Kind);
    }

    [Fact]
    public void 未配置归为永久失败不重试()
    {
        // 负控：把 ClassifyInvalidOperation 里「未配置」那条删掉 → 本条红（Code 变成 unclassified）。
        var failure = Classify(new InvalidOperationException("Embedding 未配置（Provider=onnx，但 ModelPath 为空）。"));

        Assert.Equal(EmbeddingFailureCode.NotConfigured, failure.Code);
        Assert.Equal(FailureKind.Permanent, failure.Kind);
    }

    [Fact]
    public void 未归类异常按永久处理()
    {
        // 默认不是 Transient：未归类多半是代码缺陷，重试只会把一次失败拖成 N 次等待。
        var failure = Classify(new NullReferenceException("boom"));

        Assert.Equal(EmbeddingFailureCode.Unclassified, failure.Code);
        Assert.False(failure.IsTransient);
    }
}
