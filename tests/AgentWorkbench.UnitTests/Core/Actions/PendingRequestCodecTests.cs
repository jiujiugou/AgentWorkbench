using System.Text.Json;
using AgentWorkbench.ActionGateway;
using AgentWorkbench.Ports;
using Xunit;

namespace AgentWorkbench.UnitTests.Core.Actions;

/// <summary>
/// PendingRequestCodec：把已过五道校验的 <see cref="ActionRequest"/> 编成 checkpoint 的 ProgressBlob，
/// 审批后据此恢复执行。
/// </summary>
/// <remarks>
/// 这个类只有一个职责：<b>往返不丢东西，坏了就说坏了</b>。
/// 它不解析参数的业务含义——参数是原始 JSON 文本，原样搬。
///
/// 为什么值得单独测：动作闸其余测试全部要起 SQLite 或真服务，
/// 唯独这里可以纯内存跑。而「解码失败返回 null」是审批恢复路径的安全底线：
/// 返回 null 调用方按「不可用」处理；抛异常则会让恢复流程以未预期方式中断。
/// </remarks>
public sealed class PendingRequestCodecTests
{
    // 负控：把 Encode 里任一个字段换成常量 → 对应断言红。
    [Fact]
    public void 编码后解码字段全部保留()
    {
        var request = Request("r-1", "wang", "lab.query", """{"amount":100}""", "idem-1");

        var decoded = PendingRequestCodec.TryDecode(PendingRequestCodec.Encode(request));

        Assert.NotNull(decoded);
        Assert.Equal("r-1", decoded.RequestId);
        Assert.Equal("wang", decoded.Subject);
        Assert.Equal("lab.query", decoded.ActionKey);
        Assert.Equal("idem-1", decoded.IdempotencyKey);
    }

    // 负控：把 RawArguments 改成解析后重排字段 → 键序或字段丢失，本条红。
    [Fact]
    public void 参数原样往返不解析业务含义()
    {
        const string args = """{"note":"中文备注","amount":100,"nested":{"a":[1,2]}}""";
        var request = Request("r-2", "wang", "lab.create", args, null);

        var decoded = PendingRequestCodec.TryDecode(PendingRequestCodec.Encode(request));

        Assert.NotNull(decoded);
        Assert.Equal(args, decoded.Arguments.GetRawText());
    }

    // 负控：把 RawArguments 的 Undefined 分支改成返回空串 → 本条红（空串不是合法 JSON）。
    [Fact]
    public void 参数未定义时编码成空对象()
    {
        var request = new ActionRequest("r-3", "wang", "lab.query", default, null);

        var decoded = PendingRequestCodec.TryDecode(PendingRequestCodec.Encode(request));

        Assert.NotNull(decoded);
        Assert.Equal(JsonValueKind.Object, decoded.Arguments.ValueKind);
        Assert.Equal("{}", decoded.Arguments.GetRawText());
    }

    // 负控：去掉 string.IsNullOrWhiteSpace 判断 → 空串进入反序列化，本条红。
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void 空输入解码为null(string? blob)
        => Assert.Null(PendingRequestCodec.TryDecode(blob));

    // 负控：去掉外层 try/catch → 抛异常而不是返回 null，本条红。
    [Fact]
    public void 外层不是合法JSON时返回null()
        => Assert.Null(PendingRequestCodec.TryDecode("not-json"));

    // 负控：去掉 RequestId 空值判断 → 本条红。
    [Fact]
    public void 缺请求号时返回null()
    {
        const string blob = """{"Subject":"wang","ActionKey":"lab.query","ArgumentsJson":"{}"}""";

        Assert.Null(PendingRequestCodec.TryDecode(blob));
    }

    // 负控：去掉 ActionKey 空值判断 → 本条红。
    [Fact]
    public void 缺动作键时返回null()
    {
        const string blob = """{"RequestId":"r-1","Subject":"wang","ArgumentsJson":"{}"}""";

        Assert.Null(PendingRequestCodec.TryDecode(blob));
    }

    /// <summary>
    /// 外层 blob 合法、但里面的 <c>ArgumentsJson</c> 自身不是合法 JSON。
    /// 注释承诺「解码失败返回 null，调用方按不可用处理」——抛异常会让审批恢复路径以未预期方式中断。
    /// </summary>
    /// <remarks>
    /// 这条用例是 <c>S07</c> 文件头登记的已知缺口。写下来时它是红的：
    /// <c>JsonDocument.Parse(pending.ArgumentsJson)</c> 在 try 块之外。
    /// </remarks>
    // 负控：把参数 Parse 挪回 try 块外（现状）→ 本条抛 JsonReaderException 而不是返回 null。
    [Fact]
    public void 参数本身不是合法JSON时返回null而不抛()
    {
        const string blob =
            """{"RequestId":"r-1","Subject":"wang","ActionKey":"lab.query","ArgumentsJson":"not-json"}""";

        Assert.Null(PendingRequestCodec.TryDecode(blob));
    }

    // 负控：把幂等键的 null 统一写成空串 → 本条红（两者在幂等判定里含义不同）。
    [Fact]
    public void 幂等键为空时往返仍为空()
    {
        var request = Request("r-4", "wang", "lab.query", "{}", null);

        var decoded = PendingRequestCodec.TryDecode(PendingRequestCodec.Encode(request));

        Assert.NotNull(decoded);
        Assert.Null(decoded.IdempotencyKey);
    }

    private static ActionRequest Request(
        string requestId, string subject, string actionKey, string argumentsJson, string? idempotencyKey)
    {
        using var doc = JsonDocument.Parse(argumentsJson);
        return new ActionRequest(requestId, subject, actionKey, doc.RootElement.Clone(), idempotencyKey);
    }
}
