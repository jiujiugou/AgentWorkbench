using System.Text.Json;

namespace AgentWorkbench.EndToEndTests;

/// <summary>
/// 一条贯通链的交接物。
///
/// 每个格从这里读上一格写下的值，断言完再写下自己的产出——这就是"前一步喂后一步"。
/// 里面的值全部来自一次真 run，不是各格自己造的，所以第十格才能拿第一格的编号去反查。
///
/// 为什么需要它：一次真 run 在服务端内部一口气跑完，测试只能等它结束再观察。
/// 所谓"顺序执行"指的是<b>数据依赖的顺序</b>——这一格读的是上一格真跑出来的东西，
/// 不是十个互不相干的测试各造一份数据。
/// </summary>
public sealed class ChainState
{
    // ── 第一格：输入侧 ────────────────────────────────────────────
    /// <summary>客户端生成的本次输入编号。整条链靠它回答"这是哪次输入"。</summary>
    public string MessageId { get; set; } = string.Empty;

    /// <summary>用户发的那句话。全程不改写，所有"一字不改"的断言都拿它当标准。</summary>
    public string Text { get; set; } = string.Empty;

    // ── 第二格：身份与会话 ────────────────────────────────────────
    /// <summary>登录拿到的会话 cookie，建连接时带上。</summary>
    public string Cookie { get; set; } = string.Empty;

    /// <summary>服务端建/找到的会话号。客户端发请求时传的是空值，这个是服务端给的。</summary>
    public string ConversationId { get; set; } = string.Empty;

    /// <summary>登录身份里的用户名，默认是种子账号 wang。</summary>
    public string Subject { get; set; } = "wang";

    /// <summary>登录身份里的租户号，从会话归属列读回来。</summary>
    public string TenantId { get; set; } = string.Empty;

    // ── 观察到的原始材料 ──────────────────────────────────────────
    /// <summary>这条连接收到的全部事件，按到达顺序。各格大多从这里取证。</summary>
    public List<(string Name, string Payload)> Events { get; } = [];

    /// <summary>完成事件的原始内容（已脱离原文档，可反复解析）。</summary>
    public JsonElement DonePayload { get; set; }

    /// <summary>所有答复分片拼起来的正文，第十格用它和库里比对。</summary>
    public string Streamed { get; set; } = string.Empty;

    /// <summary>库里这次 run 的编号，由第十格写入。</summary>
    public long RunId { get; set; }

    // ── 第五格：动作请求 ──────────────────────────────────────────
    /// <summary>这次要调的动作名，由编排层按链选择（甲链免审批、乙链需审批）。</summary>
    public string ActionKey { get; set; } = string.Empty;

    /// <summary>这次要调的参数，JSON 字符串。</summary>
    public string ArgumentsJson { get; set; } = string.Empty;

    /// <summary>由会话号 + 编号 + 动作名 + 参数算出的请求号。它能反查动作流水。</summary>
    public string RequestId { get; set; } = string.Empty;

    // ── 第七、八格：审批与执行 ────────────────────────────────────
    /// <summary>这个动作是否要人批准。编排层按动作声明写入，第七格据此选分支。</summary>
    public bool RequiresApproval { get; set; }

    /// <summary>谁批的。免审批的分支为空。</summary>
    public string? Approver { get; set; }

    /// <summary>对方系统返回的单号，不是本地生成的。</summary>
    public string? ExternalId { get; set; }

    /// <summary>执行前对方系统被调用了多少次，用来证明挂起期间零外呼。</summary>
    public int ExternalCountBefore { get; set; }

    /// <summary>执行后对方系统被调用了多少次。应该恰好比执行前多 1。</summary>
    public int ExternalCountAfter { get; set; }

    // ── 便捷读取 ──────────────────────────────────────────────────
    /// <summary>只要事件名，用来快速判断"有没有发生某件事"。</summary>
    public IReadOnlyList<string> EventNames => Events.Select(e => e.Name).ToList();

    /// <summary>完成事件里说的 run 状态。取不到就是空串。</summary>
    public string DoneStatus => DonePayload.ValueKind == JsonValueKind.Object
        && DonePayload.TryGetProperty("run", out var run)
        && run.ValueKind == JsonValueKind.Object
        && run.TryGetProperty("status", out var status)
        ? status.GetString() ?? string.Empty
        : string.Empty;
}
