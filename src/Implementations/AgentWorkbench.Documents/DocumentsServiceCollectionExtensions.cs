using AgentWorkbench.Documents.Parsing;
using AgentWorkbench.Documents.Tools;
using AgentWorkbench.Tools.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AgentWorkbench.Documents;

/// <summary>Documents 模块（P0 数据管道）：上传 → 队列 → 后台解析 → 清洗 → 切分。</summary>
public static class DocumentsServiceCollectionExtensions
{
    public static IServiceCollection AddNitroDocuments(
        this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IDocumentParseQueue, DocumentParseQueue>();
        services.AddSingleton<IPdfTextExtractor, PdfTextExtractor>();
        services.AddSingleton<ITextFileExtractor, TextFileExtractor>();
        services.AddSingleton<ITextCleaner, TextCleaner>();
        services.AddSingleton<IChunker, Chunker>();
        services.AddSingleton<DocumentIngestionService>();
        // 启动恢复：把上一进程留下的 pending / parsing 文档重新入队。
        // 没有它，队列（内存）与状态（库）在重启后永久错开，文档停在「解析中」。
        services.AddSingleton<IDocumentParseRecovery, DocumentParseRecovery>();
        services.AddHostedService<DocumentParseWorker>();

        // 文档工具：由文档模块自己注册（工具平台不反向依赖文档仓储）
        services.AddSingleton<IAgentToolProvider, ListDocumentsTool>();
        return services;
    }
}
