namespace AgentWorkbench.Dolibarr;

/// <summary>
/// 只读权限目录：用 Dolibarr 自己的用户接口按登录名查回该用户的权限位。
/// 走的是与动作执行<b>分离</b>的传输通道，只发 GET，不计入
/// <see cref="DolibarrAdapter.HttpCallCount"/> 的「动作外呼」计数。
///
/// <para>
/// 入口与字段来自 Docker 内 Dolibarr 源码实测（<c>api_users.class.php</c>）：
/// <c>GET /users/login/{login}?includepermissions=1</c> 返回 <c>admin</c>、<c>statut</c>
/// 与 <c>rights</c> 树；<c>includepermissions=0</c> 时 <c>rights</c> 为空对象，不能用来判权。
/// </para>
///
/// <para>失败语义：任何非 200、解析失败、传输异常都返回 <c>null</c>（读不到），由调用方按拒绝处理。</para>
/// </summary>
public sealed class DolibarrRightsReader : IDisposable
{
    private readonly IDolibarrTransport? _transport;

    /// <param name="transport">传输通道；传 null 表示未配置（每次读取返回 null）。</param>
    public DolibarrRightsReader(IDolibarrTransport? transport)
    {
        _transport = transport;
    }

    public async ValueTask<DolibarrSubjectRights?> ReadAsync(string login, CancellationToken ct)
    {
        if (_transport is null || string.IsNullOrWhiteSpace(login))
            return null;

        DolibarrResponse response;
        try
        {
            response = await _transport.SendAsync(
                "GET", $"/users/login/{Uri.EscapeDataString(login)}?includepermissions=1", null, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }

        if (response.StatusCode != 200)
            return null;

        try
        {
            using var doc = JsonDocument.Parse(response.Body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return null;

            var root = doc.RootElement;
            var userId = ReadInt(root, "id");
            var actualLogin = ReadString(root, "login") ?? login;
            var isActive = Truthy(Property(root, "statut")) || Truthy(Property(root, "status"));
            var isAdmin = Truthy(Property(root, "admin"));
            var flags = new HashSet<string>(StringComparer.Ordinal);
            if (Property(root, "rights") is { ValueKind: JsonValueKind.Object } rights)
                Flatten(rights, "", flags);

            return new DolibarrSubjectRights(userId, actualLogin, isActive, isAdmin, flags);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public void Dispose() => (_transport as IDisposable)?.Dispose();

    private static void Flatten(JsonElement node, string prefix, HashSet<string> flags)
    {
        foreach (var prop in node.EnumerateObject())
        {
            var path = prefix.Length == 0 ? prop.Name : prefix + "." + prop.Name;
            if (prop.Value.ValueKind == JsonValueKind.Object)
                Flatten(prop.Value, path, flags);
            else if (Truthy(prop.Value))
                flags.Add(path);
        }
    }

    private static JsonElement? Property(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var value) ? value : null;

    private static bool Truthy(JsonElement? element)
    {
        if (element is null)
            return false;

        var value = element.Value;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.Number => value.TryGetInt32(out var n) && n != 0,
            JsonValueKind.String => value.GetString() is { } s &&
                                    (s == "1" || string.Equals(s, "true", StringComparison.OrdinalIgnoreCase)),
            _ => false,
        };
    }

    private static int ReadInt(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var value))
            return 0;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n))
            return n;
        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out var parsed))
            return parsed;
        return 0;
    }

    private static string? ReadString(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
