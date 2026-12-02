using System.Diagnostics;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// The non-secret part of a CLI sign-in check. Only the booleans/labels the CLI prints are kept: no token, key or
/// credential path is read, stored or sent to the phone.
/// </summary>
internal sealed record CliAuthPresence(string Tool, bool LoggedIn, string? AuthMethod, string? ApiProvider, string? ApiKeySource)
{
    /// <summary>A short label for the card (the provider the CLI uses when it gives one).</summary>
    internal string Plan => Clean(ApiProvider) ?? Clean(AuthMethod) ?? "Connected";

    /// <summary>What can honestly be said without a quota endpoint: the sign-in exists, but not its percentage.</summary>
    internal string Detail
    {
        get
        {
            var bits = new List<string>();
            if (Clean(AuthMethod) is { } method) bits.Add(method);
            if (Clean(ApiKeySource) is { } source && source != "none") bits.Add(source);
            return bits.Count == 0 ? "Signed in through the CLI · quota not exposed" : "Signed in through the CLI · " + string.Join(" · ", bits);
        }
    }

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim() is { Length: > 40 } longValue ? longValue[..40] : value.Trim();
}

/// <summary>
/// Reads `claude auth status --json` / `openclaude auth status --json`. Neither CLI exposes usage numbers on this
/// computer, so a successful answer becomes a presence card, never an invented percentage. The subprocess is bounded
/// and its stdout is parsed in memory; nothing from it is logged.
/// </summary>
internal static class CliAuthStatus
{
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);

    /// <summary>For tests: a fake runner returning a CLI result, instead of starting a process.</summary>
    internal static async Task<CliAuthPresence?> ReadAsync(string tool, CancellationToken ct,
        Func<string, CancellationToken, Task<ToolProcess.Result?>>? runner = null)
    {
        try
        {
            var result = await (runner ?? RunDefault)(tool, ct);
            if (result is null || result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.Output)) return null;
            using var doc = JsonDocument.Parse(result.Output);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var loggedIn = Prop(root, "loggedIn").ValueKind is JsonValueKind.True
                || Prop(root, "authenticated").ValueKind is JsonValueKind.True;
            if (!loggedIn) return null;
            return new CliAuthPresence(tool, true, Str(root, "authMethod"), Str(root, "apiProvider"), Str(root, "apiKeySource"));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or TimeoutException
            or ArgumentException or System.ComponentModel.Win32Exception)
        {
            return null; // a missing or broken CLI must not break the other quota providers
        }
    }

    private static async Task<ToolProcess.Result?> RunDefault(string tool, CancellationToken ct)
    {
        var path = Find(tool);
        if (path is null) return null;
        var psi = new ProcessStartInfo();
        if (OperatingSystem.IsWindows() && path.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
            || OperatingSystem.IsWindows() && path.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
        {
            // CreateProcess cannot launch a .cmd directly with UseShellExecute=false; cmd.exe can, and the command
            // line is fixed (tool name + two fixed arguments), so nothing from the CLI output reaches a shell.
            psi.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            psi.ArgumentList.Add("/d");
            psi.ArgumentList.Add("/c");
            // ArgumentList quotes each entry itself; adding quotes here makes cmd.exe see literal \" and fail.
            psi.ArgumentList.Add(path);
            psi.ArgumentList.Add("auth");
            psi.ArgumentList.Add("status");
            psi.ArgumentList.Add("--json");
        }
        else
        {
            psi.FileName = path;
            psi.ArgumentList.Add("auth");
            psi.ArgumentList.Add("status");
            psi.ArgumentList.Add("--json");
        }
        return await ToolProcess.RunAsync(psi, Timeout, ct);
    }

    /// <summary>Full path of a CLI, including Windows' .cmd shims (which <see cref="ToolProcess.Find"/> skips).</summary>
    internal static string? Find(string tool)
    {
        var names = OperatingSystem.IsWindows()
            ? new[] { tool + ".cmd", tool + ".bat", tool + ".exe", tool }
            : new[] { tool };
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Concat(OperatingSystem.IsWindows() ? [] : new[] { "/opt/homebrew/bin", "/usr/local/bin", "/usr/bin" });
        if (OperatingSystem.IsWindows())
        {
            // Services and scheduled tasks do not always inherit the user's npm shims directory.
            var npm = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm");
            if (!string.IsNullOrWhiteSpace(npm)) dirs = dirs.Append(npm);
        }
        return dirs.SelectMany(d => names.Select(n => Path.Combine(d.Trim('"', ' '), n))).FirstOrDefault(File.Exists);
    }

    private static JsonElement Prop(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var value) ? value : default;

    private static string? Str(JsonElement e, string name) =>
        Prop(e, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
}
