#pragma warning disable SKEXP0001
#pragma warning disable CS0618 // 官方建议改用 DI 扩展；这里要按配置懒加载，只能直接用工厂

using System.Diagnostics;
using AgentWorkbench.Knowledge.Abstractions.Embedding;
using AgentWorkbench.Shared.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.SemanticKernel.Connectors.Onnx;

namespace AgentWorkbench.Knowledge.Local.Embedding;

/// <summary>
/// 进程内 ONNX Embedding（bge-small-zh-v1.5）：模型只在首次调用时加载，不占启动时间。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么用 Mean 池化而不是 CLS：</b>BGE 官方要求 CLS + L2 归一化，但官方 connector 的
/// <see cref="EmbeddingPoolingMode"/> 只有 Mean / Max / MeanSquareRootTokensLength。
/// 实测同一组中文句子：Mean 的同义对均值 0.8055、无关最高 0.5549（区分度 0.25），
/// Max 的无关被抬到 0.7485（区分度 0.13）。因此选 Mean，并把归一化打开——
/// 归一化后 L2 = 1，才与 <c>CosineDistance</c> 的语义一致。
/// </para>
/// <para>
/// <b>懒加载是刻意的：</b>90MB 模型读盘约 100ms、常驻内存 150–250MB。配了但没用到的进程不该付这笔钱；
/// 加载失败也只影响向量路，全文检索仍然可用（失败归因交给外层装饰器）。
/// </para>
/// </remarks>
public sealed class OnnxEmbeddingProvider : IEmbeddingProvider, IDisposable
{
    private readonly EmbeddingOptions _options;
    private readonly ILogger<OnnxEmbeddingProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private BertOnnxTextEmbeddingGenerationService? _service;
    private string? _loadError;

    public OnnxEmbeddingProvider(IOptions<KnowledgeOptions> options, ILogger<OnnxEmbeddingProvider> logger)
    {
        _options = options.Value.Embedding;
        _logger = logger;
    }

    public string Name => "onnx";

    public string Model => string.IsNullOrWhiteSpace(_options.Model) ? "bge-small-zh-v1.5" : _options.Model;

    /// <summary>路径齐备且文件存在；不代表模型一定能加载。</summary>
    public bool IsConfigured => ResolvePaths(out _, out _);

    public int Dimensions => _options.Dimensions;

    public async Task<float[][]> EmbedAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken)
    {
        if (texts.Count == 0)
            return [];

        var service = await GetServiceAsync(cancellationToken);
        var result = await service.GenerateEmbeddingsAsync(texts.ToList(), null, cancellationToken);

        var vectors = new float[result.Count][];
        for (var i = 0; i < result.Count; i++)
            vectors[i] = result[i].ToArray();

        return vectors;
    }

    private async Task<BertOnnxTextEmbeddingGenerationService> GetServiceAsync(CancellationToken cancellationToken)
    {
        if (_service is { } ready)
            return ready;
        if (_loadError is { } failed)
            throw new InvalidOperationException(failed);

        // 路径缺失是「没配」，不是「加载失败」。放在 try 外面，避免被下面的 catch
        // 包装成「模型加载失败」——两者归因不同：前者改配置，后者查模型文件。
        if (!ResolvePaths(out var modelPath, out var vocabPath))
        {
            throw new InvalidOperationException(
                "Embedding 未配置（Provider=onnx，但 ModelPath / VocabPath 为空或文件不存在）。");
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_service is { } cached)
                return cached;

            var sw = Stopwatch.StartNew();
            _service = BertOnnxTextEmbeddingGenerationService.Create(
                modelPath, vocabPath,
                new BertOnnxOptions
                {
                    PoolingMode = EmbeddingPoolingMode.Mean,
                    NormalizeEmbeddings = true,
                    MaximumTokens = 512
                });

            _logger.LogInformation(
                "ONNX 模型已加载：{Model} 维度={Dimensions} 耗时={ElapsedMs}ms",
                Model, Dimensions, sw.ElapsedMilliseconds);
            return _service;
        }
        catch (Exception ex)
        {
            _loadError = $"ONNX 模型加载失败（{Model}）：{ex.Message}";
            _logger.LogError(ex, "{Error}", _loadError);
            throw new InvalidOperationException(_loadError, ex);
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool ResolvePaths(out string modelPath, out string vocabPath)
    {
        modelPath = _options.ModelPath ?? string.Empty;
        vocabPath = _options.VocabPath ?? string.Empty;
        return !string.IsNullOrWhiteSpace(modelPath) && !string.IsNullOrWhiteSpace(vocabPath)
            && File.Exists(modelPath) && File.Exists(vocabPath);
    }

    public void Dispose()
    {
        _service?.Dispose();
        _gate.Dispose();
    }
}
