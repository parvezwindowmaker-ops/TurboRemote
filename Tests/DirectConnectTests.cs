using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TurboCore;

// Connecting directly over the Internet without Tailscale: the viewer knocks through the directory, both sides open
// a path, the session runs over it. The directory and the address servers are local stand-ins.
class DirectConnectTests
{
    const string Key = "Tk0123456789ab#7Q";

    static string SandboxHost(string name, string settings, out Dictionary<string, string> env)
    {
        string dir = Path.Combine(TestKit.SandboxDir, name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "settings.txt"), "publicTunnel=off\r\n" + settings);
        env = new Dictionary<string, string> { { "TURBOREMOTE_DATA_DIR", dir } };
        return dir;
    }

    static Task<TurboLink> Dial(string id, string key, List<IPEndPoint> targets, int timeoutMs = 6000)
    {
        return PeerDialer.ConnectAsync(id, key, Task.FromResult(targets), timeoutMs, CancellationToken.None);
    }

    static List<IPEndPoint> PublishedPeers(string id, string key)
    {
        return SmartRouteEngine.ParsePeerEndPoints(SmartRouteEngine.ResolveHostTicketFromCloudAsync(id, key).Result);
    }

    static void Notes()
    {
        string url, secret, otherUrl, otherSecret;
        SmartRouteEngine.DeriveCloudDirectory("PC-ONE", Key, out url, out secret);
        SmartRouteEngine.DeriveCloudDirectory("PC-ONE", Key + "x", out otherUrl, out otherSecret);
        string note = PeerSignal.BuildKnock(0xABCDEF0123456789, new[] { NetAddress.ParseEndPoint("203.0.113.7:4000"), NetAddress.ParseEndPoint("[2001:db8::7]:4001"), NetAddress.ParseEndPoint("255.255.255.255:9") }, secret);
        Knock k = PeerSignal.ParseKnock(note, secret);
        TestKit.Check("a knock carries the viewer's addresses (and never a broadcast address)",
            k != null && k.Id == 0xABCDEF0123456789 && string.Join(" ", k.EndPoints) == "203.0.113.7:4000 [2001:db8::7]:4001", k == null ? "null" : string.Join(" ", k.EndPoints));
        TestKit.Check("a knock sealed with another key is ignored", PeerSignal.ParseKnock(note, otherSecret) == null, null);
        TestKit.Check("the note shows nothing in plain text", !note.Contains("203.0.113"), null);
        string ticket = SmartRouteEngine.EncryptTicketForCloud("KNOCK|0000000000000001|1.2.3.4:5", secret);
        TestKit.Check("one kind of note cannot pass as another", PeerSignal.ParseKnock(ticket.Replace("TRBO_TICKET_V2:", "TRBO_KNOCK_V1:"), secret) == null, null);
        TestKit.Check("garbage is ignored", PeerSignal.ParseKnock("TRBO_KNOCK_V1:%%%", secret) == null && PeerSignal.ParseKnock("", secret) == null, null);
        TestKit.Check("the knock topic does not give away the address topic, and differs per key",
            !url.Contains(PeerSignal.KnockTopic(secret).Substring(7)) && PeerSignal.KnockTopic(secret) != PeerSignal.KnockTopic(otherSecret), null);

        int sent = 0;
        for (long t = 0; t < 3600000; t += 5000) if (PeerDialer.MayKnock("topic-x", t)) sent++;
        TestKit.Check("an hour of retrying every 5 s knocks at most 35 times (the directory allows 250 a day)", sent >= 15 && sent <= 35, sent + " knocks");
        PeerDialer.Forgive("topic-x");
        TestKit.Check("after a session worked, the next drop may knock at once", PeerDialer.MayKnock("topic-x", 3600000), null);
    }

    static void Addresses()
    {
        Func<string, IPAddress> ip = IPAddress.Parse;
        TestKit.Check("an IPv4 peer of a dual-stack socket is seen as what it is",
            SharedAddressThrottle.IsSharedAddress(NetAddress.Normalize(ip("::ffff:127.0.0.1"))) && NetAddress.IsPrivate(ip("::ffff:192.168.1.5")) && NetAddress.IsPublic(ip("::ffff:8.8.8.8")), null);
        string[] isPublic = { "8.8.8.8", "2405:201:4000::1", "172.32.0.1", "1.1.1.1" }, notPublic = { "10.1.2.3", "172.31.255.1", "192.168.0.1", "169.254.1.1", "100.64.0.1", "127.0.0.1", "0.0.0.0", "224.0.0.1", "fe80::1", "fd00::1", "::1", "::", "ff02::1" };
        TestKit.Check("public and private addresses are told apart", isPublic.All(a => NetAddress.IsPublic(ip(a))) && !notPublic.Any(a => NetAddress.IsPublic(ip(a))),
            "wrong: " + string.Join(", ", isPublic.Where(a => !NetAddress.IsPublic(ip(a))).Concat(notPublic.Where(a => NetAddress.IsPublic(ip(a))))));
        TestKit.Check("wrong keys from one IPv6 customer count together", NetAddress.LockoutBucket(ip("2001:db8:1:2::5")) == NetAddress.LockoutBucket(ip("2001:db8:1:2:ffff::9")) &&
            NetAddress.LockoutBucket(ip("2001:db8:1:2::5")) != NetAddress.LockoutBucket(ip("2001:db8:1:3::5")) && NetAddress.LockoutBucket(ip("8.8.8.8")) == "8.8.8.8", null);
        TestKit.Check("...but the PCs of one's own network each for themselves", NetAddress.LockoutBucket(ip("fe80::1%7")) != NetAddress.LockoutBucket(ip("fe80::2%7")) &&
            NetAddress.LockoutBucket(ip("2001:db8:1:2::5"), true) != NetAddress.LockoutBucket(ip("2001:db8:1:2::9"), true), null);

        GuessThrottle guesses = new GuessThrottle(10);
        for (int i = 0; i < 10; i++) using (GuessThrottle.Turn t = guesses.CountOnly()) t.RecordResult(false);
        bool calm = guesses.DelayAfterFailures(guesses.FailureStreak) == TimeSpan.Zero;
        using (GuessThrottle.Turn t = guesses.CountOnly()) t.RecordResult(false);
        using (GuessThrottle.Turn t = guesses.WaitForTurnAsync(CancellationToken.None).Result) t.RecordResult(false);
        Stopwatch turn = Stopwatch.StartNew();
        using (GuessThrottle.Turn t = guesses.WaitForTurnAsync(CancellationToken.None).Result) t.RecordResult(true);
        TestKit.Check("wrong keys from many addresses slow the checks down together, and the right key ends that",
            calm && turn.ElapsedMilliseconds >= 1800 && turn.ElapsedMilliseconds < 4000 && guesses.FailureStreak == 0, turn.ElapsedMilliseconds + " ms after 12 wrong keys");
    }

    static void InProcess()
    {
        int links = 0;
        List<string> log = new List<string>();
        Action<TurboLink> echo = link =>
        {
            Interlocked.Increment(ref links);
            Task run = Task.Run(async () =>
            {
                byte[] b = new byte[65536];
                try { int n; while ((n = await link.Stream.ReadAsync(b, 0, b.Length, CancellationToken.None)) > 0) await link.Stream.WriteAsync(b, 0, n, CancellationToken.None); } catch { }
                link.Close();
            });
        };
        int changes = 0;
        PeerHost host = new PeerHost(0, new[] { "FAR-PC", "pc.example.com" }, Key, echo, l => { lock (log) log.Add(l); });
        host.Changed += () => Interlocked.Increment(ref changes);
        try
        {
            TestKit.Check("the Host learns its public address and listens for viewers", TestKit.WaitUntil(() => host.Readiness == PeerReadiness.Ready, 8000, 50),
                host.Readiness + ", address " + host.PublicEndPoint + ", streams " + TestKit.CloudDirectory.Streams);

            Stopwatch sw = Stopwatch.StartNew();
            TurboLink link = Dial("FAR-PC", Key, host.EndPoints()).Result;
            long ms = sw.ElapsedMilliseconds;
            byte[] data = new byte[300000], back = new byte[300000];
            new Random(1).NextBytes(data);
            Task w = link.Stream.WriteAsync(data, 0, data.Length, CancellationToken.None);
            int got = 0;
            while (got < back.Length) { Task<int> r = link.Stream.ReadAsync(back, got, back.Length - got, CancellationToken.None); if (!r.Wait(5000) || r.Result <= 0) break; got += r.Result; }
            TestKit.Check("a viewer that knows only the Host ID and key gets a direct connection", link.Connected && got == data.Length && back.SequenceEqual(data), "open after " + ms + " ms via " + link.RemoteText);
            link.Close();

            TurboLink byDomain = Dial("pc.example.com", Key, host.EndPoints()).Result;
            TestKit.Check("...and so does one that types the Host's own domain", byDomain.Connected, null);
            byDomain.Close();

            Exception e = null;
            sw.Restart();
            try { Dial("FAR-PC", "another-Key-123456", host.EndPoints(), 2000).Wait(); } catch (AggregateException ex) { e = ex.InnerException; }
            TestKit.Check("a wrong key opens nothing, and the Host does not even answer", e is TimeoutException && links == 2, (e == null ? "connected!" : e.Message) + " after " + sw.ElapsedMilliseconds + " ms, links " + links);

            // The directory repeats old notes when a Host subscribes again: they must not open anything.
            int before = links;
            TestKit.CloudDirectory.DropStreams();
            TestKit.WaitUntil(() => TestKit.CloudDirectory.Streams == 0, 3000, 20);
            bool again = TestKit.WaitUntil(() => TestKit.CloudDirectory.Streams > 0, 8000, 50);
            Thread.Sleep(500);
            TestKit.Check("after a dropped subscription the Host listens again and ignores notes it has seen", again && links == before, "links " + links);
            TurboLink after = Dial("FAR-PC", Key, host.EndPoints()).Result;
            TestKit.Check("...and new viewers still get through", after.Connected, null);
            after.Close();

            // The service is down for a moment.
            TestKit.CloudDirectory.RefuseWith = 503;
            TestKit.CloudDirectory.DropStreams();
            TestKit.Check("an outage of the directory is shown", TestKit.WaitUntil(() => host.Readiness == PeerReadiness.NoDirectory, 10000, 50), host.Readiness.ToString());
            e = null;
            try { Dial("FAR-PC", Key, host.EndPoints(), 5000).Wait(); } catch (AggregateException ex) { e = ex.InnerException; }
            TestKit.Check("...and the viewer gives this way up at once instead of waiting", e is IOException, e == null ? "connected!" : e.Message);
            TestKit.CloudDirectory.RefuseWith = 0;
            TestKit.Check("...and it recovers by itself", TestKit.WaitUntil(() => host.Readiness == PeerReadiness.Ready, 15000, 100), host.Readiness.ToString());

            // Another network: new public address.
            int changesBefore = changes;
            TestKit.Stun.Answer = f => new IPEndPoint(IPAddress.Parse("203.0.113.50"), 5050);
            TestKit.SecondStun.Answer = TestKit.Stun.Answer;
            host.AskAgain();
            TestKit.Check("a new public address is noticed at once and announced", TestKit.WaitUntil(() => changes > changesBefore && Equals(host.PublicEndPoint, NetAddress.ParseEndPoint("203.0.113.50:5050")), 4000, 50), "" + host.PublicEndPoint);

            // A router that uses another port towards every destination.
            TestKit.SecondStun.Answer = f => new IPEndPoint(IPAddress.Parse("203.0.113.50"), 6060);
            host.AskAgain();
            TestKit.Check("a router that makes direct connections hard is recognised", TestKit.WaitUntil(() => host.Readiness == PeerReadiness.Strict, 4000, 50), host.Readiness.ToString());

            TestKit.Stun.Answer = TestKit.SecondStun.Answer = f => null;
            for (int i = 0; i < 3; i++) { host.AskAgain(); Thread.Sleep(3300); }
            bool hasIPv6 = LocalAddresses.PublicIPv6().Count > 0;
            TestKit.Check("a network without UDP is recognised", hasIPv6 || host.Readiness == PeerReadiness.NoUdp, host.Readiness + (hasIPv6 ? " (this PC has IPv6, which is announced instead)" : ""));
        }
        finally
        {
            TestKit.Stun.Answer = TestKit.SecondStun.Answer = f => f;
            host.Dispose();
        }
        TestKit.Check("a stopped Host no longer listens", TestKit.WaitUntil(() => TestKit.CloudDirectory.Streams == 0, 5000, 50), TestKit.CloudDirectory.Streams + " streams");
    }

    static void RealHost()
    {
        Dictionary<string, string> env;
        SandboxHost("direct-host", "", out env);
        int port = TestKit.FreePort();
        string id = Environment.MachineName;
        List<IPEndPoint> peers;
        Process host = TestKit.StartApp("--host --port " + port + " --pin \"" + Key + "\"", env);
        try
        {
            peers = null;
            TestKit.Check("the Host program publishes a peer-to-peer address under its Host ID", TestKit.WaitUntil(() => (peers = PublishedPeers(id, Key)).Count > 0, 25000, 500), peers == null ? "none" : string.Join(" ", peers));
            TestKit.Check("...and says so in its window", TestKit.WaitUntil(() => Uia.FindText(Uia.Window(host), "Direct over the Internet: ready") != null, 8000), Uia.FindText(Uia.Window(host), "Direct over"));

            using (FakeViewer v = FakeViewer.Connect(Dial(id, Key, peers).Result, Key))
            {
                TestKit.Check("a viewer signs in over the direct connection", v.AuthText.StartsWith("OK|" + id), v.AuthText);
                v.SendSettings(4, true);
                TestKit.Check("...and receives the screen", TestKit.WaitUntil(() => v.Pictures > 0, 5000, 50), v.Pictures + " pictures, " + v.PictureBytes / 1024 + " KB");
                for (int i = 0; i < 12; i++) { v.Ping(); Thread.Sleep(1000); }
                TestKit.Check("...and stays connected", !v.WaitForClose(0), null);
                string line = Uia.ListItems(Uia.Window(host)).FirstOrDefault(l => l.Contains("peer-to-peer") && l.Contains("VERIFIED"));
                TestKit.Check("the Host's activity list names the way", line != null, line);
            }

            // The key is changed while a viewer is connected peer-to-peer (perhaps by that very viewer).
            using (FakeViewer v = FakeViewer.Connect(Dial(id, Key, peers).Result, Key))
            {
                v.SendSettings(4, true);
                int streams = TestKit.CloudDirectory.Streams;
                TestKit.Check("the Host has a 'New key' button", Uia.Invoke(Uia.Window(host), "New key"), null);
                for (int i = 0; i < 8; i++) { v.Ping(); Thread.Sleep(1000); }
                int before = v.Pictures;
                v.Send(PacketType.ForceFullFrame, new byte[0]);
                TestKit.Check("a new access key does not cut off a viewer who is connected directly", TestKit.WaitUntil(() => v.Pictures > before, 4000, 50) && !v.WaitForClose(0), null);
                Exception refused = null;
                try { Dial(id, Key, peers, 2500).Wait(); } catch (AggregateException ex) { refused = ex.InnerException; }
                TestKit.Check("...but the old key no longer gets anyone in", refused is TimeoutException, refused == null ? "connected!" : refused.Message);
            }
        }
        finally { TestKit.Kill(host); }

        host = TestKit.StartApp("--host --port " + port + " --pin \"" + Key + "\"", env);
        try
        {
            TestKit.WaitUntil(() => Uia.FindText(Uia.Window(host), "Direct over the Internet: ready") != null, 20000, 300);
            Thread.Sleep(2500);
            peers = PublishedPeers(id, Key);

            // The way a viewer really connects: by Host ID, whatever is best. Here that is the local network.
            var route = SmartRouteEngine.RaceFastestConnectionAsync(id, port, Key, CancellationToken.None).Result;
            TestKit.Check("on the same PC the local network is preferred over peer-to-peer and Tailscale", route.Value.Kind == RouteKind.Lan, route.Value.RouteLabel);
            route.Key.Close();

            // What a port open to the Internet has to put up with.
            for (int i = 0; i < 150; i++)
            {
                System.Net.Sockets.Socket c = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
                c.LingerState = new System.Net.Sockets.LingerOption(true, 0); // hangs up with a reset
                try { c.Connect(IPAddress.Loopback, port); } catch { }
                c.Close();
            }
            Func<string, bool> canSignIn = address => { try { using (FakeViewer v = FakeViewer.Connect(address, port, Key)) return v.AuthText.StartsWith("OK|"); } catch { return false; } };
            TestKit.Check("150 connections that hang up at once do not stop the Host", TestKit.WaitUntil(() => canSignIn("127.0.0.1"), 15000, 500), null);

            using (System.Net.Sockets.TcpClient big = new System.Net.Sockets.TcpClient())
            {
                big.Connect(IPAddress.Loopback, port);
                byte[] header = { 0x54, 0x52, 0x42, 0x4F, 2, 0, 0, 0, 3 }; // claims 48 MB
                Stopwatch sw = Stopwatch.StartNew();
                big.GetStream().Write(header, 0, header.Length);
                big.ReceiveTimeout = 5000;
                byte[] rest = new byte[500];
                bool closed = false;
                try { while (big.GetStream().Read(rest, 0, rest.Length) > 0) { } closed = true; } catch (IOException ex) { closed = !(ex.InnerException is System.Net.Sockets.SocketException) || ((System.Net.Sockets.SocketException)ex.InnerException).SocketErrorCode != System.Net.Sockets.SocketError.TimedOut; }
                TestKit.Check("a stranger who announces a huge packet is cut off at once", closed && sw.ElapsedMilliseconds < 3000, sw.ElapsedMilliseconds + " ms");
            }

            List<System.Net.Sockets.TcpClient> idle = new List<System.Net.Sockets.TcpClient>();
            for (int i = 0; i < 60; i++) { System.Net.Sockets.TcpClient c = new System.Net.Sockets.TcpClient(); try { c.Connect(IPAddress.Loopback, port); } catch { } idle.Add(c); }
            Thread.Sleep(500);
            IPAddress lan = LocalAddresses.PrivateIPv4().FirstOrDefault();
            bool direct = false;
            try { using (FakeViewer v = FakeViewer.Connect(Dial(id, Key, peers).Result, Key)) direct = v.AuthText.StartsWith("OK|"); } catch (Exception ex) { Console.WriteLine("      " + ex.GetBaseException().Message); }
            TestKit.Check("60 silent connections through a tunnel keep out neither this network nor peer-to-peer viewers", (lan == null || canSignIn(lan.ToString())) && direct, "direct: " + direct);
            foreach (System.Net.Sockets.TcpClient c in idle) c.Close();

            // Two wrong ways in.
            Exception e = null;
            try { FakeViewer.Connect(Dial(id, Key, peers).Result, "wrong-key-1234567"); } catch (Exception ex) { e = ex; }
            TestKit.Check("the sign-in itself still checks the key", e != null && e.Message.Contains("Invalid Access Key"), e == null ? "let in!" : e.Message);
        }
        finally { TestKit.Kill(host); }

        // A weak key keeps the PC off the Internet altogether.
        TestKit.WaitUntil(() => TestKit.CloudDirectory.Streams == 0, 5000, 100);
        SandboxHost("weak-host", "routerPort=on\r\nwebTunnel=quick\r\n", out env);
        TestKit.CloudDirectory.ResetCounts();
        Process weak = TestKit.StartApp("--host --port " + TestKit.FreePort() + " --pin 2580", env);
        try
        {
            TestKit.WaitUntil(() => Uia.HasName(Uia.Window(weak), "Stop sharing"), 15000);
            Thread.Sleep(5000);
            string say = Uia.FindText(Uia.Window(weak), "Direct over");
            TestKit.Check("with a weak key nothing is published, no tunnel starts and no viewer can knock",
                TestKit.CloudDirectory.Posts == 0 && TestKit.CloudDirectory.Streams == 0 && Process.GetProcessesByName("FakeCloudflared").Length == 0 && say != null && say.Contains("too weak"), say);
        }
        finally { TestKit.Kill(weak); }

        SandboxHost("direct-off", "direct=off\r\n", out env);
        Process off = TestKit.StartApp("--host --port " + TestKit.FreePort() + " --pin \"" + Key + "off\"", env);
        try
        {
            TestKit.WaitUntil(() => PublishedTicket(id, Key + "off") != null, 20000, 500);
            string ticket = PublishedTicket(id, Key + "off") ?? "";
            TestKit.Check("direct connections can be turned off", ticket.Length > 0 && !ticket.Contains("p2p://") && TestKit.CloudDirectory.Streams == 0, "streams " + TestKit.CloudDirectory.Streams);
        }
        finally { TestKit.Kill(off); }
    }

    static string PublishedTicket(string id, string key) { return SmartRouteEngine.ResolveHostTicketFromCloudAsync(id, key).Result; }

    static void RealViewer()
    {
        // A Host that can only be reached peer-to-peer: the directory knows nothing but its p2p address.
        FakeHost sessions = new FakeHost(TestKit.FreePort(), Key, "FAR-PC");
        sessions.StopListening();
        PeerHost peer = new PeerHost(0, new[] { "FAR-PC" }, Key, sessions.Serve, l => Console.WriteLine("      " + l));
        Process viewer = null;
        try
        {
            TestKit.WaitUntil(() => peer.Readiness == PeerReadiness.Ready, 8000, 50);
            string ticket = string.Join(",", peer.EndPoints().Select(p => PeerDialer.Scheme + p));
            SmartRouteEngine.PublishHostTicketToCloudAsync("FAR-PC", Key, ticket).Wait();
            viewer = TestKit.StartApp("--client --connect FAR-PC --port " + TestKit.FreePort() + " --pin \"" + Key + "\"");
            Stopwatch sw = Stopwatch.StartNew();
            bool up = TestKit.WaitUntil(() => sessions.SessionsAccepted == 1 && Uia.WindowTitle(viewer).Contains("peer-to-peer"), 25000, 100);
            TestKit.Check("the viewer program connects peer-to-peer by Host ID", up, Uia.WindowTitle(viewer));
            TestKit.Check("...and its status line says how", TestKit.WaitUntil(() => (Uia.FindText(Uia.Window(viewer), "●") ?? "").Contains("direct (peer-to-peer)"), 5000), Uia.FindText(Uia.Window(viewer), "●"));
            TestKit.Check("...and it tells the Host that it acknowledges pictures", TestKit.WaitUntil(() => sessions.Settings != null && sessions.Settings[3] == 1, 3000), null);

            sessions.CloseSession();
            sw.Restart();
            bool back = TestKit.WaitUntil(() => sessions.SessionsAccepted == 2, 15000, 50);
            TestKit.Check("a dropped direct session comes back by itself", back, sw.ElapsedMilliseconds + " ms");
        }
        finally
        {
            TestKit.Kill(viewer);
            peer.Dispose();
            sessions.Dispose();
        }
    }

    static int Main(string[] args)
    {
        TestKit.Init(args);
        Addresses();
        Notes();
        InProcess();
        RealHost();
        RealViewer();
        return TestKit.Summary();
    }
}
