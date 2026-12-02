using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.Options;

namespace AgentWorkbench.UnitTests.Host;

/// <summary>
/// 控制器的测试装置：把 <see cref="ControllerBase"/> 试运行所需的两样东西补齐 ——
/// <see cref="ControllerContext"/>（含 HttpContext 与 TraceIdentifier）和 <see cref="ProblemDetailsFactory"/>。
/// </summary>
/// <remarks>
/// 后者必须显式给：<c>ControllerBase.ProblemDetailsFactory</c> 在未赋值时会去
/// <c>HttpContext.RequestServices</c> 里取，而单元测试没有 DI 容器，于是
/// 每个走 <c>ApiProblem.Result</c> 的分支都会抛 NRE —— 看起来像被测代码坏了，其实是装置缺件。
/// 用真的 <see cref="DefaultProblemDetailsFactory"/>（而不是替身），因为五字段形状就是它的输出。
/// </remarks>
internal static class TestControllers
{
    public static T InHttp<T>(this T controller, ClaimsPrincipal? user = null, string traceId = "trace-test")
        where T : ControllerBase
    {
        var http = new DefaultHttpContext { TraceIdentifier = traceId };
        if (user is not null)
            http.User = user;

        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.ProblemDetailsFactory =
            new DefaultProblemDetailsFactory(Options.Create(new ApiBehaviorOptions()));
        return controller;
    }
}
