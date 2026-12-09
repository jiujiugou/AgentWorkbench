namespace AgentWorkbench.OdooHr;

/// <summary>
/// 执行半边：把已校验的 ActionRequest 翻译成 Odoo <c>execute_kw</c>，再把结果翻回 ActionResult。
///
/// 五条来自 2026-12-09 云端 Odoo 18 实测、看文档看不出来的约束：
/// 1. <b>协议错误常以 HTTP 200 返回</b>，结论在 body 的 <c>error.data.name</c>。
///    只看状态码判成败，在 Odoo 上会静默把拒绝当成功。
/// 2. 父子成环抛的是 <c>UserError: Recursion Detected.</c>，来自 <c>_parent_store</c>
///    的环检测，轮不到源码里那条 <c>@api.constrains</c> 的 ValidationError——
///    照源码推会推错，这条只有真跑才知道。
/// 3. 改 <c>manager_id</c> 会<b>级联改下属员工的 <c>parent_id</c></b>：一次 write 产生多个副作用。
///    所以写之前必须读前像，而且前像要含受影响的字段，不能只记「我改了 active」。
/// 4. 逆动作是 <c>active=false</c>（归档），不是 <c>unlink</c>。删除会连带处理子部门与员工归属，
///    那个后果不该由一次动作触发。
/// 5. create 只返回新 id，不返回记录。**写完必须 read 回读**，
///    否则审计里「对方变成什么」是我们的想象，不是对方的事实。
/// </summary>
public sealed class OdooHrAdapter : IActionExecutor
{
    private static readonly string[] DepartmentFields =
        ["name", "complete_name", "parent_id", "manager_id", "active", "company_id"];

    private readonly OdooHrOptions _options;
    private readonly Lazy<IOdooHrTransport> _transport;

    /// <summary>调用计数，供「五道不过零外部调用」「未审批零外部调用」做行为断言。</summary>
    public int CallCount { get; private set; }

    public OdooHrAdapter(OdooHrOptions options, IOdooHrTransport? transport = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _transport = new Lazy<IOdooHrTransport>(() => transport ?? new HttpOdooHrTransport(options));
    }

    private IOdooHrTransport Transport => _transport.Value;

    public async ValueTask<ActionResult> ExecuteAsync(ActionSpec spec, ActionRequest request, CancellationToken ct)
    {
        if (!_options.IsConfigured)
            return Fail(request.RequestId, OdooHrErrorCodes.NotConfigured,
                "Odoo 连接配置缺失；fail-closed，未发起任何 HTTP 调用");

        // 只读边界：写能力在目录里可见，但执行显式拒绝且零 HTTP。
        if (!_options.AllowWrites && OdooHrActionSpecs.IsWrite(spec))
            return Fail(request.RequestId, OdooHrErrorCodes.WritesDisabled,
                "只读边界：写能力未开启，未发起任何 HTTP 调用");

        return spec.ActionKey switch
        {
            OdooHrActionSpecs.DepartmentCreateKey => await CreateDepartmentAsync(request, ct),
            OdooHrActionSpecs.DepartmentArchiveKey => await ArchiveDepartmentAsync(request, ct),
            OdooHrActionSpecs.DepartmentQueryKey => await QueryDepartmentAsync(request, ct),
            _ => Fail(request.RequestId, OdooHrErrorCodes.InvalidPayload, $"unknown capability: {spec.ActionKey}"),
        };
    }

    // ---------- 写：新建 ----------

    private async ValueTask<ActionResult> CreateDepartmentAsync(ActionRequest request, CancellationToken ct)
    {
        var args = request.Arguments;
        var values = new Dictionary<string, object?>
        {
            ["name"] = OdooHrArguments.TryReadString(args, "name", out var name) ? name : "",
        };

        var parentId = OdooHrArguments.ReadInt(args, "parent_id", 0);
        if (parentId > 0) values["parent_id"] = parentId;

        var managerId = OdooHrArguments.ReadInt(args, "manager_id", 0);
        if (managerId > 0) values["manager_id"] = managerId;

        var created = await Transport.ExecuteKwAsync(
            "hr.department", "create", [values], null, ct).ConfigureAwait(false);

        if (MapFailure(request, created) is { } failure) return failure;

        if (ResultValue(created) is not { ValueKind: JsonValueKind.Number } idNode
            || !idNode.TryGetInt32(out var newId))
        {
            return Fail(request.RequestId, OdooHrErrorCodes.UpstreamError,
                "create 成功但没返回 id —— 不知道新对象是哪一条，不能继续", created.StatusCode);
        }

        // 写完回读：create 只给 id，不给记录。审计要写「对方变成什么」，那必须是读出来的。
        var read = await Transport.ExecuteKwAsync(
            "hr.department", "read", [new[] { newId }, DepartmentFields], null, ct).ConfigureAwait(false);

        if (MapFailure(request, read) is { } readFailure) return readFailure;

        var record = FirstRecord(read);
        if (record is null)
        {
            // 刚建成就读不到：可能是权限把 read 挡住了，也可能被并发归档。
            // 这两种都不是「没建成」，所以不能判失败——报未知，交给查证。
            return Unknown(request.RequestId, OdooHrErrorCodes.UpstreamError,
                $"已建成 id={newId}，但回读不到；结果未知，须查证");
        }

        return Succeed(request.RequestId, OdooHrSuccessCodes.Created, newId.ToString(),
            DepartmentProjection(record.Value) with { created = true });
    }

    // ---------- 写：归档 ----------

    private async ValueTask<ActionResult> ArchiveDepartmentAsync(ActionRequest request, CancellationToken ct)
    {
        var id = OdooHrArguments.ReadInt(request.Arguments, "department_id", 0);

        // 前像：不是因为「可能失败要回滚」，是因为审计要能回答「改之前是什么」。
        // 这条在 Odoo 上尤其重要：改 manager_id 会连带改一批人的 parent_id，
        // 只记「我改了 active」会漏掉那些受影响的字段。
        var before = await Transport.ExecuteKwAsync(
            "hr.department", "read", [new[] { id }, DepartmentFields], null, ct).ConfigureAwait(false);

        if (MapFailure(request, before) is { } beforeFailure) return beforeFailure;

        var beforeRecord = FirstRecord(before);
        if (beforeRecord is null)
            return Fail(request.RequestId, OdooHrErrorCodes.NotFound,
                $"部门 {id} 不存在或不可读", before.StatusCode);

        var wasActive = beforeRecord.Value.TryGetProperty("active", out var activeNode)
                        && activeNode.ValueKind == JsonValueKind.True;

        if (!wasActive)
        {
            // 已经归档：幂等返回成功，并把「前像本来就是 false」写进 Data。
            // 这里不能判失败——目的已经达成；也不能假装刚改过——那会让审计说谎。
            return Succeed(request.RequestId, OdooHrSuccessCodes.Archived, id.ToString(),
                DepartmentProjection(beforeRecord.Value) with { already_archived = true });
        }

        var written = await Transport.ExecuteKwAsync(
            "hr.department", "write", [new[] { id }, new Dictionary<string, object?> { ["active"] = false }],
            null, ct).ConfigureAwait(false);

        if (MapFailure(request, written) is { } writeFailure) return writeFailure;

        // 回读确认：Odoo 的 write 返回 true 只代表「ORM 没抛」，不代表状态真的变了。
        // 这里必须读<b>完整字段</b>而不是只读 active：审计里「对方变成什么」要能独立核对，
        // 只拿一个 active 的话，name / complete_name / parent_id 就全丢了（实测踩过）。
        var after = await Transport.ExecuteKwAsync(
            "hr.department", "read", [new[] { id }, DepartmentFields], null, ct).ConfigureAwait(false);

        if (MapFailure(request, after) is { } afterFailure) return afterFailure;

        var afterRecord = FirstRecord(after);
        var isArchived = afterRecord is not null
                         && afterRecord.Value.TryGetProperty("active", out var afterActive)
                         && afterActive.ValueKind == JsonValueKind.False;

        if (!isArchived)
            return Unknown(request.RequestId, OdooHrErrorCodes.UpstreamError,
                $"写归档返回成功，但回读仍是启用状态（id={id}）；结果未知，须查证");

        return Succeed(request.RequestId, OdooHrSuccessCodes.Archived, id.ToString(),
            DepartmentProjection(afterRecord!.Value) with { archived_from_active = true });
    }

    // ---------- 读 ----------

    private async ValueTask<ActionResult> QueryDepartmentAsync(ActionRequest request, CancellationToken ct)
    {
        var args = request.Arguments;
        var id = OdooHrArguments.ReadInt(args, "department_id", 0);

        OdooResponse response;
        if (id > 0)
        {
            response = await Transport.ExecuteKwAsync(
                "hr.department", "read", [new[] { id }, DepartmentFields], null, ct).ConfigureAwait(false);
        }
        else if (OdooHrArguments.TryReadString(args, "complete_name", out var completeName))
        {
            // search_read 的 args 形状是 [[domain], fields] —— 嵌套两层，摊平会变成语法错。
            response = await Transport.ExecuteKwAsync(
                "hr.department", "search_read",
                [new object?[] { new object?[] { "complete_name", "=", completeName } }, DepartmentFields],
                null, ct).ConfigureAwait(false);
        }
        else
        {
            return Fail(request.RequestId, OdooHrErrorCodes.InvalidPayload,
                "either department_id or complete_name is required");
        }

        if (MapFailure(request, response) is { } failure) return failure;

        var record = FirstRecord(response);
        if (record is null)
            return Fail(request.RequestId, OdooHrErrorCodes.NotFound, "部门不存在", response.StatusCode);

        return Succeed(request.RequestId, OdooHrSuccessCodes.Read,
            OdooHrArguments.ReadInt(record.Value, "id", id).ToString(),
            DepartmentProjection(record.Value));
    }

    // ---------- 报文解析 ----------

    /// <summary>
    /// Odoo 的 <c>read</c> 与 <c>search_read</c> 都返回「记录数组」，空数组表示不存在。
    /// 返回 null 就是「查不到」——不是异常，是对方明确说没有。
    /// </summary>
    private static JsonElement? FirstRecord(OdooResponse response)
    {
        var value = ResultValue(response);
        if (value is not { ValueKind: JsonValueKind.Array } array) return null;
        foreach (var item in array.EnumerateArray())
            return item;
        return null;
    }

    private static JsonElement? ResultValue(OdooResponse response)
    {
        if (response.IsTransportFailure || string.IsNullOrWhiteSpace(response.Body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(response.Body);
            if (doc.RootElement.TryGetProperty("error", out _)) return null;
            if (!doc.RootElement.TryGetProperty("result", out var result)) return null;
            return result.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record DepartmentData(
        string kind,
        int id,
        string? name,
        string? complete_name,
        int? parent_id,
        int? manager_id,
        bool active,
        bool created = false,
        bool already_archived = false,
        bool archived_from_active = false);

    /// <summary>
    /// 字段白名单投影：不把原始响应整体塞进审计（里面有 company_id、create_uid 之类）。
    /// 同时把 many2one 的 <c>[id, display_name]</c> 摊成 id + 名字——那只数组直接进 JSON 会在
    /// 前端变成一个没有标签的二元组。
    /// </summary>
    private static DepartmentData DepartmentProjection(JsonElement record)
    {
        var parent = Many2One(record, "parent_id");
        var manager = Many2One(record, "manager_id");
        return new DepartmentData(
            kind: "hr.department",
            id: OdooHrArguments.ReadInt(record, "id", 0),
            name: Str(record, "name"),
            complete_name: Str(record, "complete_name"),
            parent_id: parent,
            manager_id: manager,
            active: record.TryGetProperty("active", out var a) && a.ValueKind == JsonValueKind.True);
    }

    private static int? Many2One(JsonElement record, string field)
    {
        if (!record.TryGetProperty(field, out var node)) return null;
        if (node.ValueKind == JsonValueKind.Number && node.TryGetInt32(out var direct)) return direct;
        if (node.ValueKind == JsonValueKind.Array && node.GetArrayLength() >= 1)
        {
            var first = node[0];
            if (first.ValueKind == JsonValueKind.Number && first.TryGetInt32(out var id)) return id;
        }
        return null;
    }

    private static string? Str(JsonElement record, string name)
        => record.TryGetProperty(name, out var node) && node.ValueKind == JsonValueKind.String
            ? node.GetString()
            : null;

    // ---------- 失败分类 ----------

    /// <summary>
    /// 把 Odoo 的失败翻成底座语义。返回 null 表示「没有失败」。
    /// </summary>
    private ActionResult? MapFailure(ActionRequest request, OdooResponse response)
    {
        CallCount++;

        if (response.TransportError == "timeout")
            return Unknown(request.RequestId, OdooHrErrorCodes.Timeout,
                "上游超时，结果未知；须查证，不得重放写动作");

        if (response.TransportError == "auth")
            return Fail(request.RequestId, OdooHrErrorCodes.NotAuthenticated,
                "Odoo 认证失败：用户名/密码或数据库名不对，未发生任何数据变更", response.StatusCode);

        if (response.TransportError is not null)
            return Fail(request.RequestId, OdooHrErrorCodes.UpstreamError,
                "传输失败，未拿到上游响应", response.StatusCode);

        if (response.StatusCode is 429)
            return Fail(request.RequestId, OdooHrErrorCodes.RateLimited, "上游限流", 429);

        if (string.IsNullOrWhiteSpace(response.Body)) return null;

        JsonDocument doc;
        try { doc = JsonDocument.Parse(response.Body); }
        catch (JsonException)
        {
            return Fail(request.RequestId, OdooHrErrorCodes.UpstreamError,
                "响应不是 JSON", response.StatusCode);
        }

        using (doc)
        {
            var root = doc.RootElement;

            if (root.TryGetProperty("error", out var error))
            {
                var (name, message) = ErrorParts(error);
                var code = ClassifyByName(name);
                var reason = string.IsNullOrWhiteSpace(message)
                    ? name ?? "上游拒绝"
                    : $"{name} · {message}";
                return Fail(request.RequestId, code, Clip(reason), response.StatusCode);
            }

            if (!root.TryGetProperty("result", out _))
                return Fail(request.RequestId, OdooHrErrorCodes.UpstreamError,
                    "响应里既没有 result 也没有 error", response.StatusCode);

            return null;
        }
    }

    /// <summary>
    /// Odoo 的异常类型是带命名空间的类名：<c>odoo.exceptions.AccessError</c>。
    /// 分类只看类名最后一个点之后那段，不看 message——message 走 i18n，换语言就变。
    /// </summary>
    private static string ClassifyByName(string? errorName)
    {
        var leaf = errorName?.Split('.').LastOrDefault() ?? "";
        return leaf switch
        {
            "AccessError" => OdooHrErrorCodes.ScopeDenied,
            "ValidationError" => OdooHrErrorCodes.InvalidPayload,
            "UserError" => OdooHrErrorCodes.UpstreamRejected,
            "MissingError" => OdooHrErrorCodes.NotFound,
            "AccessDenied" => OdooHrErrorCodes.ScopeDenied,
            "RedirectWarning" => OdooHrErrorCodes.UpstreamRejected,
            _ => OdooHrErrorCodes.UpstreamError,
        };
    }

    private static (string? Name, string? Message) ErrorParts(JsonElement error)
    {
        if (error.ValueKind != JsonValueKind.Object) return (null, null);
        if (!error.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            return (Str(error, "message"), null);

        return (Str(data, "name"), Str(data, "message"));
    }

    private static string Clip(string s) => s.Length > 300 ? s[..300] : s;

    // ---------- 结果构造 ----------

    private static ActionResult Succeed(string id, string code, string? externalId, object data)
        => new(id, ActionStatuses.Succeeded, code, externalId, null,
            JsonSerializer.SerializeToElement(data));

    private static ActionResult Fail(string id, string code, string reason, int httpStatus = 0)
        => new(id, ActionStatuses.Failed, code, null, code,
            JsonSerializer.SerializeToElement(new { reason, http_status = httpStatus }));

    /// <summary>不知道成没成——上层据此只查证、不重放。与 Fail 的区别只有 Status。</summary>
    private static ActionResult Unknown(string id, string code, string reason)
        => new(id, ActionStatuses.Unknown, code, null, code,
            JsonSerializer.SerializeToElement(new { reason, http_status = 0 }));
}
