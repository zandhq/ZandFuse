using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using ZandFuse.Core.Downloads;
using ZandFuse.Core.Links;
using ZandFuse.Core.Routing;
using ZandFuse.Tests;

// Each test is a static method on Tests; they run side by side. Pass a name fragment to filter.
var chosen = typeof(Tests).GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.DeclaredOnly).Where(m => args.Length == 0 || args.Any(a => m.Name.Contains(a, StringComparison.OrdinalIgnoreCase))).ToList();
int failed = 0;
var total = Stopwatch.StartNew();
await Parallel.ForEachAsync(chosen, new ParallelOptions { MaxDegreeOfParallelism = 6 }, async (test, _) =>
{
    var clock = Stopwatch.StartNew();
    string result = "PASS";
    try { if (test.Invoke(null, null) is Task t) await t; }
    catch (Exception e) { Interlocked.Increment(ref failed); var x = e is TargetInvocationException { InnerException: { } inner } ? inner : e; result = "FAIL  " + (x is CheckFailed ? x.Message : x.ToString()); }
    lock (chosen) Console.WriteLine($"{clock.Elapsed.TotalSeconds,5:F1}s  {test.Name,-46} {result}");
});
Console.WriteLine($"{chosen.Count - failed}/{chosen.Count} passed in {total.Elapsed.TotalSeconds:F1}s");
return failed;

internal sealed class CheckFailed(string m) : Exception(m);

internal static class Tests
{
    private static void Check(bool ok, string message) { if (!ok) throw new CheckFailed(message); }
    private static string Hash(byte[] b) => Convert.ToHexString(SHA256.HashData(b));
    private static async Task Same(TestServer s, DownloadItem i) => Check(Hash(await File.ReadAllBytesAsync(i.FinalPath)) == Hash(s.Data), "file content differs");

    // ------------------------------------------------------------ pure logic

    public static void Segments_cover_every_byte_exactly_once()
    {
        for (int seed = 0; seed < 200; seed++)
        {
            var random = new Random(seed);
            long size = random.NextInt64(1, 300_000_000);
            var map = new SegmentMap(size);
            var written = new List<(long from, long to)>();
            var workers = Enumerable.Range(0, random.Next(1, 12)).Select(i => (speed: random.NextDouble() * 5e7 + 1e4, segment: (SegmentMap.Segment?)null)).ToArray();
            int guard = 0;
            while (!map.Finished)
            {
                Check(++guard < 3_000_000, $"seed {seed}: never finishes");
                int w = random.Next(workers.Length);
                workers[w].segment ??= map.Take("x", workers[w].speed);
                if (workers[w].segment is not { } s) continue;
                s.Speed = workers[w].speed;
                int n = map.Reserve(s, (int)(workers[w].speed / 20) + 1);
                long at = s.Start;
                if (random.Next(10) == 0) for (int k = 0; k < 3; k++) { int o = random.Next(workers.Length); workers[o].segment ??= map.Take("x", workers[o].speed); } // take-overs while a write is in flight
                written.Add((at, at + n));
                if (map.Commit(s, n)) workers[w].segment = null;
                else if (random.Next(200) == 0) { map.Return(s); workers[w].segment = null; }
            }
            written.Sort();
            long position = 0;
            foreach (var (from, to) in written) { Check(from == position || from == to, $"seed {seed}: gap or overlap at {position} vs {from}"); position = Math.Max(position, to); }
            Check(position == size && map.Done == size && map.Missing().Count == 0, $"seed {seed}: wrong total");
        }
    }

    public static void File_names_are_safe()
    {
        Check(FileNames.Clean(@"..\..\Windows\System32\evil.dll") == "evil.dll", "path escape");
        Check(FileNames.Clean("../../../etc/passwd") == "passwd", "path escape 2");
        Check(FileNames.Clean("a<b>:c|?.txt") == "abc.txt", FileNames.Clean("a<b>:c|?.txt"));
        Check(FileNames.Clean("CON.txt") == "_CON.txt", "reserved");
        Check(FileNames.Clean("..") == "download" && FileNames.Clean("") == "download", "dots");
        Check(FileNames.Clean("photo\u202Egpj.exe") == "photogpj.exe", "direction override");
        Check(FileNames.Clean("name. . ") == "name", "trailing dots");
        Check(FileNames.Clean(new string('x', 400) + ".zip") is { Length: 150 } l && l.EndsWith(".zip"), "long");
        Check(FileNames.From(null, new Uri("https://x.y/a/My%20File.zip?token=1"), new Uri("https://x.y/dl")) == "My File.zip", "url name");
    }

    public static void App_rules_survive_updates()
    {
        Check(AppIdentity.Key(@"C:\Users\me\AppData\Local\Discord\app-1.0.9001\Discord.exe") == AppIdentity.Key(@"C:\Users\me\AppData\Local\Discord\app-1.0.9187\Discord.exe"), "discord");
        Check(AppIdentity.Key(@"C:\Program Files\WindowsApps\SpotifyAB.SpotifyMusic_1.2.3.0_x64__zpdnekdrzrea0\Spotify.exe") == AppIdentity.Key(@"C:\Program Files\WindowsApps\SpotifyAB.SpotifyMusic_1.9.0.0_x64__zpdnekdrzrea0\Spotify.exe"), "store");
        Check(AppIdentity.Key(@"C:\A\one.exe") != AppIdentity.Key(@"C:\A\two.exe"), "different apps");
        Check(AppIdentity.Key(@"C:\Python313\python.exe") != AppIdentity.Key(@"C:\Python312\python.exe"), "plain numbers are not versions");
    }

    public static void Destinations_keep_their_line()
    {
        string[] two = ["a", "b"], three = ["a", "b", "c"];
        int moved = 0, wrong = 0;
        for (int i = 0; i < 2000; i++)
        {
            string before = StableChoice.Pick(i.ToString(), two, x => x, _ => 1), after = StableChoice.Pick(i.ToString(), three, x => x, _ => 1);
            if (before != after) { moved++; if (after != "c") wrong++; }
        }
        Check(wrong == 0 && moved is > 500 and < 850, $"moved={moved} wrong={wrong}");
    }

    public static void Link_roles_and_limits_are_respected()
    {
        using var m = new LinkMonitor(() => [Rig.Fake(0), Rig.Fake(1), Rig.Fake(2)], probe: false);
        string a = Rig.Fake(0).Id, b = Rig.Fake(1).Id, c = Rig.Fake(2).Id;
        var config = new RoutingConfig { Links = [new() { Id = b, Role = LinkRole.Backup }, new() { Id = c, Role = LinkRole.Off }] };
        Check(string.Join(',', LinkPool.Usable(m.States, config).Select(s => s.Link.Id)) == a, "normal first");
        config = config with { Links = [new() { Id = a, MonthlyLimit = 100 }, .. config.Links] };
        Check(string.Join(',', LinkPool.Usable(m.States, config, id => id == a ? 100 : 0).Select(s => s.Link.Id)) == b, "backup takes over when the allowance is used up");
    }

    public static void Bad_configs_are_rejected()
    {
        void Bad(RoutingConfig c, string what) { try { c.Validate(); } catch (InvalidDataException) { return; } throw new CheckFailed("accepted: " + what); }
        Bad(new() { Apps = [new() { Path = "relative.exe" }] }, "relative path");
        Bad(new() { Apps = [new() { Path = @"\\server\share\x.exe" }] }, "network path");
        Bad(new() { Default = new() { Kind = TargetKind.Link, LinkId = "nope" } }, "bad link");
        Bad(new() { Links = [new() { Id = "x" }] }, "bad id");
        new RoutingConfig { Apps = [new() { Path = @"C:\a.exe", Target = RouteTarget.Combined }] }.Validate();
    }

    public static void Schedule_wraps_past_midnight()
    {
        var s = new DownloadSettings { UseSchedule = true, ScheduleFrom = new(23, 0, 0), ScheduleTo = new(6, 0, 0) };
        Check(s.ScheduleOpen(new(23, 30, 0)) && s.ScheduleOpen(new(2, 0, 0)) && !s.ScheduleOpen(new(12, 0, 0)), "night window");
    }

    // ------------------------------------------------------------ real downloads over simulated lines

    public static async Task Two_lines_add_up()
    {
        using var server = new TestServer(96_000_000);
        server["127.0.0.2"].Rate.BytesPerSecond = 8_000_000;
        server["127.0.0.3"].Rate.BytesPerSecond = 4_000_000;
        await using var rig = new Rig();
        var clock = Stopwatch.StartNew();
        var item = rig.Manager.Add(new NewDownload { Url = server.Url() });
        Check(await rig.WaitAsync(item) == DownloadState.Completed, item.State + " " + item.Error);
        double seconds = clock.Elapsed.TotalSeconds, speed = 96 / seconds;
        await Same(server, item);
        Check(speed > 10, $"only {speed:F1} MB/s; the lines are 8 + 4");
        double share = (double)item.LinkBytes[Rig.Fake(0).Id] / server.Data.Length;
        Check(share is > 0.55 and < 0.8, $"fast line carried {share:P0}");
        Check(server.TotalBytes < 96_000_000 * 1.08, $"wasted {server.TotalBytes - 96_000_000} bytes");
        Check(File.ReadAllText(item.FinalPath + ":Zone.Identifier").Contains("ZoneId=3"), "missing the from-the-internet mark");
        Console.WriteLine($"        8 + 4 MB/s lines gave {speed:F1} MB/s");
    }

    public static async Task A_very_slow_line_does_not_hold_up_the_end()
    {
        using var server = new TestServer(40_000_000);
        server["127.0.0.2"].Rate.BytesPerSecond = 10_000_000;
        server["127.0.0.3"].Rate.BytesPerSecond = 200_000;
        await using var rig = new Rig();
        var clock = Stopwatch.StartNew();
        var item = rig.Manager.Add(new NewDownload { Url = server.Url() });
        Check(await rig.WaitAsync(item) == DownloadState.Completed, item.State + " " + item.Error);
        await Same(server, item);
        Check(clock.Elapsed.TotalSeconds < 6.5, $"took {clock.Elapsed.TotalSeconds:F1}s, the fast line alone needs 4");
    }

    public static async Task Survives_losing_a_line_midway()
    {
        using var server = new TestServer(40_000_000);
        server["127.0.0.2"].Rate.BytesPerSecond = server["127.0.0.3"].Rate.BytesPerSecond = 6_000_000;
        await using var rig = new Rig();
        var item = rig.Manager.Add(new NewDownload { Url = server.Url() });
        while (item.Downloaded < 8_000_000) await Task.Delay(20);
        server["127.0.0.3"].Dead = true;
        rig.Present(0);
        Check(await rig.WaitAsync(item) == DownloadState.Completed, item.State + " " + item.Error);
        await Same(server, item);
    }

    public static async Task A_line_plugged_in_midway_joins()
    {
        using var server = new TestServer(40_000_000);
        server["127.0.0.2"].Rate.BytesPerSecond = 4_000_000;
        server["127.0.0.3"].Rate.BytesPerSecond = 12_000_000;
        await using var rig = new Rig(links: 1);
        var item = rig.Manager.Add(new NewDownload { Url = server.Url() });
        while (item.Downloaded < 3_000_000) await Task.Delay(20);
        rig.Present(0, 1);
        Check(await rig.WaitAsync(item) == DownloadState.Completed, item.State + " " + item.Error);
        await Same(server, item);
        Check(item.LinkBytes.GetValueOrDefault(Rig.Fake(1).Id) > 8_000_000, "the new line was not used");
    }

    public static async Task Waits_when_every_line_is_gone()
    {
        using var server = new TestServer(20_000_000);
        server["127.0.0.2"].Rate.BytesPerSecond = 5_000_000;
        await using var rig = new Rig(links: 1);
        var item = rig.Manager.Add(new NewDownload { Url = server.Url() });
        while (item.Downloaded < 2_000_000) await Task.Delay(20);
        rig.Present();
        await Task.Delay(1800);
        Check(item.State == DownloadState.WaitingForInternet, "state " + item.State);
        rig.Present(0);
        Check(await rig.WaitAsync(item) == DownloadState.Completed, item.State + " " + item.Error);
        await Same(server, item);
    }

    public static async Task Pause_and_app_restart_keep_the_progress()
    {
        using var server = new TestServer(40_000_000);
        server["127.0.0.2"].Rate.BytesPerSecond = server["127.0.0.3"].Rate.BytesPerSecond = 8_000_000;
        await using var rig = new Rig();
        var item = rig.Manager.Add(new NewDownload { Url = server.Url(), Headers = new() { ["Cookie"] = "secret=1" } });
        while (item.Downloaded < 12_000_000) await Task.Delay(20);
        rig.Manager.Pause(item);
        while (item.State != DownloadState.Paused) await Task.Delay(20);
        long had = item.Downloaded;
        await rig.RestartAsync();
        string saved = File.ReadAllText(Path.Combine(rig.Folder, "state", "downloads.json"));
        Check(!saved.Contains("secret"), "cookie stored in plain text");
        item = rig.Manager.Items.Single();
        Check(item.State == DownloadState.Paused && item.Downloaded == had && item.Headers["Cookie"] == "secret=1", $"after restart {item.State} {item.Downloaded} vs {had}");
        rig.Manager.Resume(item);
        await Task.Delay(600);
        await rig.RestartAsync(); // closing while running: must continue by itself
        item = rig.Manager.Items.Single();
        Check(await rig.WaitAsync(item) == DownloadState.Completed, item.State + " " + item.Error);
        await Same(server, item);
        Check(server.TotalBytes < 40_000_000 * 1.35, $"fetched {server.TotalBytes / 1e6:F0} MB for 40");
    }

    public static async Task Works_without_range_support()
    {
        using var server = new TestServer(5_000_000) { Ranges = false };
        await using var rig = new Rig();
        var item = rig.Manager.Add(new NewDownload { Url = server.Url() });
        Check(await rig.WaitAsync(item) == DownloadState.Completed, item.State + " " + item.Error);
        await Same(server, item);
        using var unknown = new TestServer(3_000_000) { Ranges = false, SendLength = false };
        item = rig.Manager.Add(new NewDownload { Url = unknown.Url() });
        Check(await rig.WaitAsync(item) == DownloadState.Completed, item.State + " " + item.Error);
        await Same(unknown, item);
    }

    public static async Task Backs_off_when_the_server_limits_connections()
    {
        using var server = new TestServer(20_000_000) { ConnectionLimit = 4 };
        server["127.0.0.2"].Rate.BytesPerSecond = server["127.0.0.3"].Rate.BytesPerSecond = 5_000_000;
        await using var rig = new Rig();
        var item = rig.Manager.Add(new NewDownload { Url = server.Url() });
        Check(await rig.WaitAsync(item) == DownloadState.Completed, item.State + " " + item.Error);
        await Same(server, item);
    }

    public static async Task Never_mixes_two_versions_of_a_file()
    {
        using var server = new TestServer(12_000_000);
        server["127.0.0.2"].Rate.BytesPerSecond = server["127.0.0.3"].Rate.BytesPerSecond = 6_000_000;
        server["127.0.0.3"].ETag = "\"other\"";
        await using var rig = new Rig();
        var item = rig.Manager.Add(new NewDownload { Url = server.Url(), Probe = new ProbeResult(new Uri(server.Url()), "a.bin", 12_000_000, true, "\"v1\"", null, null) });
        Check(await rig.WaitAsync(item) == DownloadState.Completed, item.State + " " + item.Error);
        await Same(server, item);
        Check(server["127.0.0.3"].Bytes < 1_000_000 && item.LinkNotes.ContainsKey(Rig.Fake(1).Id), "the odd line was used");
    }

    public static async Task Server_hiccups_are_retried()
    {
        using var server = new TestServer(8_000_000) { FailFirst = 0 };
        await using var rig = new Rig();
        var probe = await rig.Manager.ProbeAsync(server.Url(), null, default);
        server.FailFirst = 5;
        var item = rig.Manager.Add(new NewDownload { Url = server.Url(), Probe = probe });
        Check(await rig.WaitAsync(item) == DownloadState.Completed, item.State + " " + item.Error);
        await Same(server, item);
    }

    public static async Task Cookies_do_not_follow_redirects_to_other_sites()
    {
        using var target = new TestServer(12_000_000) { Disposition = "attachment; filename=\"../../r\u00e9sum\u00e9.pdf\"" };
        using var first = new TestServer(1) { RedirectTo = target.Url("/real", "localhost") };
        await using var rig = new Rig();
        var item = rig.Manager.Add(new NewDownload { Url = first.Url("/start"), Headers = new() { ["Cookie"] = "session=abc", ["Authorization"] = "Basic x" } });
        Check(await rig.WaitAsync(item) == DownloadState.Completed, item.State + " " + item.Error);
        await Same(target, item);
        Check(first.Requests.All(r => r.Contains("session=abc")), "the original site needs the cookie");
        Check(target.Requests.Count > 2 && !target.Requests.Any(r => r.Contains("session=abc") || r.Contains("Basic")), "cookie leaked: " + target.Requests.FirstOrDefault(r => r.Contains("session=abc")));
        var probe = await rig.Manager.ProbeAsync(first.Url("/start"), null, default);
        Check(probe.FileName == "r\u00e9sum\u00e9.pdf", "name " + probe.FileName);
    }

    public static async Task Checksums_are_enforced()
    {
        using var server = new TestServer(1_000_000);
        await using var rig = new Rig();
        var good = rig.Manager.Add(new NewDownload { Url = server.Url(), Sha256 = Hash(server.Data) });
        var bad = rig.Manager.Add(new NewDownload { Url = server.Url(), Sha256 = new string('0', 64) });
        Check(await rig.WaitAsync(good) == DownloadState.Completed, good.Error ?? "?");
        Check(await rig.WaitAsync(bad) == DownloadState.Failed && bad.Error!.Contains("checksum") && !File.Exists(bad.FinalPath), $"wrong checksum: {bad.State}, {bad.Error}, saved as {bad.FileName}");
    }

    private static string Release(string tag, string installer, string sha, long size, string page = "http://127.0.0.1/x", string name = "ZandFuse-Setup.exe", bool pre = false) =>
        $$"""{"tag_name":"{{tag}}","draft":false,"prerelease":{{(pre ? "true" : "false")}},"html_url":"{{page}}","body":"What is new","assets":[{"name":"other.zip","digest":null,"size":1,"browser_download_url":"{{installer}}"},{"name":"{{name}}","digest":{{(sha.Length == 0 ? "null" : $"\"sha256:{sha}\"")}},"size":{{size}},"browser_download_url":"{{installer}}"}]}""";

    public static void Only_trustworthy_updates_are_offered()
    {
        var feed = new Uri("https://api.github.com/repos/zand/ZandFuse/releases/latest");
        string sha = new('a', 64), page = "https://github.com/zand/ZandFuse/releases/tag/v1.2.0", good = "https://github.com/zand/ZandFuse/releases/download/v1.2.0/ZandFuse-Setup.exe";
        var ok = Updates.Parse(Release("v1.2.0", good, sha, 5, page), feed);
        Check(ok is { Size: 5, Notes: "What is new" } && ok.Version == new Version(1, 2, 0) && ok.Sha256 == sha, "a normal release is not read");
        Check(Updates.Parse(Release("v1.2", good, sha, 5, page), feed)?.Version == new Version(1, 2, 0), "short version numbers");
        (string why, string json)[] refused =
        [
            ("a test version", Release("v1.2.0", good, sha, 5, page, pre: true)),
            ("no checksum", Release("v1.2.0", good, "", 5, page)),
            ("a broken checksum", Release("v1.2.0", good, new string('z', 64), 5, page)),
            ("another site", Release("v1.2.0", "https://github.com.evil.example/zand/ZandFuse/releases/download/v1.2.0/ZandFuse-Setup.exe", sha, 5, page)),
            ("another project", Release("v1.2.0", "https://github.com/evil/ZandFuse/releases/download/v1.2.0/ZandFuse-Setup.exe", sha, 5, page)),
            ("a path that climbs out", Release("v1.2.0", "https://github.com/zand/ZandFuse/releases/../../../evil/x/ZandFuse-Setup.exe", sha, 5, page)),
            ("no encryption", Release("v1.2.0", good.Replace("https:", "http:"), sha, 5, page)),
            ("another page", Release("v1.2.0", good, sha, 5, "https://evil.example/")),
            ("this PC", Release("v1.2.0", "http://127.0.0.1/ZandFuse-Setup.exe", sha, 5, page)),
            ("no installer", Release("v1.2.0", good, sha, 5, page, name: "Something.exe")),
            ("a tag without a version", Release("nightly", good, sha, 5, page)),
        ];
        // The released app asks by number, so that a new owner name does not cut off installed copies.
        var byNumber = new Uri("https://api.github.com/repositories/123/releases/latest");
        Check(Updates.Parse(Release("v1.2.0", good, sha, 5, page), byNumber) is not null, "a normal release is not read by number");
        Check(Updates.Parse(Release("v1.2.0", good.Replace("/zand/", "/newname/"), sha, 5, page.Replace("/zand/", "/newname/")), byNumber) is not null, "a renamed owner cuts off updates");
        Check(Updates.Parse(Release("v1.2.0", good.Replace("/zand/", "/newname/"), sha, 5, page.Replace("/zand/", "/newname/")), feed) is null, "another owner was accepted by name");
        foreach (var from in new[] { feed, byNumber })
            foreach (var (why, json) in refused) Check(Updates.Parse(json, from) is null, "accepted " + why);
        foreach (string broken in new[] { "", "<html>", "[]", "{}", "{\"draft\":false}" })
            try { Updates.Parse(broken, feed); Check(false, "accepted: " + broken); } catch (DownloadException) { }
    }

    public static async Task An_update_arrives_intact_or_not_at_all()
    {
        using var files = new TestServer(3_000_000);
        await using var rig = new Rig();
        string sha = Hash(files.Data).ToLowerInvariant(), folder = Path.Combine(rig.Folder, "updates");
        async Task<(Updates, NewVersion?)> Look(string tag, string digest, Version? have = null)
        {
            var feed = new TestServer(System.Text.Encoding.UTF8.GetBytes(Release(tag, files.Url("/ZandFuse-Setup.exe"), digest, files.Data.Length)));
            using (feed) { var u = new Updates(rig.Links, () => rig.Config, folder, new Uri(feed.Url("/latest"))) { Patience = TimeSpan.FromSeconds(2) }; return (u, await u.CheckAsync(default, have ?? new Version(1, 1, 0))); }
        }
        Check((await Look("v1.1.0", sha)).Item2 is null, "the same version was offered");
        Check((await Look("v1.0.9", sha)).Item2 is null, "an older version was offered");
        Check((await Look("v1.10.0", sha, new Version(1, 9, 0))).Item2 is not null, "1.10 counts as older than 1.9");

        var (source, v) = await Look("v1.2.0", sha);
        double last = 0;
        string file = await source.FetchAsync(v!, new Progress<double>(p => last = p), default);
        Check(Path.GetFileName(file) == "ZandFuse-Setup.exe" && Hash(await File.ReadAllBytesAsync(file)).Equals(sha, StringComparison.OrdinalIgnoreCase), "content differs");
        Check(!Marked(file), "Windows would warn about our own update");
        Check(files["127.0.0.2"].Bytes > 0 && files["127.0.0.3"].Bytes > 0, "only one line was used");
        var ordinary = rig.Manager.Add(new NewDownload { Url = files.Url("/other.exe") });
        Check(await rig.WaitAsync(ordinary) == DownloadState.Completed && Marked(ordinary.FinalPath), "an ordinary download must keep the mark");
        static bool Marked(string path) { try { return File.ReadAllText(path + ":Zone.Identifier").Contains("ZoneId=3"); } catch (IOException) { return false; } }
        long sent = files.TotalBytes;
        Check(await source.FetchAsync(v!, null, default) == file && files.TotalBytes == sent, "fetched twice");
        bool started = false;
        await Updates.StartCheckedAsync(file, sha, () => { started = true; try { File.WriteAllText(file, "x"); Check(false, "could be swapped while starting"); } catch (IOException) { } });
        Check(started, "did not start");
        await File.AppendAllTextAsync(file, "x");
        try { await Updates.StartCheckedAsync(file, sha, () => throw new CheckFailed("a changed file was started")); Check(false, "no error"); } catch (DownloadException) { }

        // The connections are gone, but Windows' own way still works, as with a VPN or proxy.
        rig.Present();
        for (int i = 0; i < 100 && rig.Links.States.Count > 0; i++) await Task.Delay(50);
        Check(rig.Links.States.Count == 0, "lines still there");
        Check(Hash(await File.ReadAllBytesAsync(await source.FetchAsync(v!, null, default))).Equals(sha, StringComparison.OrdinalIgnoreCase), "the ordinary way failed");
        rig.Present(0, 1);
        for (int i = 0; i < 100 && rig.Links.States.Count < 2; i++) await Task.Delay(50);

        var (other, wrong) = await Look("v1.3.0", new string('0', 64));
        try { await other.FetchAsync(wrong!, null, default); Check(false, "a wrong checksum was accepted"); } catch (DownloadException e) { Check(e.Message.Contains("intact"), e.Message); }
        Check(!Directory.EnumerateFiles(Path.Combine(folder, "1.3.0"), "ZandFuse*").Any(), "a bad file was left behind");
    }

    public static async Task A_cancelled_update_continues_later()
    {
        using var files = new TestServer(6_000_000);
        await using var rig = new Rig();
        foreach (string line in new[] { "127.0.0.2", "127.0.0.3" }) files[line].Rate.BytesPerSecond = 2_000_000;
        var v = new NewVersion(new Version(9, 0, 0), "", new Uri(files.Url("/ZandFuse-Setup.exe")), files.Data.Length, Hash(files.Data).ToLowerInvariant(), new Uri(files.Url("/")));
        var source = new Updates(rig.Links, () => rig.Config, Path.Combine(rig.Folder, "updates"), new Uri(files.Url("/latest")));
        using var stop = new CancellationTokenSource();
        var progress = new Progress<double>(p => { if (p > 0.4) stop.Cancel(); });
        try { await source.FetchAsync(v, progress, stop.Token); Check(false, "did not stop"); } catch (OperationCanceledException) { }
        string file = await source.FetchAsync(v, null, default);
        Check(Hash(await File.ReadAllBytesAsync(file)).Equals(v.Sha256, StringComparison.OrdinalIgnoreCase), "content differs");
        Check(files.TotalBytes < files.Data.Length * 1.3, $"started over: {files.TotalBytes} bytes for {files.Data.Length}");
    }

    public static async Task Speed_limit_and_queue_hold()
    {
        using var server = new TestServer(6_000_000);
        await using var rig = new Rig(change: s => s with { SpeedLimit = 3_000_000, MaxActive = 1 });
        var clock = Stopwatch.StartNew();
        var a = rig.Manager.Add(new NewDownload { Url = server.Url() });
        var b = rig.Manager.Add(new NewDownload { Url = server.Url() });
        Check(a.FileName != b.FileName, "two downloads share a name");
        while (a.State != DownloadState.Completed) { Check(b.State == DownloadState.Queued, "both ran at once"); await Task.Delay(30); if (clock.Elapsed.TotalSeconds > 20) throw new CheckFailed("too slow"); }
        double seconds = clock.Elapsed.TotalSeconds;
        Check(seconds is > 1.5 and < 3.5, $"6 MB at 3 MB/s took {seconds:F1}s");
        await rig.Manager.RemoveAsync(b, false);
        Check(!File.Exists(b.PartPath), "leftover part file");
    }

    public static async Task Missing_files_and_bad_addresses_explain_themselves()
    {
        await using var rig = new Rig();
        try { rig.Manager.Add(new NewDownload { Url = "file:///C:/Windows/win.ini" }); throw new CheckFailed("accepted a local file"); } catch (DownloadException) { }
        var item = rig.Manager.Add(new NewDownload { Url = "http://127.0.0.1:9/none.zip" });
        Check(await rig.WaitAsync(item, 40) == DownloadState.Failed && item.Error!.StartsWith("The server"), item.State + " " + item.Error);
    }

    public static void Links_are_found_in_any_text()
    {
        void Finds(string text, params string[] expected) { var got = LinkFinder.Find(text).Links; Check(got.SequenceEqual(expected), $"in <{text}> found: {string.Join(" | ", got)}"); }
        Finds("https://a.ir/1.zip\r\nhttps://a.ir/2.zip\nhttps://a.ir/1.zip", "https://a.ir/1.zip", "https://a.ir/2.zip");
        Finds("Get it (https://a.ir/x.zip), or https://b.ir/y.rar! See www.c.ir/z.exe.", "https://a.ir/x.zip", "https://b.ir/y.rar", "https://www.c.ir/z.exe");
        Finds("https://a.ir/1.ziphttps://a.ir/2.zip,http://a.ir/3.zip;https://a.ir/4.zip", "https://a.ir/1.zip", "https://a.ir/2.zip", "http://a.ir/3.zip", "https://a.ir/4.zip");
        Finds("https://a.ir/get?u=https://b.ir/f.zip&x=1", "https://a.ir/get?u=https://b.ir/f.zip&x=1");
        Finds("[name](https://a.ir/f_(1).zip) [url]https://a.ir/Movie[1080p].mkv[/url]", "https://a.ir/f_(1).zip", "https://a.ir/Movie[1080p].mkv");
        Finds("\u062F\u0627\u0646\u0644\u0648\u062F \u200Fhttps://a.ir/\u0641\u06CC\u0644\u0645.mkv\u060C \u00ABhttps://b.ir/2.mkv\u00BB \u202Bhttps://c.ir/3.mkv\u202C\u061F", "https://a.ir/\u0641\u06CC\u0644\u0645.mkv", "https://b.ir/2.mkv", "https://c.ir/3.mkv");
        Finds("<\r\nhttps://a.ir/idm.zip\r\nreferer: https://a.ir/\r\n>", "https://a.ir/idm.zip", "https://a.ir/");
        Finds("https://a.ir/Ocean's.mkv href='https://a.ir/2.zip'> ['https://a.ir/3.zip','https://a.ir/4.zip']", "https://a.ir/Ocean's.mkv", "https://a.ir/2.zip", "https://a.ir/3.zip", "https://a.ir/4.zip");
        Finds("mail me@www.a.ir or read a.b.c, 12:30 http:// https://");
        Check(LinkFinder.Find("magnet:?xt=urn:btih:abc ftp://a.ir/x.zip") is { Links.Count: 0, Unsupported: 2 }, "unsupported links are counted");
        Check(LinkFinder.Find(string.Join(" ", Enumerable.Range(0, 5000).Select(i => $"https://a.ir/{i}.zip"))).Links.Count == LinkFinder.Most, "limit");
    }

    public static void Links_behind_words_are_found()
    {
        string html = "Version:0.9\r\nSourceURL:https://site.ir/show/page.html\r\n<html><body><a href=\"/menu\">Menu</a><!--StartFragment--><p><a class=x href=\"https://dl.site.ir/e1.mkv?a=1&amp;b=2\">Episode 1</a> <a href='e2.mkv'>Episode 2</a> <a href=/top/e3.mkv>3</a> <a href=\"#x\">up</a> <a href=\"javascript:go()\">js</a> <a href=\"mailto:a@b.ir\">m</a></p><!--EndFragment--><a href=\"/footer\">F</a></body></html>".Replace("'", "\u0027");
        var got = LinkFinder.Find("Episode 1 Episode 2 3 up js https://dl.site.ir/e1.mkv?a=1&b=2", html).Links;
        Check(got.SequenceEqual(["https://dl.site.ir/e1.mkv?a=1&b=2", "https://site.ir/show/e2.mkv", "https://site.ir/top/e3.mkv"]), string.Join(" | ", got));
    }

    public static async Task A_whole_list_keeps_its_order()
    {
        using var server = new TestServer(300_000);
        await using var rig = new Rig(change: s => s with { MaxActive = 1 });
        var finished = new List<string>();
        rig.Manager.Completed += i => { lock (finished) finished.Add(i.FileName); };
        int n = rig.Manager.AddMany(Enumerable.Range(1, 6).Select(i => new NewDownload { Url = server.Url($"/file.bin?{i}"), FileName = $"part{i}.bin", Batch = "b" }).Append(new NewDownload { Url = "ftp://x/y" }));
        Check(n == 6, $"accepted {n}");
        string order = string.Join(",", rig.Manager.Items.Select(i => i.FileName));
        Check(order == "part1.bin,part2.bin,part3.bin,part4.bin,part5.bin,part6.bin", "list order: " + order);
        for (int i = 0; i < 300 && finished.Count < 6; i++) await Task.Delay(100);
        Check(string.Join(",", finished) == order, "queue order: " + string.Join(",", finished));
    }

    public static async Task A_guessed_name_is_replaced_by_the_real_one()
    {
        using var server = new TestServer(200_000) { Disposition = "attachment; filename=\"Real name.zip\"" };
        await using var rig = new Rig();
        rig.Manager.AddMany([new NewDownload { Url = server.Url("/get?id=1"), SortBelow = rig.Folder }]);
        var item = rig.Manager.Items[0];
        Check(await rig.WaitAsync(item) == DownloadState.Completed, "state " + item.State + " " + item.Error);
        Check(item.FinalPath == Path.Combine(rig.Folder, "Archives", "Real name.zip") && File.Exists(item.FinalPath), item.FinalPath);
        await rig.Manager.RemoveManyAsync(_ => true);
        Check(rig.Manager.Items.Count == 0 && File.Exists(item.FinalPath), "removing from the list keeps the file");

        // Several links that all turn out to be called the same must stay apart, on screen and on disk.
        rig.Manager.AddMany(Enumerable.Range(2, 4).Select(i => new NewDownload { Url = server.Url($"/get?id={i}"), Folder = rig.Folder }));
        foreach (var i in rig.Manager.Items) Check(await rig.WaitAsync(i) == DownloadState.Completed, "state " + i.State + " " + i.Error);
        Check(rig.Manager.Items.Select(i => i.FinalPath).Distinct().Count(File.Exists) == 4, string.Join(", ", rig.Manager.Items.Select(i => i.FileName)));
    }

    public static void An_unknown_speed_server_falls_back()
    {
        CustomServer[] own = [new() { Id = "mine", Name = "Mine", Url = "https://a.ir/big.bin" }, new() { Id = "bad", Name = "Bad", Url = "nonsense" }];
        Check(SpeedServers.Find("mine", own).Files[0].Host == "a.ir", "own server");
        Check(SpeedServers.Find("bad", own).Id == "auto" && SpeedServers.Find("gone", own).Id == "auto" && SpeedServers.Find(null, own).Id == "auto", "fallback");
        Check(SpeedServers.BuiltIn.Select(s => s.Id).Distinct().Count() == SpeedServers.BuiltIn.Count, "ids are unique");
    }

    public static async Task This_pc_is_reachable_from_every_line()
    {
        using var server = new TestServer(200_000);
        foreach (var link in LinkDiscovery.Scan())
        {
            using var stop = new CancellationTokenSource(5000);
            using var socket = await LinkSocket.ConnectAsync(link, "localhost", server.Port, stop.Token);
            Check(socket.Connected, link.Title);
        }
    }

    // ------------------------------------------------------------ options changed while downloads run

    /// <summary>Bytes per second the download receives. Not what the server sends: after slowing down, Windows first fills the buffers of every connection.</summary>
    private static async Task<double> SpeedNow(DownloadItem i, int milliseconds = 1500) { long had = i.Downloaded; var clock = Stopwatch.StartNew(); await Task.Delay(milliseconds); return (i.Downloaded - had) / clock.Elapsed.TotalSeconds; }

    private static async Task Until(Func<bool> done, string what, double seconds = 10)
    {
        for (var clock = Stopwatch.StartNew(); !done(); await Task.Delay(20)) Check(clock.Elapsed.TotalSeconds < seconds, "never: " + what);
    }

    public static async Task A_speed_limit_for_one_download_works_at_once()
    {
        using var server = new TestServer(60_000_000) { Ranges = false }; // no resume: stopping it would lose everything
        server["127.0.0.2"].Rate.BytesPerSecond = server["127.0.0.3"].Rate.BytesPerSecond = 8_000_000;
        await using var rig = new Rig();
        var item = rig.Manager.Add(new NewDownload { Url = server.Url() });
        await Until(() => item.Downloaded > 6_000_000, "start");
        rig.Manager.LimitSpeed(item, 1_000_000);
        await Task.Delay(500);
        long had = item.Downloaded;
        double slow = await SpeedNow(item, 2500);
        Check(slow is > 500_000 and < 1_700_000, $"{slow / 1e6:F1} MB/s with a limit of 1");
        Check(item.Downloaded >= had && server.Requests.Count <= 2, "started over");
        rig.Manager.LimitSpeed(item, 0);
        double fast = await SpeedNow(item);
        Check(fast > 5_000_000, $"only {fast / 1e6:F1} MB/s after lifting the limit");
    }

    public static async Task A_changed_limit_for_a_paused_download_is_saved()
    {
        using var server = new TestServer(1_000_000);
        await using var rig = new Rig();
        var item = rig.Manager.Add(new NewDownload { Url = server.Url(), StartNow = false });
        await Task.Delay(1500);
        rig.Manager.LimitSpeed(item, 5_000_000);
        await Task.Delay(1500);
        Check(File.ReadAllText(Path.Combine(rig.Folder, "state", "downloads.json")).Contains("5000000"), "lost when the app is closed the hard way");
    }

    public static async Task The_shared_speed_limit_works_at_once()
    {
        using var server = new TestServer(80_000_000);
        server["127.0.0.2"].Rate.BytesPerSecond = server["127.0.0.3"].Rate.BytesPerSecond = 8_000_000;
        await using var rig = new Rig();
        var item = rig.Manager.Add(new NewDownload { Url = server.Url() });
        await Until(() => item.Downloaded > 6_000_000, "start");
        rig.Manager.Settings = rig.Manager.Settings with { SpeedLimit = 1_000_000 };
        await Task.Delay(500);
        double slow = await SpeedNow(item, 2500);
        rig.Manager.Settings = rig.Manager.Settings with { SpeedLimit = 0 };
        double fast = await SpeedNow(item);
        Check(slow is > 500_000 and < 1_700_000 && fast > 9_000_000, $"{slow / 1e6:F1} MB/s with a limit of 1, {fast / 1e6:F1} without");
    }

    public static async Task Fewer_parts_per_connection_works_at_once()
    {
        using var server = new TestServer(80_000_000);
        server["127.0.0.2"].Rate.BytesPerSecond = server["127.0.0.3"].Rate.BytesPerSecond = 5_000_000;
        await using var rig = new Rig();
        var item = rig.Manager.Add(new NewDownload { Url = server.Url() });
        await Until(() => item.LinkConnections.Count == 2 && item.LinkConnections.Values.All(c => c >= 7), "eight parts");
        rig.Manager.Settings = rig.Manager.Settings with { ConnectionsPerLink = 2 };
        await Task.Delay(1500);
        Check(item.LinkConnections.Values.All(c => c <= 2), "still " + string.Join(" and ", item.LinkConnections.Values));
        rig.Manager.Settings = rig.Manager.Settings with { ConnectionsPerLink = 5 };
        await Until(() => item.LinkConnections.Count == 2 && item.LinkConnections.Values.All(c => c == 5), "back to five");
        Check(await rig.WaitAsync(item) == DownloadState.Completed, item.State + " " + item.Error);
        await Same(server, item);
    }

    public static async Task Fewer_downloads_at_the_same_time_works_at_once()
    {
        using var server = new TestServer(12_000_000);
        server["127.0.0.2"].Rate.BytesPerSecond = server["127.0.0.3"].Rate.BytesPerSecond = 4_000_000;
        await using var rig = new Rig();
        var items = Enumerable.Range(1, 3).Select(i => rig.Manager.Add(new NewDownload { Url = server.Url($"/{i}.bin") })).ToList();
        await Until(() => items.All(i => i.Downloaded > 500_000), "three running");
        rig.Manager.Settings = rig.Manager.Settings with { MaxActive = 1 };
        await Until(() => items.Count(i => i.IsActive) == 1, "one left", 4);
        Check(items[0].IsActive && items[1].State == DownloadState.Queued && items[1].Downloaded > 500_000, "the oldest goes on, the others wait with their progress: " + string.Join(", ", items.Select(i => $"{i.State} {i.Downloaded}")));
        foreach (var i in items) { Check(await rig.WaitAsync(i) == DownloadState.Completed, i.State + " " + i.Error); await Same(server, i); }
        Check(server.TotalBytes < 36_000_000 * 1.25, $"fetched {server.TotalBytes / 1e6:F0} MB for 36");
    }

    public static async Task Leaving_the_set_hours_stops_and_returning_continues()
    {
        using var server = new TestServer(24_000_000);
        server["127.0.0.2"].Rate.BytesPerSecond = server["127.0.0.3"].Rate.BytesPerSecond = 4_000_000;
        await using var rig = new Rig();
        var item = rig.Manager.Add(new NewDownload { Url = server.Url() });
        await Until(() => item.Downloaded > 3_000_000, "start");
        var now = DateTime.Now.TimeOfDay;
        TimeSpan Hour(double h) => TimeSpan.FromHours((now.TotalHours + h + 24) % 24);
        rig.Manager.Settings = rig.Manager.Settings with { UseSchedule = true, ScheduleFrom = Hour(2), ScheduleTo = Hour(3) };
        await Until(() => item.State == DownloadState.Queued, "waits for its hour", 4);
        Check(item.Error is null && item.Downloaded > 3_000_000, $"{item.Error} {item.Downloaded}");
        rig.Manager.Settings = rig.Manager.Settings with { ScheduleFrom = Hour(-1), ScheduleTo = Hour(1) };
        Check(await rig.WaitAsync(item) == DownloadState.Completed, item.State + " " + item.Error);
        await Same(server, item);
        Check(new DownloadSettings { UseSchedule = true, ScheduleFrom = new(8, 0, 0), ScheduleTo = new(8, 0, 0) }.ScheduleOpen(new(12, 0, 0)), "the same start and end means all day, not never");
    }

    public static async Task A_connection_over_its_monthly_limit_is_left_alone()
    {
        using var server = new TestServer(30_000_000);
        server["127.0.0.2"].Rate.BytesPerSecond = server["127.0.0.3"].Rate.BytesPerSecond = 6_000_000;
        string a = Rig.Fake(0).Id, b = Rig.Fake(1).Id;
        await using var rig = new Rig { Config = new RoutingConfig { Links = [new() { Id = b, MonthlyLimit = 5_000_000_000 }] } };
        rig.Used[b] = 1_000_000_000;
        var item = rig.Manager.Add(new NewDownload { Url = server.Url() });
        await Until(() => server["127.0.0.3"].Bytes > 1_000_000, "both lines");
        rig.Used[b] = 5_000_000_000; // reached in the middle of a download
        await Task.Delay(700);
        long had = server["127.0.0.3"].Bytes;
        Check(await rig.WaitAsync(item) == DownloadState.Completed, item.State + " " + item.Error);
        await Same(server, item);
        Check(server["127.0.0.3"].Bytes - had < 200_000, $"another {(server["127.0.0.3"].Bytes - had) / 1e6:F1} MB went over the line");

        long before = server["127.0.0.3"].Bytes;
        item = rig.Manager.Add(new NewDownload { Url = server.Url("/chosen.bin"), LinkIds = [b] });
        Check(await rig.WaitAsync(item) == DownloadState.Completed && server["127.0.0.3"].Bytes - before > 25_000_000, "a connection that was picked for this one download must work anyway");
        rig.Config = rig.Config with { Links = [.. rig.Config.Links, new() { Id = a, Role = LinkRole.Off }] };
        Check(LinkPool.Usable(rig.Links.States, rig.Config, rig.UsedBy).Count == 0 && LinkPool.WhyNone(rig.Links.States, rig.Config, rig.UsedBy) == NoLine.LimitReached, "says why nothing is left");
        rig.Config = new RoutingConfig { Links = [new() { Id = a, Role = LinkRole.Off }, new() { Id = b, Role = LinkRole.Off }] };
        Check(LinkPool.WhyNone(rig.Links.States, rig.Config, rig.UsedBy) == NoLine.SwitchedOff, "switched off is not offline");
    }

    public static async Task Connection_choices_apply_to_running_downloads()
    {
        using var server = new TestServer(60_000_000);
        server["127.0.0.2"].Rate.BytesPerSecond = server["127.0.0.3"].Rate.BytesPerSecond = 6_000_000;
        string a = Rig.Fake(0).Id, b = Rig.Fake(1).Id;
        await using var rig = new Rig();
        var item = rig.Manager.Add(new NewDownload { Url = server.Url() });
        await Until(() => server["127.0.0.2"].Bytes > 2_000_000 && server["127.0.0.3"].Bytes > 2_000_000, "both lines");
        foreach (var role in new[] { LinkRole.Off, LinkRole.Backup })
        {
            rig.Config = new RoutingConfig { Links = [new() { Id = b, Role = role }] };
            await Task.Delay(500);
            long had = server["127.0.0.3"].Bytes;
            await Task.Delay(1200);
            Check(server["127.0.0.3"].Bytes - had < 200_000, $"a line set to {role} is still used");
        }
        rig.Present(1); // only the backup is left
        long backup = server["127.0.0.3"].Bytes;
        await Until(() => server["127.0.0.3"].Bytes - backup > 2_000_000, "the backup takes over");
        rig.Present(0, 1);
        Check(await rig.WaitAsync(item) == DownloadState.Completed, item.State + " " + item.Error);
        await Same(server, item);
    }

    public static async Task The_list_buttons_do_what_they_say()
    {
        using var server = new TestServer(6_000_000);
        server["127.0.0.2"].Rate.BytesPerSecond = server["127.0.0.3"].Rate.BytesPerSecond = 3_000_000;
        await using var rig = new Rig();
        int n = rig.Manager.AddMany(Enumerable.Range(1, 5).Select(i => new NewDownload { Url = server.Url($"/{i}.bin") }));
        await Until(() => rig.Manager.Items.Count(i => i.IsActive) == 3, "three running");
        rig.Manager.PauseAll();
        await Until(() => rig.Manager.Items.All(i => i.State == DownloadState.Paused), "all paused");
        rig.Manager.ResumeAll();
        foreach (var i in rig.Manager.Items) Check(await rig.WaitAsync(i) == DownloadState.Completed, i.State + " " + i.Error);
        var bad = rig.Manager.Add(new NewDownload { Url = "http://127.0.0.1:9/none.zip" });
        Check(await rig.WaitAsync(bad) == DownloadState.Failed, "must fail");
        rig.Manager.RetryFailed();
        Check(bad.State != DownloadState.Failed && bad.Error is null, "try again");
        Check(await rig.WaitAsync(bad) == DownloadState.Failed, "must fail again");
        var gone = rig.Manager.Items.First(i => i.State == DownloadState.Completed);
        string keep = rig.Manager.Items.Last(i => i.State == DownloadState.Completed).FinalPath;
        await rig.Manager.RemoveAsync(gone, true);
        Check(!File.Exists(gone.FinalPath), "delete file");
        rig.Manager.ClearCompleted();
        Check(n == 5 && rig.Manager.Items.Count == 1 && File.Exists(keep), "clear finished keeps the files");
        await rig.Manager.RemoveManyAsync(i => i.State == DownloadState.Failed);
        Check(rig.Manager.Items.Count == 0 && !Directory.EnumerateFiles(rig.Folder, "*.zdpart").Any(), "remove failed leaves nothing behind");
    }

    public static async Task Sorting_and_folders_are_respected()
    {
        using var server = new TestServer(100_000);
        await using var rig = new Rig(change: s => s with { SortIntoFolders = true });
        async Task<string> Get(string name, string? folder = null) { var i = rig.Manager.Add(new NewDownload { Url = server.Url("/" + name), Folder = folder }); Check(await rig.WaitAsync(i) == DownloadState.Completed, i.State + " " + i.Error); return Path.GetRelativePath(rig.Folder, i.FinalPath); }
        Check(await Get("a.mkv") == @"Video\a.mkv" && await Get("b.pdf") == @"Documents\b.pdf" && await Get("c.exe") == @"Programs\c.exe", "sorted by type");
        Check(await Get("d.mkv", Path.Combine(rig.Folder, "mine")) == @"mine\d.mkv", "a chosen folder wins");
        rig.Manager.Settings = rig.Manager.Settings with { SortIntoFolders = false };
        Check(await Get("e.mkv") == "e.mkv", "sorting switched off");
        string other = Path.Combine(rig.Folder, "elsewhere");
        rig.Manager.Settings = rig.Manager.Settings with { Folder = other };
        Check(await Get("f.mkv") == @"elsewhere\f.mkv", "another folder");
    }

    // ------------------------------------------------------------ sharing between lines

    public static void Bunches_of_connections_meet_every_line()
    {
        foreach (double[] weights in new double[][] { [1, 1], [83, 22], [3, 1], [5, 3], [9, 1], [1, 7], [4, 2, 2], [1, 1, 1], [5, 3, 2, 1] })
        {
            var slots = PortShare.Slots(weights);
            double total = weights.Sum();
            for (int i = 0; i < weights.Length; i++) Check(Math.Abs(slots.Count(s => s == i) / (double)slots.Length - weights[i] / total) < 0.1, $"share of line {i} in {string.Join(':', weights)}: {string.Concat(slots)}");
            foreach (int copies in new[] { 1, 2, 7 })
            {
                var ranges = PortShare.Ranges(slots, 49152, 16384, copies);
                Check(ranges.Count * copies <= PortShare.MostRules, $"{ranges.Count} rules for {copies} apps");
                Check(ranges.Zip(ranges.Skip(1)).All(p => p.First.to < p.Second.from) && ranges.All(r => r.from <= r.to && r.from >= 49152 && r.line != PortShare.Main(slots)), "ranges overlap");
                if (copies > 1 || slots.Length > 8) continue;
                var owner = Enumerable.Repeat(PortShare.Main(slots), 65536).ToArray();
                foreach (var (line, from, to) in ranges) for (int p = from; p <= to; p++) owner[p] = line;
                for (int start = 49152; start < 65536 - 8; start++) Check(owner[start..(start + 8)].Distinct().Count() == weights.Length, $"eight connections from port {start} miss a line with {string.Join(':', weights)}");
            }
        }
        Check(PortShare.Slots([1000, 1]) is { Length: 32 } far && far.Count(s => s == 1) == 1, "a far slower line gets very little, but not nothing");
        Check(PortShare.Slots([7]).All(s => s == 0) && PortShare.Ranges(PortShare.Slots([7]), 49152, 16384, 1).Count == 0, "one line needs no rules");
        Check(!PortShare.WorthChanging(PortShare.Slots([83, 22]), [80, 25]) && PortShare.WorthChanging(PortShare.Slots([83, 22]), [40, 40]), "small changes are not worth new rules, big ones are");
    }

    public static async Task Checksums_are_understood_or_refused_at_once()
    {
        string sum = new('a', 64);
        foreach (string text in new[] { sum, sum.ToUpperInvariant(), "  sha256:" + sum, sum + " *setup.exe", "SHA256 (setup.exe) = " + sum }) Check(DownloadManager.FindSha256(text) == sum, "not understood: " + text);
        await using var rig = new Rig();
        foreach (string text in new[] { "abc", new string('g', 64), new string('a', 63) })
        {
            bool refused = false;
            try { rig.Manager.Add(new NewDownload { Url = "http://localhost/x.bin", Sha256 = text, StartNow = false }); } catch (DownloadException) { refused = true; }
            Check(refused, "accepted: " + text);
        }
        Check(rig.Manager.Items.Count == 0, "nothing was added");
    }

    public static async Task New_connections_follow_what_the_lines_can_carry()
    {
        await using var rig = new Rig();
        string a = Rig.Fake(0).Id, b = Rig.Fake(1).Id;
        double Share(double fastA, double fastB) { var w = LinkPool.Weights(rig.Links.States, new RoutingConfig { Links = [new() { Id = a, MeasuredDown = fastA }, new() { Id = b, MeasuredDown = fastB }] }); return w[1] / w.Sum(); }
        Check(Math.Abs(Share(80e6, 20e6) - 0.2) < 0.01, "measured lines share by speed");
        Check(Math.Abs(Share(80e6, 0) - 0.2) < 0.01, "a line that was never measured is not written off");
        Check(Math.Abs(Share(0, 0) - 0.5) < 0.01, "nothing known: equal");
    }

    public static void Names_of_networks_can_be_hidden()
    {
        try
        {
            Check(Link.Shown("Home 5G (Wi-Fi)") == "Home 5G (Wi-Fi)", "shown normally");
            Link.HideNetworkNames = true;
            Check(Link.Shown("Home 5G (Wi-Fi)") == "Wi-Fi" && Link.Shown("My (odd) name (Wi-Fi 2)") == "Wi-Fi 2" && Link.Shown("Ethernet 2") == "Ethernet 2", "names written down earlier are hidden too");
        }
        finally { Link.HideNetworkNames = false; }
    }

    public static void Apps_that_stay_on_one_line_are_noticed()
    {
        string a = Rig.Fake(0).Id, b = Rig.Fake(1).Id;
        AppTraffic Steam(long onA, long onB, int openA, int openB) => new() { Path = @"C:\Steam\steam.exe", DownPerSecond = onA + onB, Tcp = new() { [a] = onA, [b] = onB }, Open = new() { [a] = openA, [b] = openB } };
        var all = new RoutingConfig { Default = RouteTarget.Combined };
        bool Seen(RoutingConfig c, AppTraffic t, int seconds, string[]? pool = null) { var w = new StuckApps(); IReadOnlyList<string> last = []; for (int i = 0; i < seconds; i++) last = w.Update(c, pool ?? [a, b], [t]); return last.Count == 1; }
        Check(Seen(all, Steam(50_000_000, 0, 6, 0), 10), "six connections on one line");
        Check(!Seen(all, Steam(50_000_000, 0, 6, 0), 3), "too early to tell");
        Check(!Seen(all, Steam(50_000_000, 0, 1, 0), 10), "one connection can never be shared");
        Check(!Seen(all, Steam(50_000_000, 9_000_000, 6, 2), 10), "already shared");
        Check(!Seen(all, Steam(20_000, 0, 6, 0), 10), "nearly idle");
        Check(!Seen(all, Steam(50_000_000, 0, 6, 0), 10, [a]), "only one line there");
        Check(!Seen(new RoutingConfig(), Steam(50_000_000, 0, 6, 0), 10), "nobody asked for sharing");
        var pinned = all with { Apps = [new AppRule { Path = @"C:\Steam\steam.exe", Target = RouteTarget.To(b) }] };
        Check(Seen(pinned, Steam(50_000_000, 0, 1, 0), 10) && !Seen(pinned, Steam(0, 50_000_000, 0, 1), 10), "chosen for the other line");
        Check(!Seen(pinned, Steam(50_000_000, 0, 1, 0), 10, [a]), "the chosen line is away, so another one is right");
        // Bursts: busy for two seconds, silent for one, sometimes missing from the list altogether.
        var bursts = new StuckApps();
        bool Tick(RoutingConfig c, params AppTraffic[] t) => bursts.Update(c, [a, b], t).Count == 1;
        for (int i = 0; i < 24; i++) if (i % 3 < 2) Tick(all, Steam(1_000_000, 0, 6, 0)); else if (i % 2 == 0) Tick(all); else Tick(all, Steam(0, 0, 6, 0));
        Check(Tick(all), "a program that receives in bursts is noticed, and stays noticed through a pause");
        Check(!Tick(all, Steam(1_000_000, 1_000_000, 3, 3)), "once it uses both lines the notice goes at once");
        for (int i = 0; i < 9; i++) Tick(all, Steam(1_000_000, 0, 6, 0));
        Check(!Tick(new RoutingConfig()), "sharing switched off: the notice goes at once");
        for (int i = 0; i < 9; i++) Tick(all, Steam(1_000_000, 0, 6, 0));
        for (int i = 0; i < 27; i++) Tick(all);
        Check(!Tick(all), "a program that ended is forgotten");
        var watch = new StuckApps();
        for (int i = 0; i < 9; i++) watch.Update(all, [a, b], [Steam(50_000_000, 0, 6, 0)]);
        watch.Tried(@"C:\Steam\steam.exe");
        Check(!Enumerable.Range(0, 20).Any(_ => watch.Update(all, [a, b], [Steam(50_000_000, 0, 6, 0)]).Count > 0), "asked once, reconnecting did not help: leave it alone");
        Check(Enumerable.Range(0, 9).Count(_ => watch.Update(pinned, [a, b], [Steam(50_000_000, 0, 6, 0)]).Count > 0) > 0, "another choice was made, so it is worth asking again");
    }
    public static async Task A_stalled_line_is_replaced()
    {
        using var server = new TestServer(24_000_000);
        server["127.0.0.2"].Rate.BytesPerSecond = server["127.0.0.3"].Rate.BytesPerSecond = 6_000_000;
        await using var rig = new Rig();
        var clock = Stopwatch.StartNew();
        var item = rig.Manager.Add(new NewDownload { Url = server.Url() });
        while (item.Downloaded < 5_000_000) await Task.Delay(20);
        server["127.0.0.3"].Stall = true;
        Check(await rig.WaitAsync(item, 50) == DownloadState.Completed, item.State + " " + item.Error);
        await Same(server, item);
        Check(clock.Elapsed.TotalSeconds < 32, $"took {clock.Elapsed.TotalSeconds:F0}s");
    }
}
