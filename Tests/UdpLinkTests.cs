using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using TurboCore;

// The peer-to-peer stream over a simulated bad network: nothing lost, reordered or doubled for the app, good speed
// on lossy links, short queues, survives a change of address, ends cleanly, and ignores strangers.
class UdpLinkTests
{
    static readonly byte[] Key = { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 };
    static ulong _nextId = 0x1122334455667700;

    sealed class Pair : IDisposable
    {
        public UdpEndpoint ViewerEnd, HostEnd;
        public NetSim Net;
        public UdpLink Viewer, Host;
        public long OpenMs;

        public Pair(Action<NetSim> setup = null)
        {
            ViewerEnd = new UdpEndpoint();
            HostEnd = new UdpEndpoint();
            Net = new NetSim(HostEnd.LocalPort);
            if (setup != null) setup(Net);
            ulong id = _nextId++;
            Stopwatch sw = Stopwatch.StartNew();
            Task<UdpLink> h = UdpLink.AcceptAsync(HostEnd, id, Key, new[] { Net.HostSide }, 10000);
            Viewer = UdpLink.ConnectAsync(ViewerEnd, id, Key, new[] { Net.ViewerSide }, 10000, CancellationToken.None).Result;
            OpenMs = sw.ElapsedMilliseconds;
            Host = h.Wait(5000) ? h.Result : null;
        }

        public void Dispose()
        {
            ViewerEnd.Dispose();
            HostEnd.Dispose();
            Net.Dispose();
        }
    }

    static byte[] RandomBytes(int n, int seed)
    {
        byte[] b = new byte[n];
        new Random(seed).NextBytes(b);
        return b;
    }

    static async Task<string> ReadAllHash(Stream s, int expected, CancellationToken ct)
    {
        using (SHA256 sha = SHA256.Create())
        {
            byte[] buf = new byte[70000];
            int total = 0;
            while (total < expected)
            {
                int n = await s.ReadAsync(buf, 0, Math.Min(buf.Length, expected - total), ct);
                if (n <= 0) break;
                sha.TransformBlock(buf, 0, n, null, 0);
                total += n;
            }
            sha.TransformFinalBlock(buf, 0, 0);
            return total + ":" + BitConverter.ToString(sha.Hash);
        }
    }

    static string Hash(byte[] b) { using (SHA256 sha = SHA256.Create()) return b.Length + ":" + BitConverter.ToString(sha.ComputeHash(b)); }

    /// <summary>Sends data one way (and other data back at once); returns seconds, or -1 when something arrived wrong.</summary>
    static double Transfer(Pair p, int bytesToViewer, int bytesToHost, int timeoutMs, out string detail)
    {
        byte[] down = RandomBytes(bytesToViewer, 7), up = RandomBytes(bytesToHost, 8);
        CancellationTokenSource limit = new CancellationTokenSource(timeoutMs);
        Stopwatch sw = Stopwatch.StartNew();
        Task<string> gotDown = ReadAllHash(p.Viewer.Stream, down.Length, limit.Token);
        Task<string> gotUp = ReadAllHash(p.Host.Stream, up.Length, limit.Token);
        Task sendDown = p.Host.Stream.WriteAsync(down, 0, down.Length, limit.Token);
        Task sendUp = p.Viewer.Stream.WriteAsync(up, 0, up.Length, limit.Token);
        bool ok = false;
        try { ok = Task.WaitAll(new Task[] { gotDown, gotUp, sendDown, sendUp }, timeoutMs + 2000); } catch { }
        double s = sw.Elapsed.TotalSeconds;
        bool intact = ok && gotDown.Result == Hash(down) && gotUp.Result == Hash(up);
        detail = string.Format("{0:F2} s, {1:F1} Mbit/s down, {2} packets sent, {3} repeated, {4} dropped by the network, rtt {5:F0} ms, {6}",
            s, bytesToViewer * 8 / s / 1e6, p.Host.PacketsSent, p.Host.PacketsRepeated, p.Net.Dropped, p.Host.RttMs, intact ? "intact" : "WRONG OR INCOMPLETE");
        return intact ? s : -1;
    }

    static int Main(string[] args)
    {
        TestKit.Init(args);
        string d;
        double s;

        using (Pair p = new Pair())
        {
            TestKit.Check("opens a direct path", p.Host != null && p.Viewer.Connected && p.Host.Connected, p.OpenMs + " ms");
            s = Transfer(p, 20 * 1024 * 1024, 1024 * 1024, 60000, out d);
            TestKit.Check("clean network: 20 MB down and 1 MB up at once arrive intact", s > 0, d);
        }

        using (Pair p = new Pair(n => { n.OneWayMs = 25; n.JitterMs = 8; n.Loss = 0.03; n.Duplicate = 0.01; n.BytesPerSecond = 2.5e6; }))
        {
            s = Transfer(p, 8 * 1024 * 1024, 200 * 1024, 60000, out d);
            TestKit.Check("3% loss, jitter, duplicates, 50 ms: 8 MB arrive intact at over half of the 20 Mbit/s link", s > 0 && s < 6.8, d);
        }

        using (Pair p = new Pair(n => { n.OneWayMs = 40; n.Loss = 0.10; n.BytesPerSecond = 1.0e6; }))
        {
            s = Transfer(p, 2 * 1024 * 1024, 50 * 1024, 60000, out d);
            TestKit.Check("10% loss, 80 ms (bad mobile link): 2 MB arrive intact at over 40% of 8 Mbit/s", s > 0 && s < 5.3, d);
            // One way only now: what the viewer sends are answers.
            long up = p.Net.BytesFromViewer, down = p.Net.BytesFromHost, packets = p.Net.PacketsFromViewer;
            Transfer(p, 2 * 1024 * 1024, 1, 60000, out d);
            up = p.Net.BytesFromViewer - up; down = p.Net.BytesFromHost - down; packets = p.Net.PacketsFromViewer - packets;
            TestKit.Check("...and the answers need little upload even on such a link", up < down * 0.12, (up * 100.0 / down).ToString("F1") + "% of the download, " + up / Math.Max(1, packets) + " bytes each");
        }

        // A slow link with a huge queue (typical cheap router). TCP fills it and everything then takes a second.
        using (Pair p = new Pair(n => { n.OneWayMs = 15; n.BytesPerSecond = 1.25e6; n.QueueBytes = 2 * 1024 * 1024; }))
        {
            CancellationTokenSource stop = new CancellationTokenSource();
            Task flood = Task.Run(async () =>
            {
                byte[] block = RandomBytes(32768, 3);
                try { while (true) await p.Host.Stream.WriteAsync(block, 0, block.Length, stop.Token); } catch { }
            });
            Task drain = Task.Run(async () => { byte[] b = new byte[65536]; try { while (await p.Viewer.Stream.ReadAsync(b, 0, b.Length, stop.Token) > 0) { } } catch { } });
            Thread.Sleep(4000);
            List<double> rtts = new List<double>();
            for (int i = 0; i < 40; i++) { rtts.Add(p.Host.RttMs); Thread.Sleep(50); }
            rtts.Sort();
            stop.Cancel();
            TestKit.Check("a file transfer on a 10 Mbit/s link with a 1.7 s queue keeps the round trip under 100 ms (30 ms when idle)",
                rtts[rtts.Count / 2] < 100, "median " + rtts[rtts.Count / 2].ToString("F0") + " ms, worst " + rtts[rtts.Count - 1].ToString("F0") + " ms, estimate " + p.Host.MegabitsPerSecond.ToString("F1") + " Mbit/s");
        }

        // Small messages on a lossy path: the last packet of a burst must not wait for a long timeout.
        using (Pair p = new Pair(n => { n.OneWayMs = 20; n.Loss = 0.05; }))
        {
            Transfer(p, 1024 * 1024, 1000, 30000, out d); // lets it learn that the path is lossy
            List<double> times = new List<double>();
            byte[] msg = new byte[100], back = new byte[100];
            for (int i = 0; i < 150; i++)
            {
                Stopwatch one = Stopwatch.StartNew();
                p.Viewer.Stream.WriteAsync(msg, 0, 100, CancellationToken.None).Wait();
                int got = 0;
                while (got < 100) got += p.Host.Stream.ReadAsync(back, got, 100 - got, CancellationToken.None).Result;
                times.Add(one.Elapsed.TotalMilliseconds);
                Thread.Sleep(5);
            }
            times.Sort();
            TestKit.Check("5% loss: 100-byte messages arrive in ~20 ms, the slowest 2% within 160 ms", times[75] < 45 && times[147] < 160,
                string.Format("median {0:F0} ms, p95 {1:F0} ms, p98 {2:F0} ms, worst {3:F0} ms", times[75], times[142], times[147], times[149]));
        }

        using (Pair p = new Pair(n => { n.OneWayMs = 10; }))
        {
            IPEndPoint before = p.Host.RemoteEndPoint;
            p.Net.MoveViewer();
            Stopwatch moved = Stopwatch.StartNew();
            s = Transfer(p, 500 * 1024, 100 * 1024, 15000, out d);
            TestKit.Check("the viewer's public address changes mid-session: the same session goes on", s > 0 && !p.Host.RemoteEndPoint.Equals(before),
                before + " -> " + p.Host.RemoteEndPoint + " after " + moved.ElapsedMilliseconds + " ms; " + d);

            p.Net.Down = true;
            Thread.Sleep(4000);
            p.Net.Down = false;
            s = Transfer(p, 200 * 1024, 20 * 1024, 15000, out d);
            TestKit.Check("a 4 s outage is survived", s > 0, d);

            p.Net.Down = true;
            Stopwatch dead = Stopwatch.StartNew();
            byte[] b = new byte[10];
            Exception v = null, h = null;
            try { p.Viewer.Stream.ReadAsync(b, 0, 10, CancellationToken.None).Wait(20000); } catch (AggregateException ex) { v = ex.InnerException; }
            try { p.Host.Stream.ReadAsync(b, 0, 10, CancellationToken.None).Wait(5000); } catch (AggregateException ex) { h = ex.InnerException; }
            TestKit.Check("a dead path is noticed by both sides after about 10 s", v is IOException && h is IOException && dead.ElapsedMilliseconds > 8000 && dead.ElapsedMilliseconds < 14000,
                dead.ElapsedMilliseconds + " ms, viewer: " + (v == null ? "nothing" : v.Message) + ", host: " + (h == null ? "nothing" : h.Message));
        }

        // Two ways to the same Host (its LAN address and its public one); the better one disappears in mid-session.
        using (UdpEndpoint v = new UdpEndpoint())
        using (UdpEndpoint h = new UdpEndpoint())
        using (NetSim near = new NetSim(h.LocalPort) { OneWayMs = 2 })
        using (NetSim far = new NetSim(h.LocalPort) { OneWayMs = 25 })
        {
            ulong id = _nextId++;
            Task<UdpLink> accept = UdpLink.AcceptAsync(h, id, Key, new[] { near.HostSide, far.HostSide }, 8000);
            UdpLink viewer = UdpLink.ConnectAsync(v, id, Key, new[] { far.ViewerSide, near.ViewerSide }, 8000, CancellationToken.None).Result;
            UdpLink host = accept.Result;
            TestKit.Check("with two ways in, the quicker one is taken", viewer.RemoteEndPoint.Equals(near.ViewerSide), viewer.RemoteEndPoint + " (near " + near.ViewerSide + ")");
            Thread.Sleep(2500);
            near.Down = true;
            Stopwatch over = Stopwatch.StartNew();
            byte[] m = new byte[50000], got = new byte[50000];
            new Random(6).NextBytes(m);
            Task send = host.Stream.WriteAsync(m, 0, m.Length, CancellationToken.None);
            int at = 0;
            try { while (at < got.Length) { Task<int> r = viewer.Stream.ReadAsync(got, at, got.Length - at, CancellationToken.None); if (!r.Wait(9000) || r.Result <= 0) break; at += r.Result; } } catch (AggregateException) { }
            TestKit.Check("when it dies the session changes over to the other within seconds", got.SequenceEqual(m) && over.ElapsedMilliseconds < 7000 && viewer.RemoteEndPoint.Equals(far.ViewerSide), over.ElapsedMilliseconds + " ms, now " + viewer.RemoteEndPoint);
        }

        // The Host writes a refusal and closes: the viewer must still read it, then see the end.
        using (Pair p = new Pair(n => { n.OneWayMs = 15; n.Loss = 0.15; }))
        {
            byte[] last = RandomBytes(100000, 9);
            Task<string> read = Task.Run(() => ReadAllHash(p.Viewer.Stream, last.Length, CancellationToken.None));
            p.Host.Stream.WriteAsync(last, 0, last.Length, CancellationToken.None).Wait();
            p.Host.Close();
            bool all = read.Wait(8000) && read.Result == Hash(last);
            Task<int> end = p.Viewer.Stream.ReadAsync(new byte[10], 0, 10, CancellationToken.None);
            bool ended = false;
            try { ended = end.Wait(5000) && end.Result == 0; } catch { }
            TestKit.Check("what was written before Close still arrives (15% loss), then the end of the stream", all && ended, "all data: " + all + ", end: " + ended);
            p.Viewer.Close();
            TestKit.Check("...and both ends forget the link", TestKit.WaitUntil(() => p.HostEnd.LinkCount == 0 && p.ViewerEnd.LinkCount == 0, 6000, 50),
                p.HostEnd.LinkCount + " and " + p.ViewerEnd.LinkCount + " left");
        }

        using (Pair p = new Pair())
        {
            CancellationTokenSource c = new CancellationTokenSource(200);
            Exception e = null;
            Stopwatch t = Stopwatch.StartNew();
            try { p.Viewer.Stream.ReadAsync(new byte[10], 0, 10, c.Token).Wait(3000); } catch (AggregateException ex) { e = ex.InnerException; }
            TestKit.Check("a waiting read ends when cancelled", e is OperationCanceledException && t.ElapsedMilliseconds < 1500, t.ElapsedMilliseconds + " ms, " + (e == null ? "no error" : e.GetType().Name));
            c = new CancellationTokenSource(500);
            e = null;
            t.Restart();
            byte[] lots = new byte[40 * 1024 * 1024]; // nobody reads it
            try { p.Viewer.Stream.WriteAsync(lots, 0, lots.Length, c.Token).Wait(5000); } catch (AggregateException ex) { e = ex.InnerException; }
            TestKit.Check("a write nobody reads blocks (no endless memory) and ends when cancelled", e is OperationCanceledException && t.ElapsedMilliseconds < 3000,
                t.ElapsedMilliseconds + " ms, " + (e == null ? "no error" : e.GetType().Name));

            // The same link goes on once the reader catches up.
            CancellationTokenSource any = new CancellationTokenSource(15000);
            byte[] sink = new byte[65536];
            Task<int> more = p.Host.Stream.ReadAsync(sink, 0, sink.Length, any.Token);
            TestKit.Check("...and the data already sent can still be read", more.Wait(5000) && more.Result > 0, null);
        }

        // The Host gets another access key: the old listener hands its socket to a successor.
        using (Pair p = new Pair())
        {
            p.HostEnd.Retire();
            s = Transfer(p, 200 * 1024, 20 * 1024, 10000, out d);
            TestKit.Check("a retired socket keeps its open sessions", s > 0, d);
            p.Viewer.Close();
            p.Host.Close();
            TestKit.Check("...and closes after the last one", TestKit.WaitUntil(() => { try { p.HostEnd.AskStunAsync(new IPEndPoint(IPAddress.Loopback, 9), 50, CancellationToken.None).Wait(); return p.HostEnd.LinkCount == 0; } catch { return true; } }, 6000, 100), null);
        }

        // Nobody there, and packets from strangers.
        using (UdpEndpoint lone = new UdpEndpoint())
        {
            Stopwatch t = Stopwatch.StartNew();
            Exception e = null;
            IPEndPoint nobody = new IPEndPoint(IPAddress.Loopback, TestKit.FreePort());
            try { UdpLink.ConnectAsync(lone, 42, Key, new[] { nobody }, 1500, CancellationToken.None).Wait(); } catch (AggregateException ex) { e = ex.InnerException; }
            TestKit.Check("no way through: TimeoutException at the time limit", e is TimeoutException && t.ElapsedMilliseconds >= 1400 && t.ElapsedMilliseconds < 3000, t.ElapsedMilliseconds + " ms");
            TestKit.Check("...and nothing is left behind", lone.LinkCount == 0, null);
            CancellationTokenSource c = new CancellationTokenSource(200);
            t.Restart();
            e = null;
            try { UdpLink.ConnectAsync(lone, 43, Key, new[] { nobody }, 8000, c.Token).Wait(); } catch (AggregateException ex) { e = ex.InnerException; }
            TestKit.Check("Stop ends the attempt at once", e is OperationCanceledException && t.ElapsedMilliseconds < 1000, t.ElapsedMilliseconds + " ms, " + (e == null ? "no error" : e.GetType().Name));
        }

        using (UdpEndpoint a = new UdpEndpoint())
        using (UdpEndpoint b = new UdpEndpoint())
        {
            byte[] wrong = (byte[])Key.Clone();
            wrong[0] ^= 1;
            Task<UdpLink> host = UdpLink.AcceptAsync(b, 77, Key, new[] { new IPEndPoint(IPAddress.Loopback, a.LocalPort) }, 1500);
            Exception e = null;
            try { UdpLink.ConnectAsync(a, 77, wrong, new[] { new IPEndPoint(IPAddress.Loopback, b.LocalPort) }, 1200, CancellationToken.None).Wait(); } catch (AggregateException ex) { e = ex.InnerException; }
            TestKit.Check("a peer that cannot sign its packets gets no link", e is TimeoutException && host.Result == null, e == null ? "connected!" : e.GetType().Name);

            using (UdpClient stranger = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            {
                Random r = new Random(4);
                for (int i = 0; i < 2000; i++)
                {
                    byte[] junk = new byte[r.Next(0, 1400)];
                    r.NextBytes(junk);
                    if (junk.Length > 0 && i % 2 == 0) junk[0] = new byte[] { 0xD1, 0xD2, 0xA1, 0xB1, 1 }[r.Next(5)];
                    stranger.Send(junk, junk.Length, new IPEndPoint(IPAddress.Loopback, b.LocalPort));
                }
                stranger.Client.ReceiveTimeout = 300;
                bool answered = true;
                IPEndPoint from = null;
                try { stranger.Receive(ref from); } catch (SocketException) { answered = false; }
                TestKit.Check("a port scan gets no answer", !answered, null);
            }
            Task<UdpLink> ok = UdpLink.AcceptAsync(b, 78, Key, new IPEndPoint[0], 3000);
            UdpLink v = UdpLink.ConnectAsync(a, 78, Key, new[] { new IPEndPoint(IPAddress.Loopback, b.LocalPort) }, 3000, CancellationToken.None).Result;
            TestKit.Check("...and afterwards links still open, also towards an address the Host was not told", ok.Wait(2000) && ok.Result != null && v.Connected, null);
        }

        // STUN answers
        byte[] xor = { 1, 1, 0, 12, 0x21, 0x12, 0xA4, 0x42, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x20, 0, 8, 0, 1, 0x11 ^ 0x21, 0x22 ^ 0x12, 203 ^ 0x21, 0 ^ 0x12, 113 ^ 0xA4, 9 ^ 0x42 };
        IPEndPoint ep = UdpEndpoint.ParseStunAddress(xor, xor.Length);
        TestKit.Check("reads the public address from a STUN answer", ep != null && ep.ToString() == "203.0.113.9:" + 0x1122, ep == null ? "null" : ep.ToString());
        bool safe = true;
        Random rr = new Random(1);
        for (int i = 0; i < 20000 && safe; i++)
        {
            byte[] junk = new byte[rr.Next(20, 80)];
            rr.NextBytes(junk);
            junk[2] = 0;
            try { UdpEndpoint.ParseStunAddress(junk, junk.Length); } catch (Exception ex) { safe = false; Console.WriteLine("      " + ex); }
        }
        TestKit.Check("broken STUN answers are ignored", safe, null);

        return TestKit.Summary();
    }
}
