namespace AgentWorkbench.ApplicationTests.ActionGateway;

using System.Text.Json;
using AgentWorkbench.Erp;
using AgentWorkbench.Ports;
using AgentWorkbench.Tools.Mcp;
using Xunit;

/// <summary>
/// 四条 MCP 绑定的离网判据：只验「动作 → 工具调用」的翻译，不碰真站点。
/// 每条负控都能指出「改哪里会红」：把绑定里的固定字段放开、或让业务参数穿透到顶层，立即失败。
/// </summary>
public sealed class ErpMcpBindingTests
{
    private const string CreatedDoc = """{"data":{"name":"PO-MCP-00001","docstatus":0,"remarks":"123.45"}}""";
    private const string UpdatedDoc = """{"data":{"name":"PUR-ORD-2026-00001","docstatus":2}}""";

    [Fact]
    public void All_ExposesFourObjectsCoveredBySixteenBindings()
    {
        var executor = Executor();

        // 4 个对象各 4 个动作：查询 / 建 / 提交 / 取消（PO 用旧四键，其余带对象前缀）。
        Assert.Equal(16, executor.BoundActionKeys.Count);
        Assert.Contains(ErpActionSpecs.QueryKey, executor.BoundActionKeys);
        Assert.Contains(ErpActionSpecs.DraftKey, executor.BoundActionKeys);
        Assert.Contains(ErpActionSpecs.SubmitKey, executor.BoundActionKeys);
        Assert.Contains(ErpActionSpecs.CancelKey, executor.BoundActionKeys);
        Assert.Contains(ErpActionSpecs.ReceiptCreateKey, executor.BoundActionKeys);
        Assert.Contains(ErpActionSpecs.ReceiptSubmitKey, executor.BoundActionKeys);
        Assert.Contains(ErpActionSpecs.InvoiceCreateKey, executor.BoundActionKeys);
        Assert.Contains(ErpActionSpecs.InvoiceSubmitKey, executor.BoundActionKeys);
        Assert.Contains(ErpActionSpecs.PaymentCreateKey, executor.BoundActionKeys);
        Assert.Contains(ErpActionSpecs.PaymentSubmitKey, executor.BoundActionKeys);
        Assert.Contains(ErpActionSpecs.ReceiptQueryKey, executor.BoundActionKeys);
        Assert.Contains(ErpActionSpecs.InvoiceQueryKey, executor.BoundActionKeys);
        Assert.Contains(ErpActionSpecs.PaymentQueryKey, executor.BoundActionKeys);
        Assert.Contains(ErpActionSpecs.ReceiptCancelKey, executor.BoundActionKeys);
        Assert.Contains(ErpActionSpecs.InvoiceCancelKey, executor.BoundActionKeys);
        Assert.Contains(ErpActionSpecs.PaymentCancelKey, executor.BoundActionKeys);
    }

    [Fact]
    public async Task Invoice_创建走CreateDoc_且应付科目由绑定写死()
    {
        var invoker = new StubInvoker(ErpMcpBindings.DefaultDraftTool, CreatedDoc);
        var executor = new McpActionExecutor(invoker, ErpMcpBindings.All());

        var result = await executor.ExecuteAsync(
            ErpActionSpecs.InvoiceCreate,
            Request(ErpActionSpecs.InvoiceCreateKey, """
                {"document_id":"PI-intent-1","supplier":"AW Test Supplier",
                 "items":[{"item_code":"AW-PART-001","qty":10,"rate":5,
                           "purchase_order":"PUR-ORD-2026-00006","po_detail":"eidirc1e90"}]}
                """),
            CancellationToken.None);

        Assert.True(result.Status == ActionStatuses.Succeeded, $"status={result.Status} code={result.Code}");
        var call = Assert.Single(invoker.Calls);
        Assert.Equal("Purchase Invoice", ReadString(call.Arguments, "doctype"));
        var data = ReadData(call.Arguments);
        Assert.Equal(ErpMcpBindings.DefaultPayableAccount, data.GetProperty("credit_to").GetString());
        var row = data.GetProperty("items").EnumerateArray().Single();
        Assert.Equal("eidirc1e90", row.GetProperty("po_detail").GetString());
    }

    [Fact]
    public async Task Invoice_请求自带的应付科目被丢弃_写入仍是绑定值()
    {
        // 未声明的顶层参数在翻译阶段就被丢在门外，不会走到字段闸 —— 所以这里的正确期望不是「拒」，
        // 而是「请求说什么都没用，落盘的仍是绑定值」。
        // 负控点：把 credit_to 加进 DataFields → 本条红（请求的应付科目会被放行，
        // 等于调用方能选把负债记到哪个科目上）。
        var invoker = new StubInvoker(ErpMcpBindings.DefaultDraftTool, CreatedDoc);
        var executor = new McpActionExecutor(invoker, ErpMcpBindings.All());

        var result = await executor.ExecuteAsync(
            ErpActionSpecs.InvoiceCreate,
            Request(ErpActionSpecs.InvoiceCreateKey, """
                {"document_id":"PI-intent-2","supplier":"AW Test Supplier","credit_to":"Debtors - 1",
                 "items":[{"item_code":"AW-PART-001","qty":1,"po_detail":"eidirc1e90"}]}
                """),
            CancellationToken.None);

        Assert.True(result.Status == ActionStatuses.Succeeded, $"status={result.Status} code={result.Code}");
        var call = Assert.Single(invoker.Calls);
        Assert.Equal(ErpMcpBindings.DefaultPayableAccount,
            ReadData(call.Arguments).GetProperty("credit_to").GetString());
    }

    [Fact]
    public async Task Invoice_行内塞金额被拒()
    {
        // 行级白名单没有 amount：金额由对方按 qty×rate 算，不许我们自己报一个数。
        var invoker = new StubInvoker(ErpMcpBindings.DefaultDraftTool, CreatedDoc);
        var executor = new McpActionExecutor(invoker, ErpMcpBindings.All());

        var result = await executor.ExecuteAsync(
            ErpActionSpecs.InvoiceCreate,
            Request(ErpActionSpecs.InvoiceCreateKey, """
                {"document_id":"PI-intent-3","supplier":"AW Test Supplier",
                 "items":[{"item_code":"AW-PART-001","qty":1,"po_detail":"eidirc1e90","amount":999999}]}
                """),
            CancellationToken.None);

        Assert.Equal(ActionStatuses.Rejected, result.Status);
        Assert.Equal(McpActionCodes.FieldDenied, result.Code);
        Assert.Empty(invoker.Calls);
    }

    [Fact]
    public async Task Payment_创建只写references_四个账户字段由绑定写死()
    {
        var invoker = new StubInvoker(ErpMcpBindings.DefaultDraftTool, CreatedDoc);
        var executor = new McpActionExecutor(invoker, ErpMcpBindings.All());

        var result = await executor.ExecuteAsync(
            ErpActionSpecs.PaymentCreate,
            Request(ErpActionSpecs.PaymentCreateKey, """
                {"document_id":"PE-intent-1","party":"AW Test Supplier","paid_amount":50,"received_amount":50,
                 "references":[{"reference_doctype":"Purchase Invoice",
                                "reference_name":"ACC-PINV-2026-00003","allocated_amount":50}]}
                """),
            CancellationToken.None);

        Assert.True(result.Status == ActionStatuses.Succeeded, $"status={result.Status} code={result.Code}");
        var call = Assert.Single(invoker.Calls);
        Assert.Equal("Payment Entry", ReadString(call.Arguments, "doctype"));
        var data = ReadData(call.Arguments);
        Assert.Equal("Pay", data.GetProperty("payment_type").GetString());
        Assert.Equal("Supplier", data.GetProperty("party_type").GetString());
        Assert.Equal(ErpMcpBindings.DefaultPaidFromAccount, data.GetProperty("paid_from").GetString());
        Assert.Equal(ErpMcpBindings.DefaultPayableAccount, data.GetProperty("paid_to").GetString());
        Assert.Equal(50, data.GetProperty("paid_amount").GetDouble());
        var row = data.GetProperty("references").EnumerateArray().Single();
        Assert.Equal("ACC-PINV-2026-00003", row.GetProperty("reference_name").GetString());
        // 付款单没有 items —— 钱是按发票核销的，不是按物料付的。
        Assert.False(data.TryGetProperty("items", out _));
    }

    [Fact]
    public async Task Payment_请求自带的出账账户被丢弃_写入仍是绑定值()
    {
        // 同 Invoice 那条：未声明的顶层参数在翻译阶段被丢掉，落盘的是绑定值。
        // 负控点：把 paid_from 加进 DataFields 或 WritableFields → 本条红
        //（一次付款就能从任意账户划走钱）。
        var invoker = new StubInvoker(ErpMcpBindings.DefaultDraftTool, CreatedDoc);
        var executor = new McpActionExecutor(invoker, ErpMcpBindings.All());

        var result = await executor.ExecuteAsync(
            ErpActionSpecs.PaymentCreate,
            Request(ErpActionSpecs.PaymentCreateKey, """
                {"document_id":"PE-intent-2","party":"AW Test Supplier","paid_amount":50,"received_amount":50,
                 "paid_from":"Bank Accounts - 1",
                 "references":[{"reference_name":"ACC-PINV-2026-00003","allocated_amount":50}]}
                """),
            CancellationToken.None);

        Assert.True(result.Status == ActionStatuses.Succeeded, $"status={result.Status} code={result.Code}");
        var call = Assert.Single(invoker.Calls);
        Assert.Equal(ErpMcpBindings.DefaultPaidFromAccount,
            ReadData(call.Arguments).GetProperty("paid_from").GetString());
    }

    [Fact]
    public async Task Payment_引用行内塞对方回填字段被拒()
    {
        // outstanding_amount 这类字段是对方回填的；让请求自己报「还欠多少」= 自己批准自己超付。
        // 负控点：把 outstanding_amount 加进 references 行级白名单 → 本条红。
        var invoker = new StubInvoker(ErpMcpBindings.DefaultDraftTool, CreatedDoc);
        var executor = new McpActionExecutor(invoker, ErpMcpBindings.All());

        var result = await executor.ExecuteAsync(
            ErpActionSpecs.PaymentCreate,
            Request(ErpActionSpecs.PaymentCreateKey, """
                {"document_id":"PE-intent-3","party":"AW Test Supplier","paid_amount":50,"received_amount":50,
                 "references":[{"reference_name":"ACC-PINV-2026-00003","allocated_amount":50,
                                "outstanding_amount":99999}]}
                """),
            CancellationToken.None);

        Assert.Equal(ActionStatuses.Rejected, result.Status);
        Assert.Equal(McpActionCodes.FieldDenied, result.Code);
        Assert.Empty(invoker.Calls);
    }

    [Fact]
    public async Task Receipt_创建走CreateDoc_且明细带采购单行Id()
    {
        var invoker = new StubInvoker(ErpMcpBindings.DefaultDraftTool, CreatedDoc);
        var executor = new McpActionExecutor(invoker, ErpMcpBindings.All());

        var result = await executor.ExecuteAsync(
            ErpActionSpecs.ReceiptCreate,
            Request(ErpActionSpecs.ReceiptCreateKey, """
                {"document_id":"PR-intent-1","supplier":"AW Test Supplier",
                 "items":[{"item_code":"AW-PART-001","qty":4,"rate":5,"warehouse":"Stores - 1",
                           "purchase_order":"PUR-ORD-2026-00006","purchase_order_item":"eidirc1e90"}]}
                """),
            CancellationToken.None);

        Assert.True(result.Status == ActionStatuses.Succeeded, $"status={result.Status} code={result.Code}");
        var call = Assert.Single(invoker.Calls);
        Assert.Equal("Purchase Receipt", ReadString(call.Arguments, "doctype"));
        var data = ReadData(call.Arguments);
        Assert.Equal("AW Test Supplier", data.GetProperty("supplier").GetString());
        var row = data.GetProperty("items").EnumerateArray().Single();
        Assert.Equal("eidirc1e90", row.GetProperty("purchase_order_item").GetString());
        Assert.Equal("PUR-ORD-2026-00006", row.GetProperty("purchase_order").GetString());
    }

    [Fact]
    public async Task Receipt_行内越权字段被拒()
    {
        // 负控点：把 received_qty 加进行级白名单 → 本条红。
        var invoker = new StubInvoker(ErpMcpBindings.DefaultDraftTool, CreatedDoc);
        var executor = new McpActionExecutor(invoker, ErpMcpBindings.All());

        var result = await executor.ExecuteAsync(
            ErpActionSpecs.ReceiptCreate,
            Request(ErpActionSpecs.ReceiptCreateKey, """
                {"document_id":"PR-intent-2","supplier":"AW Test Supplier",
                 "items":[{"item_code":"AW-PART-001","qty":4,"purchase_order_item":"eidirc1e90","received_qty":999}]}
                """),
            CancellationToken.None);

        Assert.Equal(ActionStatuses.Rejected, result.Status);
        Assert.Equal(McpActionCodes.FieldDenied, result.Code);
        Assert.Empty(invoker.Calls);
    }

    [Fact]
    public async Task Receipt_提交只写docstatus一()
    {
        var invoker = new StubInvoker(ErpMcpBindings.DefaultSubmitTool, UpdatedDoc);
        var executor = new McpActionExecutor(invoker, ErpMcpBindings.All());

        var result = await executor.ExecuteAsync(
            ErpActionSpecs.ReceiptSubmit,
            Request(ErpActionSpecs.ReceiptSubmitKey, """{"document_id":"MAT-PRE-2026-00009"}"""),
            CancellationToken.None);

        Assert.Equal(ActionStatuses.Succeeded, result.Status);
        var call = Assert.Single(invoker.Calls);
        Assert.Equal("Purchase Receipt", ReadString(call.Arguments, "doctype"));
        Assert.Equal("MAT-PRE-2026-00009", ReadString(call.Arguments, "name"));
        var field = Assert.Single(ReadData(call.Arguments).EnumerateObject());
        Assert.Equal("docstatus", field.Name);
        Assert.Equal(1, field.Value.GetInt32());
    }

    [Fact]
    public async Task Draft_UsesCreateDoc_AndPutsAmountInsideData()
    {
        var invoker = new StubInvoker(ErpMcpBindings.DefaultDraftTool, CreatedDoc);
        var executor = new McpActionExecutor(invoker, ErpMcpBindings.All());

        var result = await executor.ExecuteAsync(
            ErpActionSpecs.Draft,
            Request(ErpActionSpecs.DraftKey, """{"document_id":"PO-1108","amount":123.45}"""),
            CancellationToken.None);

        Assert.Equal(ActionStatuses.Succeeded, result.Status);
        Assert.Equal("PO-MCP-00001", result.ExternalId);
        var call = Assert.Single(invoker.Calls);
        Assert.Equal(ErpMcpBindings.DefaultDraftTool, call.ToolName);
        Assert.Equal("Purchase Order", ReadString(call.Arguments, "doctype"));
        Assert.Equal(123.45, ReadData(call.Arguments).GetProperty("remarks").GetDouble());
        // 负控点：name 由对方命名序列分配，拟用单号不能冒充；amount 也不能漏到顶层。
        Assert.False(call.Arguments.TryGetProperty("name", out _));
        Assert.False(call.Arguments.TryGetProperty("document_id", out _));
        Assert.False(call.Arguments.TryGetProperty("amount", out _));
    }

    [Fact]
    public async Task Cancel_UsesUpdateDoc_AndWritesOnlyDocstatusTwo()
    {
        var invoker = new StubInvoker(ErpMcpBindings.DefaultCancelTool, UpdatedDoc);
        var executor = new McpActionExecutor(invoker, ErpMcpBindings.All());

        var result = await executor.ExecuteAsync(
            ErpActionSpecs.Cancel,
            Request(ErpActionSpecs.CancelKey, """{"document_id":"PUR-ORD-2026-00001","reason":"重复下单"}"""),
            CancellationToken.None);

        Assert.Equal(ActionStatuses.Succeeded, result.Status);
        Assert.Equal("PUR-ORD-2026-00001", result.ExternalId);
        var call = Assert.Single(invoker.Calls);
        Assert.Equal(ErpMcpBindings.DefaultCancelTool, call.ToolName);
        Assert.Equal("PUR-ORD-2026-00001", ReadString(call.Arguments, "name"));
        Assert.Equal("Purchase Order", ReadString(call.Arguments, "doctype"));
        var field = Assert.Single(ReadData(call.Arguments).EnumerateObject());
        Assert.Equal("docstatus", field.Name);
        Assert.Equal(2, field.Value.GetInt32());
        Assert.False(call.Arguments.TryGetProperty("reason", out _));
    }

    [Fact]
    public async Task Draft_RejectsRequestTryingToOverrideFixedDoctype()
    {
        var invoker = new StubInvoker(ErpMcpBindings.DefaultDraftTool, CreatedDoc);
        var executor = new McpActionExecutor(invoker, ErpMcpBindings.All());

        var result = await executor.ExecuteAsync(
            ErpActionSpecs.Draft,
            Request(ErpActionSpecs.DraftKey, """{"document_id":"PO-1108","amount":1,"doctype":"Sales Invoice"}"""),
            CancellationToken.None);

        Assert.Equal(ActionStatuses.Failed, result.Status);
        Assert.Equal(McpActionCodes.InvalidArguments, result.Code);
        Assert.Empty(invoker.Calls); // 拒绝必须发生在调用之前
    }

    [Fact]
    public async Task Cancel_DropsRequestProvidedDataObject()
    {
        // 请求试图自带 data 改字段；未声明的参数被丢在门外，写入只剩固定的 docstatus=2。
        // 负控点：若把 "data" 加进 Cancel 的 ArgumentNames，本条会因额外字段进入字段闸而变红。
        var invoker = new StubInvoker(ErpMcpBindings.DefaultCancelTool, UpdatedDoc);
        var executor = new McpActionExecutor(invoker, ErpMcpBindings.All());

        var result = await executor.ExecuteAsync(
            ErpActionSpecs.Cancel,
            Request(ErpActionSpecs.CancelKey,
                """{"document_id":"PUR-ORD-2026-00001","data":{"docstatus":1,"remarks":"偷改"}}"""),
            CancellationToken.None);

        Assert.Equal(ActionStatuses.Succeeded, result.Status);
        var call = Assert.Single(invoker.Calls);
        var field = Assert.Single(ReadData(call.Arguments).EnumerateObject());
        Assert.Equal("docstatus", field.Name);
        Assert.Equal(2, field.Value.GetInt32());
    }

    [Fact]
    public async Task Submit_StillWritesOnlyDocstatusOne()
    {
        var invoker = new StubInvoker(ErpMcpBindings.DefaultSubmitTool, UpdatedDoc);
        var executor = new McpActionExecutor(invoker, ErpMcpBindings.All());

        var result = await executor.ExecuteAsync(
            ErpActionSpecs.Submit,
            Request(ErpActionSpecs.SubmitKey, """{"document_id":"PUR-ORD-2026-00001","amount":999}"""),
            CancellationToken.None);

        Assert.Equal(ActionStatuses.Succeeded, result.Status);
        var call = Assert.Single(invoker.Calls);
        var field = Assert.Single(ReadData(call.Arguments).EnumerateObject());
        Assert.Equal("docstatus", field.Name);
        Assert.Equal(1, field.Value.GetInt32());
    }

    [Fact]
    public async Task 三个下游对象的取消都只写docstatus二_且打对表()
    {
        // 负控点：把 ObjectCancel 的 doctype 改成统一 Purchase Order → 本条红
        //（症状是「取消发票」实际去取消了一张同名采购单，或者干脆找不到单）。
        // 负控点：把 FixedFieldsJson 改成 {"docstatus":1} → 本条红（取消变成再提交一次）。
        // 负控点：把 reason 加进 WritableFields → 本条红（请求能往对方单据塞字段）。
        var cases = new (ActionSpec Spec, string Doctype)[]
        {
            (ErpActionSpecs.ReceiptCancel, "Purchase Receipt"),
            (ErpActionSpecs.InvoiceCancel, "Purchase Invoice"),
            (ErpActionSpecs.PaymentCancel, "Payment Entry"),
        };

        foreach (var (spec, doctype) in cases)
        {
            var invoker = new StubInvoker(ErpMcpBindings.DefaultCancelTool, UpdatedDoc);
            var executor = new McpActionExecutor(invoker, ErpMcpBindings.All());

            var result = await executor.ExecuteAsync(
                spec,
                Request(spec.ActionKey, """{"document_id":"X-1","reason":"重复付款","docstatus":1}"""),
                CancellationToken.None);

            Assert.True(result.Status == ActionStatuses.Succeeded, $"{spec.ActionKey}: {result.Status}/{result.Code}");
            var call = Assert.Single(invoker.Calls);
            Assert.Equal(doctype, ReadString(call.Arguments, "doctype"));
            Assert.Equal("X-1", ReadString(call.Arguments, "name"));
            var field = Assert.Single(ReadData(call.Arguments).EnumerateObject());
            Assert.Equal("docstatus", field.Name);
            Assert.Equal(2, field.Value.GetInt32());
            Assert.False(call.Arguments.TryGetProperty("reason", out _));
            Assert.False(call.Arguments.TryGetProperty("docstatus", out _)); // 顶层也不能带
        }
    }

    [Fact]
    public async Task 三类查询各自打自己的表_不会串到采购订单()
    {
        // 一条查询动作只能看一张表：doctype 在绑定里写死，请求说了不算。
        // 负控点：把 ObjectQuery 的 doctype 改成统一 "Purchase Order" → 本条红
        //（症状是「查发票」返回找不到单，或更糟：查到一张同名采购单）。
        var cases = new (ActionSpec Spec, string Doctype)[]
        {
            (ErpActionSpecs.ReceiptQuery, "Purchase Receipt"),
            (ErpActionSpecs.InvoiceQuery, "Purchase Invoice"),
            (ErpActionSpecs.PaymentQuery, "Payment Entry"),
        };

        foreach (var (spec, doctype) in cases)
        {
            var invoker = new StubInvoker(ErpMcpBindings.DefaultQueryTool,
                """{"data":{"name":"X-1"}}""");
            var executor = new McpActionExecutor(invoker, ErpMcpBindings.All());

            var result = await executor.ExecuteAsync(
                spec, Request(spec.ActionKey, """{"document_id":"X-1"}"""), CancellationToken.None);

            Assert.True(result.Status == ActionStatuses.Succeeded, $"{spec.ActionKey}: status={result.Status}");
            var call = Assert.Single(invoker.Calls);
            Assert.Equal(doctype, ReadString(call.Arguments, "doctype"));
            Assert.Equal("X-1", ReadString(call.Arguments, "name"));
        }
    }

    [Fact]
    public async Task 查询动作的doctype同样不能被请求覆盖()
    {
        var invoker = new StubInvoker(ErpMcpBindings.DefaultQueryTool, """{"data":{"name":"X-1"}}""");
        var executor = new McpActionExecutor(invoker, ErpMcpBindings.All());

        var result = await executor.ExecuteAsync(
            ErpActionSpecs.InvoiceQuery,
            Request(ErpActionSpecs.InvoiceQueryKey, """{"document_id":"X-1","doctype":"Purchase Order"}"""),
            CancellationToken.None);

        Assert.Equal(ActionStatuses.Failed, result.Status);
        Assert.Equal(McpActionCodes.InvalidArguments, result.Code);
        Assert.Empty(invoker.Calls);
    }

    [Fact]
    public void DataFieldsWithoutHolder_FailsFastAtConstruction()
    {
        var bad = new McpActionBinding("x", "mcp__erpnext__frappe_create_doc",
            DataFields: new Dictionary<string, string> { ["amount"] = "remarks" });

        Assert.Throws<InvalidOperationException>(() => new McpActionExecutor(new StubInvoker(), [bad]));
    }

    [Fact]
    public async Task Draft_带税务模板时只传模板名_税额仍由对方算()
    {
        // 税务模板是对方系统里的制度数据，我们只引用它的名字，不复制税率与算术。
        // 负控点：把 taxes_and_charges 从 DataFields 删掉 → 本条红（模板名传不过去）。
        var invoker = new StubInvoker(ErpMcpBindings.DefaultDraftTool, CreatedDoc);
        var executor = new McpActionExecutor(invoker, ErpMcpBindings.All());

        var result = await executor.ExecuteAsync(
            ErpActionSpecs.Draft,
            Request(ErpActionSpecs.DraftKey, """
                {"document_id":"PO-TAX-1","amount":45,"supplier":"AW Test Supplier",
                 "taxes_and_charges":"Singapore Tax - 1",
                 "items":[{"item_code":"AW-PART-001","qty":10,"rate":4.5}]}
                """),
            CancellationToken.None);

        Assert.Equal(ActionStatuses.Succeeded, result.Status);
        var call = Assert.Single(invoker.Calls);
        var data = ReadData(call.Arguments);
        Assert.Equal("Singapore Tax - 1", data.GetProperty("taxes_and_charges").GetString());
        // 我们不写 taxes 子表、不写 grand_total —— 那些是对方按模板算的。
        Assert.False(data.TryGetProperty("taxes", out _));
        Assert.False(data.TryGetProperty("grand_total", out _));
    }

    [Fact]
    public async Task Draft_AcceptsSupplierAndItems_UnderRowWhitelist()
    {
        var invoker = new StubInvoker(ErpMcpBindings.DefaultDraftTool, CreatedDoc);
        var executor = new McpActionExecutor(invoker, ErpMcpBindings.All());

        var result = await executor.ExecuteAsync(
            ErpActionSpecs.Draft,
            Request(ErpActionSpecs.DraftKey, """
                {"document_id":"PO-1108","amount":50,"supplier":"AW Test Supplier",
                 "items":[{"item_code":"AW-PART-001","qty":10,"rate":5,"warehouse":"Stores - 1"}]}
                """),
            CancellationToken.None);

        Assert.True(result.Status == ActionStatuses.Succeeded, $"status={result.Status} code={result.Code} data={result.Data}");
        var call = Assert.Single(invoker.Calls);
        var data = ReadData(call.Arguments);
        Assert.Equal("AW Test Supplier", data.GetProperty("supplier").GetString());
        var row = data.GetProperty("items").EnumerateArray().Single();
        Assert.Equal("AW-PART-001", row.GetProperty("item_code").GetString());
        Assert.Equal(10, row.GetProperty("qty").GetDouble());
    }

    [Fact]
    public async Task Draft_RejectsRowFieldOutsideWhitelist()
    {
        // 负控点：把 RowFields 里 items 那一行删掉 → 本条红（数组会被整段拒，走进另一个错误）。
        // 或者把 "amount" 加进行级白名单 → 本条也红（本该被拒的行内金额被放行）。
        var invoker = new StubInvoker(ErpMcpBindings.DefaultDraftTool, CreatedDoc);
        var executor = new McpActionExecutor(invoker, ErpMcpBindings.All());

        var result = await executor.ExecuteAsync(
            ErpActionSpecs.Draft,
            Request(ErpActionSpecs.DraftKey, """
                {"document_id":"PO-1108","amount":50,"supplier":"AW Test Supplier",
                 "items":[{"item_code":"AW-PART-001","qty":10,"grand_total":999}]}
                """),
            CancellationToken.None);

        Assert.Equal(ActionStatuses.Rejected, result.Status);
        Assert.Equal(McpActionCodes.FieldDenied, result.Code);
        Assert.Empty(invoker.Calls);
    }

    [Fact]
    public async Task ArrayFieldWithoutRowWhitelist_IsRejectedOnExecutorLevel()
    {
        // 只把字段名放进白名单、不声明行级白名单 = 整段数组拒绝（fail-closed），
        // 不做「没声明就整包放行」。
        var binding = new McpActionBinding(
            "x.array",
            "mcp__test__tool",
            WritableFieldsArgument: "data",
            WritableFields: ["items"],
            DataFields: new Dictionary<string, string>(StringComparer.Ordinal) { ["items"] = "items" });

        var invoker = new StubInvoker("mcp__test__tool", CreatedDoc);
        var executor = new McpActionExecutor(invoker, [binding]);
        var spec = new ActionSpec("x.array", "x.schema", false, ActionPrimitives.Draft)
        {
            DisplayName = "数组白名单探针",
            Description = "只用于验证「数组未声明行级白名单时整段拒绝」。",
            RiskLevel = RiskLevels.Low,
            RequiresApproval = false,
            Version = "1",
            InputSchemaJson = """{"type":"object"}""",
        };

        var result = await executor.ExecuteAsync(
            spec,
            Request("x.array", """{"items":[{"item_code":"A","qty":1}]}"""),
            CancellationToken.None);

        Assert.Equal(ActionStatuses.Rejected, result.Status);
        Assert.Equal(McpActionCodes.FieldDenied, result.Code);
        Assert.Empty(invoker.Calls);
    }

    private static McpActionExecutor Executor()
        => new(new StubInvoker(), ErpMcpBindings.All());

    private static ActionRequest Request(string key, string json)
        => new("req-test", "wang", key, JsonDocument.Parse(json).RootElement.Clone(), "idem-test");

    private static string ReadString(JsonElement args, string name)
        => args.GetProperty(name).GetString()!;

    private static JsonElement ReadData(JsonElement args) => args.GetProperty("data");

    private sealed class StubInvoker : IToolInvoker
    {
        private readonly Dictionary<string, string> _replies = new(StringComparer.Ordinal);

        public StubInvoker() { }

        public StubInvoker(string toolName, string reply) => _replies[toolName] = reply;

        public List<(string ToolName, JsonElement Arguments)> Calls { get; } = [];

        public bool Has(string toolName) => _replies.ContainsKey(toolName);

        public ValueTask<ToolInvocationResult> InvokeAsync(
            string toolName, JsonElement arguments, CancellationToken ct)
        {
            Calls.Add((toolName, arguments.Clone()));
            return ValueTask.FromResult(_replies.TryGetValue(toolName, out var reply)
                ? ToolInvocationResult.Success(reply)
                : ToolInvocationResult.Failure(ToolInvocationCodes.NotFound, "未在桩目录"));
        }
    }
}
