namespace AgentWorkbench.Persistence.ActionStore;

/// <summary>
/// 动作存储的 EF Core 实体。列名由 <c>UseSnakeCaseNamingConvention</c> 统一推导，
/// **表结构仍由 FluentMigrator / <see cref="ActionStoreSchema"/> 定义**——这里只做映射，
/// 不建表、不迁移（与 <c>AppDbContext</c> 同一条规矩）。
///
/// <para>
/// 为什么用可变类而不是 <c>record</c>：EF Core 的实体需要无参构造与可写属性，
/// 位置记录的构造器映射要求参数类型与列类型精确相符（SQLite 的 INTEGER 是 64 位），
/// 那正是 <c>/api/actions/flows/{id}</c> 曾经 500 的成因。改成属性映射后，类型加宽不会再变成运行时炸弹。
/// </para>
/// </summary>
public sealed class ActionCheckpointRow
{
    public string RequestId { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string ProgressBlob { get; set; } = string.Empty;
    public string At { get; set; } = string.Empty;
}

/// <summary>动作终态行。<c>EscrowOutcome</c> 只在托管态有意义，其它终态为 NULL。</summary>
public sealed class ActionRunResultRow
{
    public string RequestId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string Code { get; set; } = string.Empty;
    public string? ExternalId { get; set; }
    public string? ErrorCode { get; set; }
    public string DataJson { get; set; } = "{}";

    /// <summary>0/1 而不是 bool：这一列要被 SQL 直接数，且旧库补列时用的是同一个默认值。</summary>
    public int AuditComplete { get; set; } = 1;

    /// <summary>人结束托管时的结论；空 = 仍待处置（当且仅当 Status 是 escrowed）。</summary>
    public string? EscrowOutcome { get; set; }

    /// <summary>写动作执行前对方的样子，原文 JSON，底座不解析。</summary>
    public string? BeforeImage { get; set; }
}

/// <summary>领取记录。主键即并发唯一约束：同一请求号只可能有一行。</summary>
public sealed class ActionIdempotencyRow
{
    public string RequestId { get; set; } = string.Empty;
    public string? IdempotencyKey { get; set; }
    public string ClaimedAt { get; set; } = string.Empty;
}

/// <summary>动作审计轨迹，只追加。</summary>
public sealed class ActionTraceRow
{
    public long Seq { get; set; }
    public string RequestId { get; set; } = string.Empty;
    public string Stage { get; set; } = string.Empty;
    public string Outcome { get; set; } = string.Empty;
    public string Intent { get; set; } = string.Empty;
    public string Arguments { get; set; } = string.Empty;
    public string? Approver { get; set; }
    public string? Result { get; set; }
    public string? ExternalId { get; set; }

    /// <summary>发起人；来自宿主确认的请求主体。旧历史行没有这一项，为 NULL。</summary>
    public string? Subject { get; set; }

    /// <summary>判定时所依据的动作规格版本（<c>ActionSpec.Version</c>）。旧历史行为 NULL，不回填。</summary>
    public string? SpecVersion { get; set; }

    public string At { get; set; } = string.Empty;

    /// <summary>「哪一次输入」的关联键，写在落库边界；取不到来源端口时为 NULL。</summary>
    public string? ConversationId { get; set; }

    public string? ClientMessageId { get; set; }
}

/// <summary>链级审计的头部：一次流程运行一行，主键是链实例号；流程号只表示「哪种业务」。</summary>
public sealed class ActionFlowRow
{
    public string ChainId { get; set; } = string.Empty;
    public string FlowId { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string? SettlementDecision { get; set; }
    public string At { get; set; } = string.Empty;

    /// <summary>发起这条链的主体；旧行没有来源，为 NULL。</summary>
    public string? Subject { get; set; }

    /// <summary>发起这次运行的会话号；续跑靠它与输入号重建同一组步骤请求号。</summary>
    public string? ConversationId { get; set; }

    /// <summary>发起这次运行的输入号；续跑靠它重建同一组步骤请求号。</summary>
    public string? ClientMessageId { get; set; }
}

/// <summary>链级审计的一步。主键是 (chain_id, step_index)——同一次运行的续跑覆盖同一步，另一运行各自一行。</summary>
public sealed class ActionFlowStepRow
{
    public string ChainId { get; set; } = string.Empty;
    public int StepIndex { get; set; }
    public string ActionKey { get; set; } = string.Empty;
    public string RequestId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string? ExternalId { get; set; }
    public string ArgumentsJson { get; set; } = "{}";
}
