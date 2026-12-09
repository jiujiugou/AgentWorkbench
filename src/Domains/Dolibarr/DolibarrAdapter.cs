namespace AgentWorkbench.Dolibarr;

/// <summary>
/// 执行半边：把已校验的 ActionRequest 翻译成 Dolibarr REST 调用，再把响应翻回 ActionResult。
///
/// 六条来自 2026-12-03 本机 24.0.3 实测、看文档看不出来的约束：
/// 1. 认证头是 <c>DOLAPIKEY</c>；Bearer 与 token 两种写法都 401。
/// 2. <b>采购单行的单价字段叫 subprice，金额是字符串</b>（"100.00000000"）；传数字也收。
/// 3. <b>收货行必须带 fk_entrepot + origin_line_id + element_type=supplier_order</b>，
///    少一个就变成「孤立收货」：单能建、也能校验，但库存不动、订单收货状态不更新。
/// 4. <b>validate 重复调用仍返回 200 成功</b>（不是 304）。所以校验完必须回查一次，
///    Data 里的 status 才是真的；否则审计里那句「变成什么」是对方的回话，不是事实。
/// 5. 业务拒绝用 <b>500 + error.message</b> 表达（如停用产品、空发票），
///    与真正的上游错误同码不同义，只能靠 body 有没有 error.message 区分。
/// 6. 成功数据按白名单提取，不把原始响应整体塞进审计（里面含税号、地址等）。
/// </summary>
public sealed class DolibarrAdapter : IActionExecutor
{
    private static readonly int[] SuccessStatuses = [200, 201, 204];

    private readonly DolibarrOptions _options;
    private readonly Lazy<IDolibarrTransport> _transport;

    /// <summary>调用计数，供「五道不过零外部调用」「未审批零外部调用」做行为断言。</summary>
    public int HttpCallCount { get; private set; }

    public DolibarrAdapter(DolibarrOptions options, IDolibarrTransport? transport = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _transport = new Lazy<IDolibarrTransport>(() => transport ?? new HttpDolibarrTransport(options));
    }

    public async ValueTask<ActionResult> ExecuteAsync(ActionSpec spec, ActionRequest request, CancellationToken ct)
    {
        if (!_options.IsConfigured)
            return Fail(request.RequestId, DolibarrErrorCodes.NotConfigured,
                "Dolibarr 连接配置缺失；fail-closed，未发起任何 HTTP 调用");

        // 只读边界：写能力在目录里可见，但执行显式拒绝且零 HTTP。
        // 绝不回落到内存假实现 —— 比「不能写」更糟的是「以为写了其实写进内存」。
        if (!_options.AllowWrites && DolibarrActionSpecs.IsWrite(spec))
            return Fail(request.RequestId, DolibarrErrorCodes.WritesDisabled,
                "只读边界：写能力未开启，未发起任何 HTTP 调用");

        var args = request.Arguments;

        return spec.ActionKey switch
        {
            DolibarrActionSpecs.SupplierQueryKey => await QuerySupplierAsync(request, ct),

            DolibarrActionSpecs.ProductQueryKey => await QueryProductAsync(request, ct),

            DolibarrActionSpecs.OrderCreateKey => await CreateOrderAsync(request, ct),

            DolibarrActionSpecs.OrderValidateKey => await ValidateOrderAsync(request, ct),

            DolibarrActionSpecs.OrderQueryKey => await QueryOrderAsync(request, ct),

            DolibarrActionSpecs.ReceptionQueryKey => await QueryReceptionAsync(request, ct),

            DolibarrActionSpecs.ReceptionCreateKey => await CreateReceptionAsync(request, ct),

            DolibarrActionSpecs.ReceptionValidateKey => await ValidateReceptionAsync(request, ct),

            _ => Fail(request.RequestId, DolibarrErrorCodes.InvalidPayload, $"unknown capability: {spec.ActionKey}"),
        };
    }

    // ---------- 读 ----------

    private async ValueTask<ActionResult> QuerySupplierAsync(ActionRequest request, CancellationToken ct)
    {
        var id = DolibarrArguments.ReadInt(request.Arguments, "supplier_id", 0);
        var call = await SendAsync(request, "GET", $"/thirdparties/{id}", null, ct);
        if (call.Status != 200)
            return MapFailure(request.RequestId, call);

        var data = JsonSerializer.SerializeToElement(SupplierProjection(call.Body));
        return new ActionResult(request.RequestId, ActionStatuses.Succeeded, DolibarrSuccessCodes.Read,
            Str(call.Body, "code_fournisseur") ?? Str(call.Body, "id"), null, data);
    }

    private async ValueTask<ActionResult> QueryProductAsync(ActionRequest request, CancellationToken ct)
    {
        var id = DolibarrArguments.ReadInt(request.Arguments, "product_id", 0);
        var call = await SendAsync(request, "GET", $"/products/{id}", null, ct);
        if (call.Status != 200)
            return MapFailure(request.RequestId, call);

        // 库存是第二个口子：产品和库存不是一个资源。
        var stock = await SendAsync(request, "GET", $"/products/{id}/stock", null, ct);
        var hasStock = stock.Status == 200;

        var root = call.Body;
        var data = JsonSerializer.SerializeToElement(new
        {
            kind = "product",
            id = Str(root, "id"),
            @ref = Str(root, "ref"),
            label = Str(root, "label"),
            status_sell = Bool(root, "status"),
            status_buy = Bool(root, "status_buy"),
            stock_reel = hasStock ? Str(stock.Body, "stock_reel") : null,
            stock_theoretical = hasStock ? Str(stock.Body, "stock_theorique") : null,
            stock_readable = hasStock,
        });

        return new ActionResult(request.RequestId, ActionStatuses.Succeeded, DolibarrSuccessCodes.Read,
            Str(root, "ref") ?? Str(root, "id"), null, data);
    }

    private async ValueTask<ActionResult> QueryOrderAsync(ActionRequest request, CancellationToken ct)
    {
        var id = DolibarrArguments.ReadInt(request.Arguments, "order_id", 0);
        var call = await SendAsync(request, "GET", $"/supplierorders/{id}", null, ct);
        if (call.Status != 200)
            return MapFailure(request.RequestId, call);

        var data = JsonSerializer.SerializeToElement(OrderProjection(call.Body, verified: true));
        return new ActionResult(request.RequestId, ActionStatuses.Succeeded, DolibarrSuccessCodes.Read,
            Str(call.Body, "ref") ?? Str(call.Body, "id"), null, data);
    }

    /// <summary>
    /// 收货单回查（P04）。按 reception_id 直读对方单据：200 是「查到了」，404 是对方明确说没有，
    /// 传输失败 / 无权限 / 解析不出结论都是「问不出」——交给上层落托管，绝不重放建单。
    /// 与写动作超时查证共用同一个读口：底座只按动作声明的 QueryKey 指过来，不猜字段、不问别的系统。
    /// </summary>
    private async ValueTask<ActionResult> QueryReceptionAsync(ActionRequest request, CancellationToken ct)
    {
        var id = DolibarrArguments.ReadInt(request.Arguments, "reception_id", 0);
        if (id <= 0)
            // 写超时后手里只有 order_id / order_line_id，没有新单号——这是「问不出」，不是
            // 「对方说没有」。必须 Unknown 让上层落托管；判成 Failed 会让人以为没做成再建一张。
            return Unknown(request.RequestId, ActionRejectionCodes.VerificationUnavailable,
                "reception.query 需要 reception_id；写超时后未拿到单号，问不出结论，须托管等人核");

        var call = await SendAsync(request, "GET", $"/receptions/{id}", null, ct);
        if (call.Status != 200)
            return MapFailure(request.RequestId, call);

        var data = JsonSerializer.SerializeToElement(new
        {
            kind = "reception",
            id = Str(call.Body, "id") ?? id.ToString(),
            @ref = Str(call.Body, "ref"),
            status = Str(call.Body, "status") ?? Str(call.Body, "statut"),
            status_basis = "dolibarr-fk_statut-raw",
            fk_elementdet = ReceptionLineRef(call.Body, "fk_elementdet"),
            qty = ReceptionLineRef(call.Body, "qty"),
            verified = true,
        });
        return new ActionResult(request.RequestId, ActionStatuses.Succeeded, DolibarrSuccessCodes.Read,
            Str(call.Body, "ref") ?? id.ToString(), null, data);
    }

    /// <summary>从 reception 的 lines 里取指定字段；空数组时返回 null，不猜值。</summary>
    private static string? ReceptionLineRef(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("lines", out var lines))
            return null;
        if (lines.ValueKind != JsonValueKind.Array || lines.GetArrayLength() == 0)
            return null;
        var first = lines[0];
        return first.ValueKind == JsonValueKind.Object && first.TryGetProperty(name, out var v)
            ? Str(first, name)
            : null;
    }

    // ---------- 写 ----------

    private async ValueTask<ActionResult> CreateOrderAsync(ActionRequest request, CancellationToken ct)
    {
        var args = request.Arguments;
        var lines = new List<object>();
        foreach (var line in args.GetProperty("lines").EnumerateArray())
        {
            lines.Add(new
            {
                fk_product = DolibarrArguments.ReadInt(line, "product_id", 0).ToString(),
                qty = DolibarrArguments.Qty(DolibarrArguments.ReadDecimal(line, "qty", 0m)),
                subprice = DolibarrArguments.Money(DolibarrArguments.ReadDecimal(line, "unit_price", 0m)),
                tva_tx = DolibarrArguments.Qty(DolibarrArguments.ReadDecimal(line, "vat_rate", 0m)),
                product_type = "0",
                label = DolibarrArguments.ReadString(line, "label", ""),
            });
        }

        var body = JsonSerializer.Serialize(new
        {
            socid = DolibarrArguments.ReadInt(args, "supplier_id", 0).ToString(),
            ref_supplier = DolibarrArguments.ReadString(args, "ref_supplier", ""),
            lines,
        });

        var call = await SendAsync(request, "POST", "/supplierorders", body, ct);
        if (!SuccessStatuses.Contains(call.Status))
            return MapFailure(request.RequestId, call);

        var id = ScalarText(call.Body);
        return new ActionResult(request.RequestId, ActionStatuses.Succeeded, DolibarrSuccessCodes.Created,
            id, null, JsonSerializer.SerializeToElement(new
            {
                kind = "supplier_order_draft",
                id,
                status = "0",
                status_basis = "dolibarr-fk_statut-raw",
            }));
    }

    private async ValueTask<ActionResult> ValidateOrderAsync(ActionRequest request, CancellationToken ct)
    {
        var id = DolibarrArguments.ReadInt(request.Arguments, "order_id", 0);
        var wh = DolibarrArguments.ReadInt(request.Arguments, "warehouse_id", 0);

        var posted = await SendAsync(request, "POST", $"/supplierorders/{id}/validate",
            JsonSerializer.Serialize(new { idwarehouse = wh, notrigger = 0 }), ct);
        if (!SuccessStatuses.Contains(posted.Status))
            return MapFailure(request.RequestId, posted);

        // 实测：重复校验仍返回 200。不回查的话，审计里的「变成什么」只是对方的回执。
        var read = await SendAsync(request, "GET", $"/supplierorders/{id}", null, ct);
        if (read.Status != 200)
            return new ActionResult(request.RequestId, ActionStatuses.Succeeded, DolibarrSuccessCodes.Validated,
                id.ToString(), null, JsonSerializer.SerializeToElement(new
                {
                    kind = "supplier_order",
                    id = id.ToString(),
                    status = (string?)null,
                    verified = false,
                    note = "对方已接受校验，但回查失败：状态未知，需再次查证",
                }));

        var data = JsonSerializer.SerializeToElement(OrderProjection(read.Body, verified: true));
        return new ActionResult(request.RequestId, ActionStatuses.Succeeded, DolibarrSuccessCodes.Validated,
            Str(read.Body, "ref") ?? id.ToString(), null, data);
    }

    private async ValueTask<ActionResult> CreateReceptionAsync(ActionRequest request, CancellationToken ct)
    {
        var args = request.Arguments;
        var orderId = DolibarrArguments.ReadInt(args, "order_id", 0);
        var lineId = DolibarrArguments.ReadInt(args, "order_line_id", 0);
        var warehouseId = DolibarrArguments.ReadInt(args, "warehouse_id", 0);
        var qty = DolibarrArguments.ReadDecimal(args, "qty", 0m);

        // 先读采购单：确认这一行确实属于这张单，并取出产品与供应商。
        // 少这一步就变成「拿别人的行号建收货」——对方不会拦，因为它只按行号写库。
        var order = await SendAsync(request, "GET", $"/supplierorders/{orderId}", null, ct);
        if (order.Status != 200)
            return MapFailure(request.RequestId, order);

        var socid = Str(order.Body, "socid");
        var line = FindLine(order.Body, lineId);
        if (line is null)
            return Fail(request.RequestId, DolibarrErrorCodes.InvalidPayload,
                $"行 {lineId} 不属于采购单 {orderId}；拒绝建收货（对方不会替我们检查这一条）");

        var productId = Str(line.Value, "fk_product") ?? Str(line.Value, "product_id");
        if (string.IsNullOrWhiteSpace(productId))
            return Fail(request.RequestId, DolibarrErrorCodes.InvalidPayload,
                $"行 {lineId} 没有产品编号，无法建收货");

        var body = JsonSerializer.Serialize(new
        {
            socid = socid ?? DolibarrArguments.ReadInt(args, "supplier_id", 0).ToString(),
            origin_id = orderId.ToString(),
            origin_type = "supplier_order",
            lines = new[]
            {
                new
                {
                    fk_product = productId,
                    fk_entrepot = warehouseId.ToString(),
                    origin_line_id = lineId.ToString(),
                    element_type = "supplier_order",
                    qty = DolibarrArguments.Qty(qty),
                    status = "0",
                },
            },
        });

        var created = await SendAsync(request, "POST", "/receptions", body, ct);
        if (!SuccessStatuses.Contains(created.Status))
            return MapFailure(request.RequestId, created);

        var id = ScalarText(created.Body);
        return new ActionResult(request.RequestId, ActionStatuses.Succeeded, DolibarrSuccessCodes.Created,
            id, null, JsonSerializer.SerializeToElement(new
            {
                kind = "reception_draft",
                id,
                order_id = orderId.ToString(),
                order_line_id = lineId.ToString(),
                product_id = productId,
                qty = DolibarrArguments.Qty(qty),
                status = "0",
                status_basis = "dolibarr-fk_statut-raw",
            }));
    }

    private async ValueTask<ActionResult> ValidateReceptionAsync(ActionRequest request, CancellationToken ct)
    {
        var id = DolibarrArguments.ReadInt(request.Arguments, "reception_id", 0);

        var posted = await SendAsync(request, "POST", $"/receptions/{id}/validate",
            JsonSerializer.Serialize(new { notrigger = 0 }), ct);
        if (!SuccessStatuses.Contains(posted.Status))
            return MapFailure(request.RequestId, posted);

        var read = await SendAsync(request, "GET", $"/receptions/{id}", null, ct);
        var data = read.Status == 200
            ? JsonSerializer.SerializeToElement(new
            {
                kind = "reception",
                id = Str(read.Body, "id"),
                @ref = Str(read.Body, "ref"),
                status = Str(read.Body, "status") ?? Str(read.Body, "statut"),
                status_basis = "dolibarr-fk_statut-raw",
                verified = true,
            })
            : JsonSerializer.SerializeToElement(new
            {
                kind = "reception",
                id = id.ToString(),
                status = (string?)null,
                verified = false,
            });

        return new ActionResult(request.RequestId, ActionStatuses.Succeeded, DolibarrSuccessCodes.Validated,
            Str(read.Body, "ref") ?? id.ToString(), null, data);
    }

    // ---------- 通用 ----------

    private async ValueTask<DolibarrCall> SendAsync(
        ActionRequest request, string method, string path, string? jsonBody, CancellationToken ct)
    {
        HttpCallCount++;
        var response = await _transport.Value.SendAsync(method, path, jsonBody, ct);
        return new DolibarrCall(response, ParseBody(response));
    }

    private static ActionResult MapFailure(string requestId, DolibarrCall call)
    {
        // 超时是「不知道成没成」，不是「失败」。必须报 Unknown，
        // 否则 ActionRunService 的查证分支（只在 Unknown/Timeout 上进入）永远不触发，
        // 真超时就变成「直接判失败、不查证、不拿外部单号」——2026-11-27 Gitea 真跑抓到的同型断链。
        if (call.Raw.TransportError == "timeout")
            return Unknown(requestId, DolibarrErrorCodes.Timeout,
                "上游超时，结果未知；须查证，不得重放写动作");

        var (apiMessage, businessDetail) = ErrorParts(call.Body);

        // 500 在 Dolibarr 里是好几种东西，按结构优先、文案兜底地分：
        //   有 error["0"]        → 业务层拒绝，原因在里面（「登陆 xxx 已经存在。」「密码必须至少 12 字符」）
        //   message 含 field missing → API 层字段校验（"login field missing"）
        //   其余                  → 业务层拒绝，原话就在 message（"Error when validating Order: ..."）
        // 2026-12-09 探测实测：走 Users::create 时 message 永远是通用的
        // "Internal Server Error: Error creating"，真原因在 error["0"]；
        // 只读 message 会把审计的「依据什么」写成同一句废话。
        // 唯一允许的文案匹配是 "field missing"：那是 Dolibarr API 源码里的硬编码常量，
        // 不走 i18n（中文站上它照样是英文），稳定性等同协议常量。业务文案则走 i18n，绝不能匹配。
        var (code, reason) = call.Status switch
        {
            401 => (DolibarrErrorCodes.NotAuthenticated, "API 密钥缺失或无效"),
            403 => (DolibarrErrorCodes.ScopeDenied, "当前密钥不具备该操作所需权限"),
            404 => (DolibarrErrorCodes.NotFound, "资源不存在"),
            400 => (DolibarrErrorCodes.InvalidPayload, apiMessage ?? "请求字段不合法"),
            429 => (DolibarrErrorCodes.RateLimited, "上游限流"),
            500 when businessDetail is not null => (DolibarrErrorCodes.UpstreamRejected, businessDetail),
            500 when apiMessage?.Contains("field missing", StringComparison.OrdinalIgnoreCase) == true
                => (DolibarrErrorCodes.InvalidPayload, apiMessage),
            500 when apiMessage is not null => (DolibarrErrorCodes.UpstreamRejected, apiMessage),
            >= 500 => (DolibarrErrorCodes.UpstreamError, "上游服务错误"),
            0 => (DolibarrErrorCodes.UpstreamError, "传输失败"),
            _ => (DolibarrErrorCodes.UpstreamError, "未预期的上游响应"),
        };

        return Fail(requestId, code, reason, call.Status);
    }

    private static ActionResult Fail(string id, string code, string reason, int httpStatus = 0)
        => new(id, ActionStatuses.Failed, code, null, code,
            JsonSerializer.SerializeToElement(new { reason, http_status = httpStatus }));

    /// <summary>不知道成没成——上层据此只查证、不重放。与 Fail 的区别只有 Status。</summary>
    private static ActionResult Unknown(string id, string code, string reason)
        => new(id, ActionStatuses.Unknown, code, null, code,
            JsonSerializer.SerializeToElement(new { reason }));

    private static object SupplierProjection(JsonElement root) => new
    {
        kind = "supplier",
        id = Str(root, "id"),
        name = Str(root, "name"),
        supplier_code = Str(root, "code_fournisseur"),
        status = Str(root, "status") ?? Str(root, "statut"),
        status_basis = "dolibarr-fk_statut-raw",
        country_code = Str(root, "country_code"),
    };

    /// <summary>
    /// 采购单投影。lines 里的 id 是后续建收货单必须传的 order_line_id ——
    /// 这是整条链唯一的参数交接点，模型不知道行号就没法收货。
    /// status 原样透传，不翻译成我们自己的状态词：翻译就等于我们在复制对方的状态机。
    /// </summary>
    private static object OrderProjection(JsonElement root, bool verified)
    {
        var lines = new List<object>();
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("lines", out var arr)
            && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var l in arr.EnumerateArray())
            {
                lines.Add(new
                {
                    id = Str(l, "id"),
                    product_id = Str(l, "fk_product") ?? Str(l, "product_id"),
                    qty = Str(l, "qty"),
                    unit_price = Str(l, "subprice"),
                    total_ht = Str(l, "total_ht"),
                    label = Str(l, "label") ?? Str(l, "description"),
                });
            }
        }

        return new
        {
            kind = "supplier_order",
            id = Str(root, "id"),
            @ref = Str(root, "ref"),
            ref_supplier = Str(root, "ref_supplier"),
            supplier_id = Str(root, "socid"),
            status = Str(root, "status") ?? Str(root, "statut"),
            status_basis = "dolibarr-fk_statut-raw",
            billed = Str(root, "billed"),
            verified,
            total_ht = Str(root, "total_ht"),
            total_ttc = Str(root, "total_ttc"),
            lines,
        };
    }

    private static JsonElement? FindLine(JsonElement order, int lineId)
    {
        if (order.ValueKind != JsonValueKind.Object || !order.TryGetProperty("lines", out var arr)
            || arr.ValueKind != JsonValueKind.Array)
            return null;

        foreach (var l in arr.EnumerateArray())
        {
            if (Str(l, "id") == lineId.ToString())
                return l.Clone();
        }
        return null;
    }

    /// <summary>
    /// 从 Dolibarr 的错误报文里取两样东西，靠<b>结构</b>区分，不靠文案。
    /// </summary>
    /// <returns>
    /// <c>apiMessage</c>：<c>error.message</c>，API 层校验失败时是真话（"login field missing"），
    /// 业务层拒绝时是通用的 "Internal Server Error: Error creating"。
    /// <c>businessDetail</c>：<c>error["0"]</c>，只有业务层拒绝才出现，是真正的原因。
    /// </returns>
    /// <remarks>
    /// 数字键 <c>"0"</c> 不是笔误：Dolibarr 把 PHP 的 <c>$error</c> 数组直接 json_encode 出来，
    /// 于是业务代码 push 进去的消息落在下标 0 上。这条是 2026-12-09 实测撞出来的，
    /// 官方文档没写，只看 error.message 的人会以为所有业务拒绝都是同一句话。
    /// </remarks>
    private static (string? ApiMessage, string? BusinessDetail) ErrorParts(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) return (null, null);
        if (!body.TryGetProperty("error", out var err) || err.ValueKind != JsonValueKind.Object)
            return (null, null);

        // 报错文本可能很长（含堆栈），审计只留前 200 字。
        var api = Clip(Str(err, "message"));
        var detail = Clip(Str(err, "0"));
        return (api, detail);

        static string? Clip(string? s)
            => string.IsNullOrWhiteSpace(s) ? null : (s.Length > 200 ? s[..200] : s);
    }

    private static JsonElement ParseBody(DolibarrResponse response)
    {
        if (response.StatusCode == 204 || string.IsNullOrWhiteSpace(response.Body))
            return JsonSerializer.SerializeToElement(new { });
        try
        {
            using var doc = JsonDocument.Parse(response.Body);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            // 建单成功时 body 就是一个裸数字（`1`），能解析但类型不是对象；这里统一成对象。
            return JsonSerializer.SerializeToElement(new { });
        }
    }

    /// <summary>POST 成功时 Dolibarr 返回裸 id（数字或字符串），两种都读。</summary>
    private static string ScalarText(JsonElement root)
        => root.ValueKind switch
        {
            JsonValueKind.Number => root.GetRawText(),
            JsonValueKind.String => root.GetString() ?? "",
            _ => "",
        };

    private static string? Str(JsonElement root, string name)
        => root.ValueKind == JsonValueKind.Object
           && root.TryGetProperty(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.String => v.GetString(),
                JsonValueKind.Number => v.GetRawText(),
                JsonValueKind.True => "1",
                JsonValueKind.False => "0",
                _ => null,
            }
            : null;

    private static bool? Bool(JsonElement root, string name)
        => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.String => v.GetString() is "1" or "true",
                JsonValueKind.Number => v.GetRawText() is "1",
                _ => (bool?)null,
            }
            : null;

    /// <summary>一次调用的结果：原始响应（含传输错误）+ 解析后的 body。两者都要，因为超时只看得到前者。</summary>
    private readonly record struct DolibarrCall(DolibarrResponse Raw, JsonElement Body)
    {
        public int Status => Raw.StatusCode;
    }
}
