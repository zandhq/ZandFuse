using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using ZandFuse.Core.Links;
using ZandFuse.Core.Routing;

namespace ZandFuse.Service;

/// <summary>
/// End-to-end check of the steering engine on the real network. Needs administrator rights and two
/// live links: ZandFuse.Service.exe --selftest [report file]
/// It steers only two copies of itself, so an installed service can keep running and no other program notices.
/// </summary>
internal static class SelfTest
{
    private static StreamWriter? _out;
    private static int _failed;

    private static void Line(string s) { Console.WriteLine(s); _out?.WriteLine(s); _out?.Flush(); }
    private static void Check(bool ok, string what, string detail) { if (!ok) _failed++; Line($"{(ok ? "PASS" : "FAIL")}  {what}: {detail}"); }

    public static int Run(string[] args)
    {
        int i = Array.IndexOf(args, "--selftest");
        if (args.Length > i + 1) _out = new StreamWriter(args[i + 1], false, Encoding.UTF8);
        Log.ToConsole = true;
        try { Body(); }
        catch (Exception e) { _failed++; Line("EXCEPTION " + e); }
        Line(_failed == 0 ? "ALL PASSED" : $"{_failed} FAILED");
        Line("DONE");
        _out?.Dispose();
        return _failed;
    }

    private static void Body()
    {
        string folder = AppContext.BaseDirectory, self = Path.Combine(folder, "ZandFuse.Service.exe");
        string a = Path.Combine(folder, "ZandFuse.TestA.exe"), b = Path.Combine(folder, "ZandFuse.TestB.exe");
        File.Copy(self, a, true);
        File.Copy(self, b, true);
        using var links = new LinkMonitor();
        using var traffic = new TrafficWatcher("ZandFuse-SelfTest");
        var sent = new ConcurrentDictionary<uint, ConcurrentBag<(bool udp, IPAddress local)>>();
        traffic.Sent = (pid, udp, local, _) => sent.GetOrAdd(pid, _ => []).Add((udp, local));
        traffic.Start();
        var wait = Stopwatch.StartNew();
        while (links.Online.Count() < 2 && wait.Elapsed.TotalSeconds < 12) Thread.Sleep(200);
        var online = links.Online.ToList();
        foreach (var s in links.States) Line($"link {s.Link.Title} {s.Link.Kind} {s.Link.IPv4} {s.Health} {s.LatencyMs:F0} ms primary={links.IsPrimary(s.Link)}");
        if (online.Count < 2) { Check(false, "two links", "only " + online.Count + " online"); return; }
        var main = online.First(links.IsPrimary);
        var other = online.First(l => l.Id != main.Id);

        string usagePath = Path.Combine(Path.GetTempPath(), "zandfuse-selftest-usage.json");
        Condition.App[] testers = [new(a), new(b)];
        // What Windows would do without any service: everything over the main line.
        using var plain = new WfpEngine();
        plain.Transaction(() => { foreach (var app in testers) plain.AddRoute(main.Luid, false, Steering.Lift, [app, new Condition.Unicast()]); });
        using var steering = new Steering(new RoutingConfig(), links, traffic, new UsageLedger(usagePath), testers);
        steering.Start();
        // Pretend both lines are equally fast, whatever else this PC is downloading at the moment.
        RoutingConfig Rules(RouteTarget? forA, RouteTarget? all = null) => new() { Default = all ?? RouteTarget.Windows, Apps = forA is null ? [] : [new AppRule { Path = a, Name = "A", Target = forA }], Links = [.. online.Select(l => new LinkPreference { Id = l.Id, MeasuredDown = 900_000_000 })] };
        string Bunches(string exe, string how) { var all = Enumerable.Range(0, 5).Select(_ => Child(exe, $"burst 1.1.1.1 443 8 0 {how}")).ToList(); int both = all.Count(x => Count(x, main) > 0 && Count(x, other) > 0); return $"{both} of 5 used both: " + string.Join(" ", all.Select(x => $"{Count(x, main)}+{Count(x, other)}")); }

        steering.Config = Rules(RouteTarget.To(other.Id));
        string r = Child(a, "tcp 1.1.1.1 443 1 0"), r2 = Child(b, "tcp 1.1.1.1 443 1 0");
        Check(r.Contains(other.IPv4 + ":") && r2.Contains(main.IPv4 + ":"), "app pinned to one link", $"A={r} B={r2}");

        steering.Config = Rules(RouteTarget.Combined);
        foreach (string how in new[] { "async", "plain" }) { r = Bunches(a, how); Check(r[0] >= '4', $"eight connections in the same instant use both lines ({how})", r); }
        r = Child(a, "tcp 1.1.1.1 443 30 40"); r2 = Child(b, "tcp 1.1.1.1 443 5 40");
        Check(Count(r, main) >= 6 && Count(r, other) >= 6, "combined app spreads out", $"{main.Name}={Count(r, main)} {other.Name}={Count(r, other)} of 30");
        Check(Count(r2, main) == 5, "other apps untouched", r2);

        steering.Config = Rules(null, RouteTarget.Combined);
        r = Bunches(b, "async");
        Check(r[0] >= '4', "the same for all apps", r);
        r = Child(b, "tcp 1.1.1.1 443 30 40");
        Check(Count(r, main) >= 6 && Count(r, other) >= 6, "combine for all apps", $"{main.Name}={Count(r, main)} {other.Name}={Count(r, other)} of 30");
        r = Child(b, $"bound 1.1.1.1 443 12 40 {other.IPv4}") + " " + Child(b, $"bound 1.1.1.1 443 12 40 {main.IPv4}");
        Check(!r.Contains('!') && Count(r, main) == 12 && Count(r, other) == 12, "sockets that chose a link keep it", $"{main.Name}={Count(r, main)} {other.Name}={Count(r, other)} errors={r.Count(c => c == '!')}");

        using (var server = new TcpListener(IPAddress.Any, 0))
        {
            server.Start();
            int port = ((IPEndPoint)server.LocalEndpoint).Port;
            r = Child(b, $"tcp 127.0.0.1 {port} 6 40") + " " + Child(b, $"tcp {main.IPv4} {port} 6 40") + " " + Child(b, $"tcp {other.IPv4} {port} 6 40");
            Check(!r.Contains('!'), "localhost and this PC's own addresses still work", r);
        }
        r = Child(b, $"tcp {main.Gateway} 80 8 40");
        Check(!r.Contains('!') && Count(r, main) == 8, "home network is never steered", r);

        foreach (string kind in new[] { "udpu", "udpc" })
        {
            sent.Clear();
            r = Child(b, kind + " 1.1.1.1 53 40 60", out uint pid);
            Thread.Sleep(2500);
            var used = sent.TryGetValue(pid, out var bag) ? bag.Where(x => x.udp).GroupBy(x => x.local).Select(g => $"{g.Key}x{g.Count()}").ToList() : [];
            Check(used.Count == 1, $"one UDP session stays on one link ({kind})", string.Join(", ", used) + " | " + r);
        }

        _ = traffic.Take(1, _ => null);
        r = Child(b, "get fsn1-speed.hetzner.com /100MB.bin");
        Thread.Sleep(2500);
        var seen = traffic.Take(1, ip => links.States.FirstOrDefault(s => s.Link.IPv4.Equals(ip))?.Link.Name).FirstOrDefault(t => t.Path.Equals(b, StringComparison.OrdinalIgnoreCase));
        Check(r.Contains("got 8000"), "a long download works", r);
        Check(seen is not null && seen.DownPerSecond is > 7_500_000 and < 9_500_000, "per-app traffic is measured", seen is null ? "nothing seen" : $"{seen.DownPerSecond} bytes via {string.Join(", ", seen.PerLink.Keys)}");

        steering.Config = Rules(RouteTarget.Windows, RouteTarget.Combined);
        r = Child(a, "tcp 1.1.1.1 443 10 40");
        Check(Count(r, main) == 10, "an app left on Windows default is exempt from combining", $"{main.Name}={Count(r, main)} of 10");

        // Connections that are already open when the choice changes.
        steering.Config = Rules(null);
        using (var old = Hold(a))
        using (var bystander = Hold(b))
        {
            steering.Config = Rules(RouteTarget.Blocked);
            Check(!old.Finish().Contains("answer") && bystander.Finish().Contains("answer"), "no internet also cuts connections that are open", $"A={old.Text} B={bystander.Text}");
        }
        steering.Config = Rules(null);
        using (var old = Hold(a))
        {
            steering.Config = Rules(RouteTarget.To(other.Id));
            Check(old.Finish().Contains("answer"), "another choice leaves open connections alone", old.Text);
        }
        steering.Config = Rules(null);
        using (var old = Hold(a))
        using (var bystander = Hold(b))
        {
            steering.Config = Rules(RouteTarget.To(other.Id));
            int closed = steering.Reconnect(a);
            Check(closed == 1 && !old.Finish().Contains("answer") && bystander.Finish().Contains("answer") && Child(a, "tcp 1.1.1.1 443 1 0").Contains(other.IPv4 + ":"), "reconnect closes only that app's connections", $"closed {closed} A={old.Text} B={bystander.Text}");
        }

        steering.Config = Rules(RouteTarget.Blocked);
        r = Child(a, "tcp 1.1.1.1 443 1 0"); r2 = Child(b, "tcp 1.1.1.1 443 1 0");
        string udp = Child(a, "udpu 1.1.1.1 53 1 0");
        Check(r.Contains('!') && udp.Contains('!') && r2.Contains(main.IPv4 + ":"), "blocked app", $"A tcp={r} udp={udp} B={r2}");
        string spread = string.Join(' ', new[] { "1.1.1.1", "8.8.8.8", "9.9.9.9", "208.67.222.222", "94.140.14.14", "76.76.2.0", "185.228.168.9", "64.6.64.6" }.Select(ip => StableChoice.Pick(new IPAddress([(byte)(IPAddress.Parse(ip).GetAddressBytes()[0] & 0xFC), 0, 0, 0]).ToString(), online, l => l.Id, _ => 1).Name));
        Line("info  UDP destinations map to: " + spread);
        string lan = Child(a, $"tcp {main.Gateway} 80 1 0"), lanB = Child(b, $"tcp {main.Gateway} 80 1 0");
        Check(lan.Contains('!') == lanB.Contains('!'), "blocked app still reaches the local network", $"A={lan} B={lanB}");

        string gone = Guid.NewGuid().ToString().ToUpperInvariant();
        steering.Config = Rules(RouteTarget.To(gone, strict: true));
        r = Child(a, "tcp 1.1.1.1 443 1 0");
        steering.Config = Rules(RouteTarget.To(gone));
        r2 = Child(a, "tcp 1.1.1.1 443 1 0");
        Check(r.Contains('!') && !r2.Contains('!'), "chosen link missing: strict stays offline, relaxed falls back", $"strict={r} relaxed={r2}");

        steering.Config = Rules(null, RouteTarget.Combined);
        var me = Process.GetCurrentProcess();
        var cpu = me.TotalProcessorTime; var clock = Stopwatch.StartNew();
        Child(b, "tcp 1.1.1.1 443 40 50");
        me.Refresh();
        Line($"info  time to open a connection: with sharing {Child(b, "cost 1.1.1.1 53 1000 0")}");
        Line($"info  steering cost while busy: {(me.TotalProcessorTime - cpu).TotalMilliseconds / clock.Elapsed.TotalMilliseconds * 100:F2}% of one core");

        steering.Dispose();
        Line($"info  time to open a connection: without {Child(b, "cost 1.1.1.1 53 1000 0")}");
        r = Child(b, "tcp 1.1.1.1 443 5 20");
        Check(Count(r, main) == 5, "stopping puts everything back", r);
    }

    /// <summary>A program with one open connection, which it uses again a little later.</summary>
    private sealed class Holder(Process process) : IDisposable
    {
        public string Text { get; private set; } = process.StandardOutput.ReadLine() ?? ""; // returns once it is connected
        public string Finish() => Text += " " + process.StandardOutput.ReadToEnd().Trim();
        public void Dispose() { process.WaitForExit(8000); process.Dispose(); }
    }

    private static Holder Hold(string exe) => new(Process.Start(new ProcessStartInfo(exe, "--child hold 1.1.1.1 80 1 0") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!);

    private static int Count(string output, Link link) => output.Split(' ').Count(p => p.StartsWith(link.IPv4 + ":", StringComparison.Ordinal));
    private static string Child(string exe, string args) => Child(exe, args, out _);

    private static string Child(string exe, string args, out uint pid)
    {
        using var p = Process.Start(new ProcessStartInfo(exe, "--child " + args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        pid = (uint)p.Id;
        string text = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return text.Trim();
    }

    /// <summary>Opens connections the ordinary way and prints the local address each one ended up with. '!' marks a failure.</summary>
    public static int Child(string[] args)
    {
        string[] a = args[(Array.IndexOf(args, "--child") + 1)..];
        if (a[0] == "get")
        {
            using var http = new HttpClient();
            http.DefaultRequestHeaders.Add("User-Agent", ZandFuse.Core.Downloads.LinkHttp.UserAgent); // this server hangs up on programs without a name
            http.DefaultRequestHeaders.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 7_999_999);
            byte[] data = http.GetByteArrayAsync("https://" + a[1] + a[2]).GetAwaiter().GetResult();
            Console.Write($"got {data.Length}");
            Thread.Sleep(1500);
            return 0;
        }
        var target = new IPEndPoint(IPAddress.Parse(a[1]), int.Parse(a[2]));
        int count = int.Parse(a[3]), gap = int.Parse(a[4]);
        if (a[0] == "cost")
        {
            var clock = Stopwatch.StartNew();
            for (int i = 0; i < count; i++) using (var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)) s.Connect(target);
            Console.Write($"{clock.Elapsed.TotalMilliseconds * 1000 / count:F0} microseconds");
            return 0;
        }
        if (a[0] == "hold")
        {
            using var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ReceiveTimeout = 2500 };
            s.Connect(target);
            Console.WriteLine(s.LocalEndPoint);
            Thread.Sleep(1500);
            try { s.Send("HEAD / HTTP/1.1\r\nHost: 1.1.1.1\r\nConnection: close\r\n\r\n"u8); Console.Write(s.Receive(new byte[200]) > 0 ? "answer" : "closed"); }
            catch (SocketException e) { Console.Write(e.SocketErrorCode); }
            return 0;
        }
        if (a[0] == "burst")
        {
            var all = Enumerable.Range(0, count).Select(_ => new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)).ToArray();
            using var limit = new CancellationTokenSource(2500);
            if (a[5] == "plain") { foreach (var s in all) { s.Blocking = false; try { s.Connect(target); } catch (SocketException) { } } Thread.Sleep(1000); }
            else try { Task.WaitAll(all.Select(s => s.ConnectAsync(target, limit.Token).AsTask()).ToArray()); } catch (AggregateException) { }
            foreach (var s in all) { Console.Write((s.Connected ? "" : "!") + s.LocalEndPoint + " "); s.Dispose(); }
            return 0;
        }
        byte[] query = [0x12, 0x34, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, 7, .. "example"u8, 3, .. "com"u8, 0, 0, 1, 0, 1];
        if (a[0].StartsWith("udp"))
        {
            using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ReceiveTimeout = 1500 };
            int replies = 0;
            var buffer = new byte[600];
            for (int i = 0; i < count; i++)
            {
                try
                {
                    if (a[0] == "udpc") { if (i == 0) s.Connect(target); s.Send(query); s.Receive(buffer); }
                    else { EndPoint from = target; s.SendTo(query, target); s.ReceiveFrom(buffer, ref from); }
                    replies++;
                }
                catch (SocketException e) { Console.Write("!" + e.SocketErrorCode + " "); if (count == 1) return 0; }
                Thread.Sleep(gap);
            }
            Console.Write($"replies={replies}/{count}");
            return 0;
        }
        for (int i = 0; i < count; i++)
        {
            using var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                if (a[0] == "bound") s.Bind(new IPEndPoint(IPAddress.Parse(a[5]), 0));
                using var timeout = new CancellationTokenSource(2500);
                s.ConnectAsync(target, timeout.Token).AsTask().GetAwaiter().GetResult();
                Console.Write(s.LocalEndPoint + " ");
            }
            catch (Exception e) when (e is SocketException or OperationCanceledException) { Console.Write("!" + (e is SocketException x ? x.SocketErrorCode : "TimedOut") + " "); }
            if (gap > 0) Thread.Sleep(gap);
        }
        return 0;
    }
}
