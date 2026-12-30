using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using ZandFuse.Core.Links;
using ZandFuse.Core.Routing;

namespace ZandFuse.Core.Downloads;

/// <param name="Sha256">Checksum GitHub computed for the installer. Nothing is started unless the file matches it.</param>
public sealed record NewVersion(Version Version, string Notes, Uri Installer, long Size, string Sha256, Uri Page);

/// <summary>
/// Finds and fetches new versions from the project's GitHub releases. Every request is tried the way Windows would
/// send it first (that respects a VPN or proxy), then over each connection by itself.
/// </summary>
public sealed class Updates(LinkMonitor links, Func<RoutingConfig> config, string folder, Uri feed, Func<string, long>? monthlyUse = null)
{
    public const string InstallerName = "ZandFuse-Setup.exe";
    private const int MostNotes = 6000;
    /// <summary>How long no data may arrive before the ordinary way is tried.</summary>
    internal TimeSpan Patience = TimeSpan.FromSeconds(30);

    /// <summary>Set when the app is built; see Directory.Build.props.</summary>
    public static readonly Uri? DefaultFeed = Uri.TryCreate(typeof(Updates).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "UpdateFeed")?.Value, UriKind.Absolute, out var u) ? u : null;

    public static readonly Version Current = Short(typeof(Updates).Assembly.GetName().Version!);

    private static Version Short(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));

    /// <summary>The newest version, or null when this one is up to date.</summary>
    /// <exception cref="DownloadException">With a sentence for the person.</exception>
    public async Task<NewVersion?> CheckAsync(CancellationToken ct, Version? current = null)
    {
        var (status, text) = await ReadAsync(ct).ConfigureAwait(false);
        if (status == HttpStatusCode.NotFound) return null; // nothing published yet
        if (status is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests) throw new DownloadException("GitHub is limiting requests from this connection. Try again in an hour.");
        if (status != HttpStatusCode.OK) throw new DownloadException($"GitHub answered with an error ({(int)status}). Try again later.");
        var found = Parse(text, feed);
        return found is not null && found.Version > (current ?? Current) ? found : null;
    }

    /// <summary>Null when the release has no installer that can be checked.</summary>
    internal static NewVersion? Parse(string json, Uri feed)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (r.GetProperty("draft").GetBoolean() || r.GetProperty("prerelease").GetBoolean()) return null;
            if (!Version.TryParse(r.GetProperty("tag_name").GetString()?.TrimStart('v', 'V'), out var version)) return null;
            foreach (var a in r.GetProperty("assets").EnumerateArray())
            {
                if (a.GetProperty("name").GetString() != InstallerName) continue;
                string digest = a.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString()! : "";
                if (!digest.StartsWith("sha256:", StringComparison.Ordinal) || digest.Length != 71 || !digest.AsSpan(7).ContainsOnlyHex()) return null;
                var installer = new Uri(a.GetProperty("browser_download_url").GetString()!);
                var page = new Uri(r.GetProperty("html_url").GetString()!);
                // Only this project's own files. A test feed on this PC may point to this PC.
                if (!Trusted(installer, page, feed)) return null;
                string notes = r.TryGetProperty("body", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString()! : "";
                return new NewVersion(Short(version), notes.Length > MostNotes ? notes[..MostNotes] + "..." : notes, installer, a.GetProperty("size").GetInt64(), digest[7..].ToLowerInvariant(), page);
            }
            return null;
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or UriFormatException) { throw new DownloadException("GitHub sent an answer that could not be read. Try again later.", e); }
    }

    /// <summary>
    /// The feed names the project by its number (/repositories/123/...) or by its name (/repos/owner/name/...).
    /// GitHub answers a number only for that one project, so the page in the answer tells its present name.
    /// Either way the page and the installer must both belong to the project.
    /// </summary>
    private static bool Trusted(Uri installer, Uri page, Uri feed)
    {
        if (feed.IsLoopback) return installer.IsLoopback && page.IsLoopback;
        string[] from = Parts(feed), shown = Parts(page);
        string? project = from is ["repos", var owner, var name, ..] ? $"/{owner}/{name}" : from is ["repositories", _, ..] && shown.Length > 2 ? $"/{shown[0]}/{shown[1]}" : null;
        return project is not null && Ours(page) && Ours(installer);

        static string[] Parts(Uri u) => u.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        bool Ours(Uri u) => u.Scheme == Uri.UriSchemeHttps && u.Host == "github.com" && u.IsDefaultPort && u.AbsolutePath.StartsWith(project + "/releases/", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<(HttpStatusCode, string)> ReadAsync(CancellationToken ct)
    {
        const long most = 4_000_000;
        Exception? last = null;
        try
        {
            using var http = Plain();
            http.Timeout = TimeSpan.FromSeconds(20);
            http.MaxResponseContentBufferSize = most;
            using var r = await http.GetAsync(feed, ct).ConfigureAwait(false);
            return (r.StatusCode, await r.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        }
        catch (Exception e) when (e is HttpRequestException or IOException || (e is OperationCanceledException && !ct.IsCancellationRequested)) { last = e; }

        using var bound = new LinkHttp();
        foreach (var link in LinkPool.Usable(links.States, config(), monthlyUse))
            try
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                stop.CancelAfter(TimeSpan.FromSeconds(20));
                var (r, _) = await bound.GetAsync(link.Link, feed, feed, null, null, null, stop.Token).ConfigureAwait(false);
                using (r)
                {
                    await r.Content.LoadIntoBufferAsync(most, stop.Token).ConfigureAwait(false);
                    return (r.StatusCode, await r.Content.ReadAsStringAsync(stop.Token).ConfigureAwait(false));
                }
            }
            catch (Exception e) when (e is HttpRequestException or IOException or System.Net.Sockets.SocketException || (e is OperationCanceledException && !ct.IsCancellationRequested)) { last = e; }
        throw new DownloadException("GitHub could not be reached. Check your internet or VPN and try again.", last);
    }

    private static HttpClient Plain()
    {
        var http = new HttpClient();
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", LinkHttp.UserAgent);
        return http;
    }

    /// <summary>
    /// Fetches the installer over all connections, or the ordinary way if that fails, and checks it.
    /// A half finished file is picked up where it stopped.
    /// </summary>
    public async Task<string> FetchAsync(NewVersion v, IProgress<double>? progress, CancellationToken ct)
    {
        string own = Path.Combine(folder, v.Version.ToString()), file = Path.Combine(own, InstallerName);
        Directory.CreateDirectory(own);
        if (await MatchesAsync(file, v.Sha256, ct).ConfigureAwait(false)) return file;
        File.Delete(file);

        string? problem = null;
        await using (var engine = new DownloadManager(links, config, new DownloadSettings { Folder = own, SortIntoFolders = false, MaxActive = 1 }, Path.Combine(own, "download.json"), monthlyUse))
        {
            var item = engine.Items.FirstOrDefault(i => i.Url == v.Installer.AbsoluteUri && string.Equals(i.ExpectedSha256, v.Sha256, StringComparison.OrdinalIgnoreCase) && i.FileName == InstallerName);
            if (item is null)
            {
                foreach (var other in engine.Items) await engine.RemoveAsync(other, false).ConfigureAwait(false);
                item = engine.Add(new NewDownload { Url = v.Installer.AbsoluteUri, FileName = InstallerName, Folder = own, Sha256 = v.Sha256 });
            }
            else engine.Resume(item);
            long since = Environment.TickCount64, seen = -1;
            while (item.State is not (DownloadState.Completed or DownloadState.Failed))
            {
                await Task.Delay(200, ct).ConfigureAwait(false);
                if (item.Downloaded != seen) (seen, since) = (item.Downloaded, Environment.TickCount64);
                if (v.Size > 0) progress?.Report(Math.Min(1, (double)item.Downloaded / v.Size));
                // The connections may all be blocked while a VPN or proxy works.
                if (Environment.TickCount64 - since > Patience.TotalMilliseconds && item.State != DownloadState.Verifying) break;
            }
            if (item.State != DownloadState.Completed) problem = item.Error ?? "No data arrived.";
            await engine.RemoveAsync(item, false).ConfigureAwait(false);
        }
        if (problem is null && await MatchesAsync(file, v.Sha256, ct).ConfigureAwait(false))
        {
            // The engine marks files as coming from the internet, and Windows would ask a second time before its own prompt.
            // This one is ours, checked against the published checksum, and started by the person's click.
            File.Delete(file + ":Zone.Identifier");
            return file;
        }

        File.Delete(file);
        string part = file + ".part";
        try
        {
            using var http = Plain();
            http.Timeout = Timeout.InfiniteTimeSpan;
            using var r = await http.GetAsync(v.Installer, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            r.EnsureSuccessStatusCode();
            await using (var from = await r.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var to = File.Create(part))
            {
                var buffer = new byte[128 * 1024];
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                for (long done = 0; ;)
                {
                    stop.CancelAfter(TimeSpan.FromSeconds(30));
                    int n = await from.ReadAsync(buffer, stop.Token).ConfigureAwait(false);
                    if (n == 0) break;
                    done += n;
                    if (done > v.Size) throw new DownloadException("The update is larger than announced, so it was not used.");
                    await to.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                    progress?.Report((double)done / v.Size);
                }
            }
            if (!await MatchesAsync(part, v.Sha256, ct).ConfigureAwait(false)) throw new DownloadException("The update did not arrive intact, so it was not used. Try again.");
            File.Move(part, file, true);
            return file;
        }
        catch (Exception e) when (e is HttpRequestException or IOException || (e is OperationCanceledException && !ct.IsCancellationRequested)) { throw new DownloadException("The update could not be downloaded. " + (problem ?? "Check your internet or VPN and try again."), e); }
        finally { try { File.Delete(part); } catch (IOException) { } }
    }

    private static async Task<bool> MatchesAsync(string file, string sha256, CancellationToken ct)
    {
        if (!File.Exists(file)) return false;
        await using var s = File.OpenRead(file);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(s, ct).ConfigureAwait(false)) == sha256;
    }

    /// <summary>Checks the file once more and keeps it from being swapped while <paramref name="start"/> runs.</summary>
    public static async Task StartCheckedAsync(string file, string sha256, Action start)
    {
        await using var hold = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (Convert.ToHexStringLower(await SHA256.HashDataAsync(hold).ConfigureAwait(false)) != sha256) throw new DownloadException("The update was changed after it was downloaded, so it was not started.");
        start();
    }

    /// <summary>Removes what earlier updates left behind.</summary>
    public void CleanUp()
    {
        if (!Directory.Exists(folder)) return;
        foreach (string d in Directory.GetDirectories(folder))
            if (Version.TryParse(Path.GetFileName(d), out var v) && Short(v) <= Current)
                try { Directory.Delete(d, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

file static class Hex
{
    public static bool ContainsOnlyHex(this ReadOnlySpan<char> s) { foreach (char c in s) if (!char.IsAsciiHexDigit(c)) return false; return true; }
}
