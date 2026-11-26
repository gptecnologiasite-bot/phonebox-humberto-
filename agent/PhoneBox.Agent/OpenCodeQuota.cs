using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// OpenCode's own usage-limits endpoint, read from the local background service (the same one PhoneBox already uses
/// for sessions and approvals). It reports the OpenCode Go allowance and the Console budgets of the signed-in
/// workspace. A workspace without a Go subscription simply has no <c>go</c> object and no budgets: that is still a
/// useful "connected" card, not an error. No token is stored, refreshed or logged here; the service owns the sign-in.
/// </summary>
internal static class OpenCodeQuota
{
    internal const string Endpoint = "/api/experimental/usage/limits";
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);

    private static readonly object HttpLock = new();
    private static HttpMessageHandler? _handlerUsed;
    private static HttpClient? _http;

    /// <summary>For tests: a fake handler instead of the network, set before the first read.</summary>
    internal static HttpMessageHandler? HttpHandler { get; set; }

    private static HttpClient Http
    {
        get
        {
            lock (HttpLock)
            {
                if (_http is null || !ReferenceEquals(_handlerUsed, HttpHandler))
                {
                    _http?.Dispose();
                    _handlerUsed = HttpHandler;
                    _http = new HttpClient(_handlerUsed ?? new HttpClientHandler()) { Timeout = Timeout };
                    _http.DefaultRequestHeaders.UserAgent.ParseAdd("PhoneBox/" + AppPaths.Version);
                }
                return _http;
            }
        }
    }

    /// <summary>
    /// The first service with measured limits wins. A service that answers without limits still produces a presence
    /// card, so OpenCode appears in AI quotas even while this computer has no Go subscription or Console budget.
    /// </summary>
    internal static async Task<QuotaProvider> ReadAsync(IEnumerable<OpenCodeApprovals.ServiceInfo> services,
        long now, CancellationToken ct)
    {
        QuotaProvider? connected = null;
        Exception? last = null;
        foreach (var service in services)
        {
            try
            {
                var provider = await ReadServiceAsync(Http, service, now, ct);
                if (provider.Limits.Count > 0) return provider;
                connected ??= provider;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or JsonException
                or OperationCanceledException)
            {
                last = ex; // a service that stopped since the scan must not erase the other one's card
            }
        }
        if (connected is not null) return connected;
        return new QuotaProvider("opencode", "OpenCode", "OpenCode", [], null, now,
            last is null ? "OpenCode service is not running" : "Could not read OpenCode usage limits",
            Source: "opencode-service");
    }

    internal static async Task<QuotaProvider> ReadServiceAsync(HttpClient http, OpenCodeApprovals.ServiceInfo service,
        long now, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, service.Url.TrimEnd('/') + Endpoint);
        // The password is only put in the header; it is never written to a log or to a card.
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"opencode:{service.Password}")));
        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"OpenCode limits returned HTTP {(int)response.StatusCode}");

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return Parse(doc.RootElement, now);
    }

    /// <summary>Parses the official UsageLimits.Info envelope. Kept separate so it can be tested without HTTP.</summary>
    internal static QuotaProvider Parse(JsonElement root, long now)
    {
        var data = Prop(root, "data");
        var workspace = Prop(data, "workspace");
        // The card label is the product, never a workspace name or a loopback host such as "localhost".
        var plan = "OpenCode";

        var limits = new List<QuotaLimit>();
        var go = Prop(data, "go");
        foreach (var (key, label, window) in new[]
                 {
                     ("rolling", "5-hour", 5 * 3600L),
                     ("weekly", "Weekly", 7 * 86400L),
                     ("monthly", "Monthly", 30 * 86400L),
                 })
        {
            var meter = Prop(go, key);
            if (meter.ValueKind != JsonValueKind.Object) continue;
            var percent = Num(meter, "percent") ?? Num(Prop(meter, "usage"), "percent");
            if (percent is null) continue;
            percent = Math.Clamp(percent.Value, 0, 100);
            var limited = Prop(meter, "limited").ValueKind == JsonValueKind.True || percent >= 100;
            limits.Add(new QuotaLimit(label, percent.Value, Millis(Prop(meter, "resetsAt")), window,
                limited || percent >= 95 ? "critical" : percent >= 80 ? "warning" : "normal"));
        }

        var budgets = Prop(data, "budgets");
        if (budgets.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var budget in budgets.EnumerateArray())
            {
                if (budget.ValueKind != JsonValueKind.Object) continue;
                var limit = Num(budget, "limit");
                var spent = Num(budget, "spent") ?? Num(budget, "spentDollars") ?? 0;
                var percent = limit is > 0 ? Math.Clamp(spent / limit.Value * 100, 0, 100) : 0;
                var label = BudgetLabel(budget, ++index);
                limits.Add(new QuotaLimit(label, percent, Millis(Prop(budget, "resetsAt")), null,
                    percent >= 95 ? "critical" : percent >= 80 ? "warning" : "normal"));
            }
        }

        string? extra = null;
        if (limits.Count == 0)
            extra = workspace.ValueKind == JsonValueKind.Object
                ? "Connected · no Go limits or active budgets"
                : "Connected · no active workspace";

        return new QuotaProvider("opencode", "OpenCode", plan, limits, extra, now, null, Source: "opencode-service");
    }

    private static string BudgetLabel(JsonElement budget, int index)
    {
        var models = Prop(budget, "models");
        if (models.ValueKind == JsonValueKind.Array)
        {
            var first = models.EnumerateArray().FirstOrDefault();
            var model = Text(first, "name") ?? Text(first, "modelID");
            if (!string.IsNullOrWhiteSpace(model)) return $"Budget · {model}";
        }
        var scope = Text(budget, "coverage") ?? Text(budget, "scope");
        return string.IsNullOrWhiteSpace(scope) ? $"Budget {index}" : $"Budget · {scope}";
    }

    private static JsonElement Prop(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var value) ? value : default;

    private static string? Text(JsonElement e, string name) =>
        Prop(e, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static double? Num(JsonElement e, string name) =>
        Prop(e, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var number)
        && double.IsFinite(number) ? number : null;

    private static long? Millis(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var ms) && ms is > 0 and < 253402300799000)
            return ms;
        if (value.ValueKind != JsonValueKind.String) return null;
        return DateTimeOffset.TryParse(value.GetString(), out var at) ? at.ToUnixTimeMilliseconds() : null;
    }
}
