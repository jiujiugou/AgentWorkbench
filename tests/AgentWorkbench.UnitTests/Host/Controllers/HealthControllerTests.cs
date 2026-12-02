using System.Reflection;
using AgentWorkbench.Runtime.Harness;
using AgentWorkbench.Webapi.Controllers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Xunit;

namespace AgentWorkbench.UnitTests.Host.Controllers;

/// <summary>
/// <see cref="HealthController"/> 的单元测试：被测单元是「探活返回什么」。
/// 只有两件事值得钉：状态恒为 ok，以及模型可用性取自 harness 的能力位（不是另算一遍）。
/// </summary>
public sealed class HealthControllerTests
{
    private static HealthController Controller(bool llm)
    {
        var harness = new Mock<IAgentHarness>();
        harness
            .Setup(h => h.GetCapabilitiesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HarnessCapabilities(
                ExecutionControl: true, Llm: llm, Context: true, Memory: false, Tools: []));
        return new HealthController(harness.Object);
    }

    [Fact]
    public async Task 返回_ok_与能力位里的模型可用性()
    {
        // 「有没有模型」只能有一处判定。这里另起一套判断，就会出现
        // 「探活说没有、设置页说配好了」这种互相矛盾的界面。
        var controller = Controller(llm: true);

        var result = await controller.Get(CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var json = System.Text.Json.JsonSerializer.SerializeToElement(ok.Value);
        Assert.Equal("ok", json.GetProperty("status").GetString());
        Assert.True(json.GetProperty("modelConfigured").GetBoolean());
    }

    [Fact]
    public async Task 模型未配置时如实回_false()
    {
        var controller = Controller(llm: false);

        var result = await controller.Get(CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var json = System.Text.Json.JsonSerializer.SerializeToElement(ok.Value);
        Assert.False(json.GetProperty("modelConfigured").GetBoolean());
    }

    [Fact]
    public void 探活端点必须匿名_否则编排器在登录前问不到它()
    {
        // 授权姿态写在方法上，不靠全局 FallbackPolicy——改那条全局策略时这里不会静默失守。
        // 负控点：删掉 [AllowAnonymous] → 本条红。
        var method = typeof(HealthController).GetMethod(nameof(HealthController.Get))!;
        Assert.NotNull(method.GetCustomAttribute<AllowAnonymousAttribute>());
    }
}
