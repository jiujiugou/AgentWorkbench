namespace AgentWorkbench.Shared.Options;

/// <summary>
/// 宿主级的模型运行参数（当前只有系统提示词）。
/// </summary>
/// <remarks>
/// 端点（BaseUrl / ApiKey / Model）不在这里：唯一来源是设置页写入数据库的供应商，
/// 由 <c>IChatClientFactory</c> 读取激活供应商解析。这里不再提供配置回退。
/// </remarks>
public sealed class ProviderOptions
{
    public const string SectionName = "Provider";

    /// <summary>系统提示词；与具体供应商无关，因此留在宿主配置里。</summary>
    public string SystemPrompt { get; set; } =
        "你是 AgentWorkbench 的通用 AI 助手，回答准确、简洁，必要时使用工具。";
}
