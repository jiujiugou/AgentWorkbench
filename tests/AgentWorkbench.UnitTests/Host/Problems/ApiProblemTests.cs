using System.Text.Json;
using AgentWorkbench.Webapi.Problems;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.Options;
using Xunit;

namespace AgentWorkbench.UnitTests.Host.Problems;

/// <summary>
/// <see cref="ApiProblem"/> 的单元测试：被测单元是「<see cref="ApiError"/> → HTTP 响应」这一个翻译动作。
/// 用真 <see cref="DefaultProblemDetailsFactory"/>，因为五字段形状本身就是它的输出。
/// </summary>
/// <remarks>
/// 这组守的是<b>对外契约</b>：code / message / details / request_id / retryable 五个键平铺在 JSON 顶层，
/// 媒体类型是 <c>application/problem+json</c>，而且一个响应里只能有一个 id。
/// 前端三份解析只读 message；键名或位置一变，界面报错信息就会变成空白——而服务端一切正常、没有红灯。
/// </remarks>
public sealed class ApiProblemTests
{
    private sealed class ProbeController : ControllerBase;

    private static ProbeController Controller(string traceId = "trace-abc")
    {
        var http = new DefaultHttpContext { TraceIdentifier = traceId };
        return new ProbeController
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            ProblemDetailsFactory = new DefaultProblemDetailsFactory(Options.Create(new ApiBehaviorOptions())),
        };
    }

    private static (ObjectResult Result, ProblemDetails Problem) Translate(
        ApiError error, string traceId = "trace-abc")
    {
        var result = Assert.IsType<ObjectResult>(Controller(traceId).Result(error));
        return (result, Assert.IsType<ProblemDetails>(result.Value));
    }

    private static ApiError Sample() => new(422, "rule_denied", "金额超过档位",
        Details: "ceiling=50000", Retryable: true);

    [Fact]
    public void 五个约定字段全部写进_Extensions()
    {
        var (_, problem) = Translate(Sample());

        Assert.Equal("rule_denied", problem.Extensions["code"]);
        Assert.Equal("金额超过档位", problem.Extensions["message"]);
        Assert.Equal("ceiling=50000", problem.Extensions["details"]);
        Assert.Equal("trace-abc", problem.Extensions["request_id"]);
        Assert.Equal(true, problem.Extensions["retryable"]);
    }

    [Fact]
    public void details_未提供时仍然占位_值恒为null()
    {
        // 五字段是「恒在」，不是「有值才写」：前端按固定键读，缺键和多一个 null 的处理不一样。
        // 负控点：把 details 的写入改成「非空才写」→ 本条红。
        var (_, problem) = Translate(new ApiError(400, "bad", "说错了"));

        Assert.True(problem.Extensions.ContainsKey("details"));
        Assert.Null(problem.Extensions["details"]);
    }

    [Fact]
    public void 框架默认的_traceId_被移除_响应里只能有一个_id()
    {
        // 负控点：删掉 Extensions.Remove("traceId") → 本条红。
        // 两个 id 并存时，前端取哪个都能「有值」，于是排查时对不上日志也不报错。
        var (_, problem) = Translate(Sample());

        Assert.False(problem.Extensions.ContainsKey("traceId"));
        Assert.True(problem.Extensions.ContainsKey("request_id"));
    }

    [Fact]
    public void request_id_单点取_TraceIdentifier()
    {
        var (_, problem) = Translate(Sample(), traceId: "0HN-from-kestrel");

        Assert.Equal("0HN-from-kestrel", problem.Extensions["request_id"]);
    }

    [Fact]
    public void Extra_不能劫持五字段_同键时以_ApiError_为准()
    {
        // 先写 Extra、后写五字段是刻意的：Extra 属于「错误独有的补充」，
        // 一旦它能覆盖 code/message，业务码就被调用点随手改写了。
        // 负控点：把 Extra 的合并挪到五字段之后 → 本条红。
        var error = new ApiError(409, "index_dirty", "索引未清干净")
        {
            Extra = new Dictionary<string, object?>
            {
                ["code"] = "hijacked",
                ["message"] = "hijacked",
                ["ftsRemaining"] = 3,
                ["vectorsRemaining"] = 1,
            },
        };

        var (_, problem) = Translate(error);

        Assert.Equal("index_dirty", problem.Extensions["code"]);
        Assert.Equal("索引未清干净", problem.Extensions["message"]);
        Assert.Equal(3, problem.Extensions["ftsRemaining"]);
        Assert.Equal(1, problem.Extensions["vectorsRemaining"]);
    }

    [Fact]
    public void 媒体类型必须是_problem_json_不是普通_json()
    {
        // 裸 ObjectResult 协商出来是 application/json；RFC 9457 要求 problem+json。
        // 负控点：删掉 result.ContentTypes.Add(...) → 本条红。
        var (result, _) = Translate(Sample());

        Assert.Contains("application/problem+json", result.ContentTypes);
    }

    [Fact]
    public void 状态码与_detail_来自_ApiError()
    {
        var (result, problem) = Translate(Sample());

        Assert.Equal(422, result.StatusCode);
        Assert.Equal(422, problem.Status);
        Assert.Equal("金额超过档位", problem.Detail);
    }

    [Fact]
    public void 序列化后五个键平铺在_JSON_顶层()
    {
        // 「进了 Extensions」和「序列化后出现在顶层」是两件事：后者才是前端看到的形状。
        var (_, problem) = Translate(Sample());

        using var document = JsonDocument.Parse(JsonSerializer.Serialize(problem));
        var root = document.RootElement;

        foreach (var key in new[] { "code", "message", "details", "request_id", "retryable" })
            Assert.True(root.TryGetProperty(key, out _), $"顶层缺少 {key}");

        Assert.False(root.TryGetProperty("traceId", out _));
        Assert.Equal("rule_denied", root.GetProperty("code").GetString());
    }
}
