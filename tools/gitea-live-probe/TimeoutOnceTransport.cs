using AgentWorkbench.Gitea;

namespace AgentWorkbench.GiteaLiveProbe;

/// <summary>
/// 只让第一次 POST（写动作）返回超时，其余原样转发真实例。
/// 用于验证「超时只查证不重放」：替身只制造故障，结论看真实例里的单子数。
/// </summary>
public sealed class TimeoutOnceTransport(IGiteaTransport inner) : IGiteaTransport
{
    public int WriteCalls { get; private set; }
    public int QueryCalls { get; private set; }
    private bool _fired;

    public ValueTask<GiteaResponse> SendAsync(
        string method, string path, string? jsonBody, CancellationToken ct)
    {
        if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase))
        {
            WriteCalls++;
            if (!_fired)
            {
                _fired = true;
                return ValueTask.FromResult(new GiteaResponse(0, "", "timeout"));
            }
        }
        else QueryCalls++;
        return inner.SendAsync(method, path, jsonBody, ct);
    }
}
