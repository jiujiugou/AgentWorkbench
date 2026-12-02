using AgentWorkbench.Domain;
using AgentWorkbench.Persistence;
using AgentWorkbench.Runtime.Model;
using AgentWorkbench.Shared.Options;
using AgentWorkbench.Webapi.Controllers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;
using System.Text.Json;

namespace AgentWorkbench.UnitTests.Host.Controllers;

/// <summary>
/// <see cref="SettingsController"/> 的单元测试：被测单元是配置写入前的校验，以及
/// <b>API Key 绝不回传明文</b>这一条。仓储与 HTTP 客户端全部是替身。
/// </summary>
/// <remarks>
/// 唯一必须守死的是脱敏：设置页只需要知道「配没配 / 最后四位」，把整串 key 回给浏览器
/// 等于把它交给任何能打开这个页面的人。这条一旦失守，日志、代理、插件全都能拿到它。
/// </remarks>
public sealed class SettingsControllerTests
{
    private sealed record Rig(SettingsController Controller, Mock<IProviderRepository> Providers);

    private static Rig Build()
    {
        var providers = new Mock<IProviderRepository>();
        var controller = new SettingsController(
            providers.Object,
            Mock.Of<IChatClientFactory>(),
            Options.Create(new ProviderOptions()),
            Options.Create(new KnowledgeOptions()),
            Mock.Of<IHttpClientFactory>(),
            NullLogger<SettingsController>.Instance)
            .InHttp();
        return new Rig(controller, providers);
    }

    private static ProviderRecord Provider(string apiKey = "sk-123456789") => new()
    {
        Id = 1,
        Name = "供应商",
        BaseUrl = "http://localhost:11434/v1",
        ApiKey = apiKey,
        IsActive = 1,
    };

    private static JsonElement Json(object? value) => JsonSerializer.SerializeToElement(value);

    [Fact]
    public async Task 新建供应商缺_BaseUrl_回_400_且不写库()
    {
        var rig = Build();

        var result = await rig.Controller.CreateProvider(
            new ProviderUpsertRequest("名字", "   ", "k"));

        var objectResult = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.Equal(400, objectResult.StatusCode);
        rig.Providers.Verify(p => p.CreateProviderAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task 新建供应商时_API_Key_只回脱敏值()
    {
        // 负控点：把 apiKeyMasked 改成 provider.ApiKey → 本条红（整串密钥回到浏览器）。
        var rig = Build();
        rig.Providers
            .Setup(p => p.CreateProviderAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(Provider("sk-123456789"));
        rig.Providers.Setup(p => p.ListModelsAsync(1)).ReturnsAsync([]);

        var result = await rig.Controller.CreateProvider(
            new ProviderUpsertRequest("供应商", "http://localhost:11434/v1", "sk-123456789"));

        var ok = Assert.IsType<OkObjectResult>(result);
        var payload = Json(ok.Value);

        Assert.Equal("****6789", payload.GetProperty("apiKeyMasked").GetString());
        Assert.True(payload.GetProperty("hasApiKey").GetBoolean());
        Assert.DoesNotContain("sk-123456789", JsonSerializer.Serialize(ok.Value));
    }

    [Theory]
    [InlineData("abcd", "****")]   // 4 位以内全遮：露 4 位就等于露全部
    [InlineData("a", "****")]
    [InlineData("", "")]
    public async Task 短密钥或空密钥的脱敏规则(string apiKey, string expected)
    {
        var rig = Build();
        rig.Providers
            .Setup(p => p.CreateProviderAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(Provider(apiKey));
        rig.Providers.Setup(p => p.ListModelsAsync(1)).ReturnsAsync([]);

        var result = await rig.Controller.CreateProvider(
            new ProviderUpsertRequest("n", "http://x", apiKey));

        var ok = Assert.IsType<OkObjectResult>(result);
        Assert.Equal(expected, Json(ok.Value).GetProperty("apiKeyMasked").GetString());
    }

    [Fact]
    public async Task 更新供应商时_API_Key_留空表示保持不变()
    {
        // 设置页不回传明文，所以「不动 key」只能靠留空表达。
        // 负控点：把三元改成 (body.ApiKey ?? "") → 每次改名字都会把密钥清空。
        var rig = Build();
        rig.Providers.Setup(p => p.GetProviderAsync(1)).ReturnsAsync(Provider());
        rig.Providers.Setup(p => p.ListModelsAsync(1)).ReturnsAsync([]);

        await rig.Controller.UpdateProvider(
            1, new ProviderUpsertRequest("新名字", "http://x", "   "));

        rig.Providers.Verify(p => p.UpdateProviderAsync(1, "新名字", "http://x", null), Times.Once);
    }

    [Fact]
    public async Task 更新不存在的供应商回_404()
    {
        var rig = Build();
        rig.Providers.Setup(p => p.GetProviderAsync(99)).ReturnsAsync((ProviderRecord?)null);

        var result = await rig.Controller.UpdateProvider(
            99, new ProviderUpsertRequest("n", "http://x", null));

        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task 给不存在的供应商加模型回_404()
    {
        var rig = Build();
        rig.Providers.Setup(p => p.GetProviderAsync(99)).ReturnsAsync((ProviderRecord?)null);

        var result = await rig.Controller.AddModel(99, new ModelAddRequest("m", null));

        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task 模型名为空回_400_且不写库()
    {
        var rig = Build();
        rig.Providers.Setup(p => p.GetProviderAsync(1)).ReturnsAsync(Provider());

        var result = await rig.Controller.AddModel(1, new ModelAddRequest("  ", null));

        var objectResult = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.Equal(400, objectResult.StatusCode);
        rig.Providers.Verify(p => p.AddModelAsync(
            It.IsAny<long>(), It.IsAny<string>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task 删除不存在的供应商回_404()
    {
        var rig = Build();
        rig.Providers.Setup(p => p.DeleteProviderAsync(9)).ReturnsAsync(false);

        Assert.IsType<NotFoundResult>(await rig.Controller.DeleteProvider(9));
    }

    [Fact]
    public async Task 激活不存在的供应商回_404()
    {
        var rig = Build();
        rig.Providers.Setup(p => p.ActivateProviderAsync(9)).ReturnsAsync(false);

        Assert.IsType<NotFoundResult>(await rig.Controller.ActivateProvider(9));
    }
}
