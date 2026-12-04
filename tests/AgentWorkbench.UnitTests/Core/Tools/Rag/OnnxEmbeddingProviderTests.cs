using AgentWorkbench.Knowledge.Abstractions.Embedding;
using AgentWorkbench.Knowledge.Local.Embedding;
using AgentWorkbench.Shared.Options;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AgentWorkbench.UnitTests.Core.Tools.Rag;

/// <summary>
/// <see cref="OnnxEmbeddingProvider"/>：本地模型的配置判定与失败归因（<b>不加载模型</b>）。
/// </summary>
/// <remarks>
/// 本文件刻意不碰真实模型：一旦加载，测试会依赖 90MB 文件是否存在、耗时两秒、
/// 且失败原因混着「环境没配」和「代码写错」。配置判定是纯逻辑，单独测更稳。
///
/// 真实模型能不能算出正确向量，归集成测试与真实语料评测，不在这里。
/// </remarks>
public sealed class OnnxEmbeddingProviderTests
{
    private static OnnxEmbeddingProvider Build(string modelPath, string vocabPath, int dimensions = 512)
        => new(
            Options.Create(new KnowledgeOptions
            {
                Embedding = new EmbeddingOptions
                {
                    Provider = "onnx",
                    ModelPath = modelPath,
                    VocabPath = vocabPath,
                    Dimensions = dimensions
                }
            }),
            NullLogger<OnnxEmbeddingProvider>.Instance);

    [Fact]
    public void 路径为空不算已配置()
    {
        Assert.False(Build(string.Empty, string.Empty).IsConfigured);
    }

    [Fact]
    public void 只配了一半不算已配置()
    {
        var temp = Path.GetTempFileName();
        try
        {
            Assert.False(Build(temp, string.Empty).IsConfigured);
            Assert.False(Build(string.Empty, temp).IsConfigured);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    [Fact]
    public void 文件不存在不算已配置()
    {
        var missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".onnx");

        Assert.False(Build(missing, missing).IsConfigured);
    }

    [Fact]
    public void 文件存在即算已配置但不代表能加载()
    {
        // 契约边界：IsConfigured 只回答「配置齐不齐」，不回答「模型好不好」。
        // 两个空文件也算已配置——真正的可用性要等第一次 EmbedAsync。
        var model = Path.GetTempFileName();
        var vocab = Path.GetTempFileName();
        try
        {
            Assert.True(Build(model, vocab).IsConfigured);
        }
        finally
        {
            File.Delete(model);
            File.Delete(vocab);
        }
    }

    [Fact]
    public void 名称与默认模型名固定()
    {
        var provider = Build(string.Empty, string.Empty);

        Assert.Equal("onnx", provider.Name);
        Assert.Equal("bge-small-zh-v1.5", provider.Model);
    }

    [Fact]
    public void 维度取自配置()
    {
        Assert.Equal(512, Build(string.Empty, string.Empty, 512).Dimensions);
        Assert.Equal(768, Build(string.Empty, string.Empty, 768).Dimensions);
    }

    [Fact]
    public async Task 未配置时调用被归为永久失败且提示未配置()
    {
        // 负控：把 GetServiceAsync 里「未配置」的 throw 挪进 try → 消息会变成
        //       「模型加载失败」，本条仍绿但归因变错。判据是消息内容，不是有没有抛。
        var provider = Build(string.Empty, string.Empty);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => provider.EmbedAsync(["任意文本"], CancellationToken.None));

        Assert.Contains("未配置", ex.Message);
        Assert.DoesNotContain("加载失败", ex.Message);

        var failure = EmbeddingFailure.Classify(ex);
        Assert.Equal(EmbeddingFailureCode.NotConfigured, failure.Code);
        Assert.False(failure.IsTransient);
    }

    [Fact]
    public async Task 空输入直接返回空数组而不加载模型()
    {
        // 空批次在批量索引里会出现（文档没有块）。此时不该为了返回空去加载 90MB 模型。
        var provider = Build(string.Empty, string.Empty);

        var vectors = await provider.EmbedAsync([], CancellationToken.None);

        Assert.Empty(vectors);
    }
}
