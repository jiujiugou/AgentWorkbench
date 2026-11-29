using System.Globalization;
using AgentWorkbench.Tools.Builtin;
using Microsoft.Extensions.AI;
using Xunit;

namespace AgentWorkbench.UnitTests.Core.Tools.Builtin;

// 工具实现自身的单元判据，镜像 src/Core/Tools/AgentWorkbench.Tools.Builtin。
// 为什么单独立在这里：它不属于「工具执行」机制（准入 / 拦截 / 收口），而是工具实现内部行为。
// 此前 98 行自写解析器零判据——模型传什么表达式都只由它决定结果。

/// <summary>SafeCalculator：不 eval 的四则运算解析。</summary>
public class 安全四则运算
{
    // 负控：把 ParseTerm 的优先级去掉（先加减后乘除）→ 第一条红。
    [Theory]
    [InlineData("1+2*3", 7)]
    [InlineData("(1+2)*3", 9)]
    [InlineData("10-2-3", 5)]
    [InlineData("2*(3+4)/7", 2)]
    [InlineData("-3+5", 2)]
    [InlineData(" 1 + 2 ", 3)]
    [InlineData("1.5*2", 3)]
    public void 四则运算与括号按数学优先级求值(string expression, double expected)
        => Assert.Equal(expected, SafeCalculator.Evaluate(expression), precision: 10);

    // 负控：把除零判断删掉 → 第一条变成 Infinity 而不是抛异常，红。
    [Theory]
    [InlineData("1/0", typeof(DivideByZeroException))]
    [InlineData("", typeof(ArgumentException))]
    [InlineData("   ", typeof(ArgumentException))]
    [InlineData("1+a", typeof(FormatException))]
    [InlineData("(1+2", typeof(FormatException))]
    [InlineData("1 2", typeof(FormatException))]
    [InlineData("1+", typeof(FormatException))]
    public void 非法输入必须抛出可归因异常而不是返回猜的值(string expression, Type expected)
        => Assert.Throws(expected, () => SafeCalculator.Evaluate(expression));
}

/// <summary>两个内置工具对模型暴露的形状：名字固定、参数契约可读、调用能返回。</summary>
public class 内置工具声明
{
    // 负控：改掉 ToolName 常量 → 第一条红；改掉参数名 expression → 第二条红。
    [Fact]
    public async Task 计算机工具名为calculator且按表达式求值()
    {
        var tool = Assert.IsAssignableFrom<AIFunction>(new CalculatorTool().GetTools()[0]);
        Assert.Equal("calculator", tool.Name);
        Assert.Contains("expression", tool.JsonSchema.ToString());

        var result = await tool.InvokeAsync(
            new AIFunctionArguments(new Dictionary<string, object?> { ["expression"] = "(1+2)*3" }));

        Assert.Equal("9", result?.ToString());
    }

    [Fact]
    public void 时间工具返回可解析的UTC时间()
    {
        var tool = Assert.IsAssignableFrom<AIFunction>(new GetCurrentTimeTool().GetTools()[0]);
        Assert.Equal("get_current_time", tool.Name);

        var text = tool.InvokeAsync(new AIFunctionArguments()).GetAwaiter().GetResult()?.ToString();
        Assert.True(DateTimeOffset.TryParse(
            text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at));
        Assert.True((DateTimeOffset.UtcNow - at).Duration() < TimeSpan.FromMinutes(1));
    }
}
