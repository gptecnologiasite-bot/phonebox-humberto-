using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace PhoneBox.Agent;

public sealed record GhPr(string Repo, int Number, string Title, string? Author, bool Draft, string? Review, string? Ci, long Updated);

public sealed record GhRepo(string NameWithOwner, bool IsPrivate, string? Url, long UpdatedAt);

public sealed record GhSnapshot(string? User, int Notifications, IReadOnlyList<GhPr> ReviewRequests, IReadOnlyList<GhPr> MyPrs,
    IReadOnlyList<GhRepo> Repos, long? UpdatedAt, string? Error);

/// <summary>One real item in the GitHub activity feed: a notification or a repository commit.</summary>
public sealed record GhActivityItem(string Repo, string Title, string? Reason, bool Unread, string? Url, long Updated, string? Kind);

public sealed record GhActivity(IReadOnlyList<GhActivityItem> Notifications, IReadOnlyList<GhActivityItem> Commits,
    long? UpdatedAt, string? Error);

/// <summary>Collects a pull request and notification summary through the GitHub CLI (gh) every 3 minutes.</summary>
public sealed class GitHubMonitor(ILogger<GitHubMonitor> log, ConfigStore? cfg = null) : BackgroundService
{
    private const string Query = """
        query {
          viewer {
            login
            pullRequests(states: OPEN, first: 8, orderBy: {field: UPDATED_AT, direction: DESC}) {
              nodes {
                number title isDraft reviewDecision updatedAt
                repository { nameWithOwner }
                commits(last: 1) { nodes { commit { statusCheckRollup { state } } } }
              }
            }
          }
          search(query: "is:pr is:open archived:false review-requested:@me", type: ISSUE, first: 8) {
            nodes {
              ... on PullRequest { number title isDraft updatedAt author { login } repository { nameWithOwner } }
            }
          }
        }
        """;

    private volatile GhSnapshot? _snap;
    private volatile GhActivity? _activity;
    public GhSnapshot? Snapshot() => _snap;
    public GhActivity? Activity() => _activity;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Delay(3000, ct);
        while (!ct.IsCancellationRequested)
        {
            try { _snap = await Fetch(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                log.LogDebug("github: {Msg}", ex.Message);
                _snap = (_snap ?? new GhSnapshot(null, 0, [], [], [], null, null)) with { Error = ex.Message };
            }
            try { _activity = await FetchActivity(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                log.LogDebug("github activity: {Msg}", ex.Message);
                _activity = new GhActivity([], [], null, ex.Message);
            }
            await Wake.Delay(TimeSpan.FromMinutes(3), ct);
        }
    }

    private static async Task<GhSnapshot> Fetch(CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(await Gh(["api", "graphql", "-f", "query=" + Query], ct));
        var data = doc.RootElement.GetProperty("data");
        var viewer = data.GetProperty("viewer");

        var mine = viewer.GetProperty("pullRequests").GetProperty("nodes").EnumerateArray().Select(n =>
        {
            string? ci = null;
            var commits = n.GetProperty("commits").GetProperty("nodes");
            if (commits.GetArrayLength() > 0 && commits[0].GetProperty("commit").GetProperty("statusCheckRollup") is { ValueKind: JsonValueKind.Object } r)
                ci = r.GetProperty("state").GetString();
            return Pr(n, null, ci, Str(n, "reviewDecision"));
        }).ToList();

        var reviews = data.GetProperty("search").GetProperty("nodes").EnumerateArray()
            .Where(n => n.TryGetProperty("number", out _))
            .Select(n => Pr(n, n.TryGetProperty("author", out var a) && a.ValueKind == JsonValueKind.Object ? Str(a, "login") : null, null, null))
            .ToList();

        var notifications = 0;
        try
        {
            using var nd = JsonDocument.Parse(await Gh(["api", "notifications?per_page=50"], ct));
            notifications = nd.RootElement.GetArrayLength();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { }

        var repos = new List<GhRepo>();
        try
        {
            using var rd = JsonDocument.Parse(await Gh(["api", "user/repos?per_page=100&sort=updated&affiliation=owner,collaborator,organization_member"], ct));
            foreach (var repo in rd.RootElement.EnumerateArray())
            {
                var name = Str(repo, "full_name");
                if (string.IsNullOrWhiteSpace(name)) continue;
                var updated = DateTimeOffset.TryParse(Str(repo, "updated_at"), out var u) ? u.ToUnixTimeMilliseconds() : 0;
                repos.Add(new GhRepo(name, repo.TryGetProperty("private", out var p) && p.ValueKind == JsonValueKind.True, Str(repo, "html_url"), updated));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { }

        return new GhSnapshot(Str(viewer, "login"), notifications, reviews, mine, repos, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), null);
    }

    private async Task<GhActivity> FetchActivity(CancellationToken ct)
    {
        var notes = new List<GhActivityItem>();
        try
        {
            using var nd = JsonDocument.Parse(await Gh(["api", "notifications?per_page=12"], ct));
            foreach (var n in nd.RootElement.EnumerateArray())
            {
                var repo = n.TryGetProperty("repository", out var r) && r.ValueKind == JsonValueKind.Object ? Str(r, "full_name") : null;
                var subject = n.TryGetProperty("subject", out var s) && s.ValueKind == JsonValueKind.Object ? s : default;
                string? title = subject.ValueKind == JsonValueKind.Object ? Str(subject, "title") : null;
                string? url = subject.ValueKind == JsonValueKind.Object ? Str(subject, "url") : null;
                long updated = 0;
                var stamp = Str(n, "updated_at");
                if (DateTimeOffset.TryParse(stamp, out var d)) updated = d.ToUnixTimeMilliseconds();
                notes.Add(new GhActivityItem(repo ?? "", title ?? "", Str(n, "reason"),
                    n.TryGetProperty("unread", out var u) && u.ValueKind == JsonValueKind.True,
                    url, updated, "notification"));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { }

        var commits = new List<GhActivityItem>();
        string? error = null;
        var repoName = cfg?.Get().Updates.Repo ?? "ersinkoc/phonebox";
        try
        {
            using var cd = JsonDocument.Parse(await Gh(["api", $"repos/{repoName}/commits?per_page=6"], ct));
            foreach (var c in cd.RootElement.EnumerateArray())
            {
                var sha = Str(c, "sha") ?? "";
                var commit = c.TryGetProperty("commit", out var cc) && cc.ValueKind == JsonValueKind.Object ? cc : default;
                var msg = commit.ValueKind == JsonValueKind.Object ? Str(commit, "message") : null;
                string? who = null;
                long updated = 0;
                if (commit.ValueKind == JsonValueKind.Object && commit.TryGetProperty("author", out var a) && a.ValueKind == JsonValueKind.Object)
                {
                    who = Str(a, "name");
                    if (DateTimeOffset.TryParse(Str(a, "date"), out var ad)) updated = ad.ToUnixTimeMilliseconds();
                }
                commits.Add(new GhActivityItem(repoName, (msg ?? "").Split('\n')[0], who, false,
                    $"https://github.com/{repoName}/commit/{sha}", updated, "commit"));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { error = ex.Message; }

        return new GhActivity(notes, commits, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), error);
    }

    private static GhPr Pr(JsonElement n, string? author, string? ci, string? review) => new(
        n.GetProperty("repository").GetProperty("nameWithOwner").GetString() ?? "",
        n.GetProperty("number").GetInt32(),
        Str(n, "title") ?? "",
        author,
        n.TryGetProperty("isDraft", out var d) && d.ValueKind == JsonValueKind.True,
        review, ci,
        DateTimeOffset.TryParse(Str(n, "updatedAt"), out var u) ? u.ToUnixTimeMilliseconds() : 0);

    internal static Task<string> Gh(string[] args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("gh")
        {
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return RunGh(psi, ct);
    }

    internal static async Task<string> RunGh(ProcessStartInfo psi, CancellationToken ct)
    {
        var result = await ToolProcess.RunAsync(psi, TimeSpan.FromSeconds(20), ct);
        if (result.ExitCode != 0) throw new InvalidOperationException("gh: " + result.Error.Trim().Split('\n')[0]);
        return result.Output;
    }

    private static string? Str(JsonElement e, string p) => e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
