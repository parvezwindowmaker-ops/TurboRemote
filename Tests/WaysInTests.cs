using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using TurboCore;

// The optional ways into a Host: web tunnel (Cloudflare or an own web server), a port opened on the router (UPnP and
// NAT-PMP), and an own domain kept up to date (DuckDNS, Cloudflare, any provider with an update address).
// The router and the providers are small stand-ins on 127.0.0.1.
class WaysInTests
{
    const string Key = "Tk0123456789ab#7Q";

    /// <summary>A web server that hands each request to the test.</summary>
    sealed class FakeWeb : IDisposable
    {
        public sealed class Request { public string Method, Path, Body; public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); }
        private readonly TcpListener _l = new TcpListener(IPAddress.Loopback, 0);
        private readonly Func<Request, KeyValuePair<int, string>> _answer;
        public readonly List<Request> Seen = new List<Request>();
        public string Url { get { return "http://127.0.0.1:" + ((IPEndPoint)_l.LocalEndpoint).Port; } }

        public FakeWeb(Func<Request, KeyValuePair<int, string>> answer)
        {
            _answer = answer;
            _l.Start();
            new Thread(() =>
            {
                while (true)
                {
                    TcpClient c;
                    try { c = _l.AcceptTcpClient(); } catch { return; }
                    ThreadPool.QueueUserWorkItem(_ => { try { Serve(c); } catch { } finally { c.Close(); } });
                }
            }) { IsBackground = true }.Start();
        }

        private void Serve(TcpClient c)
        {
            NetworkStream s = c.GetStream();
            s.ReadTimeout = 5000;
            StringBuilder head = new StringBuilder();
            while (!head.ToString().EndsWith("\r\n\r\n")) { int b = s.ReadByte(); if (b < 0) return; head.Append((char)b); }
            string[] lines = head.ToString().Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
            Request r = new Request { Method = lines[0].Split(' ')[0], Path = lines[0].Split(' ')[1] };
            foreach (string l in lines.Skip(1)) r.Headers[l.Substring(0, l.IndexOf(':'))] = l.Substring(l.IndexOf(':') + 1).Trim();
            int length = r.Headers.ContainsKey("Content-Length") ? int.Parse(r.Headers["Content-Length"]) : 0;
            byte[] body = new byte[length];
            for (int n = 0; n < length; ) n += s.Read(body, n, length - n);
            r.Body = Encoding.UTF8.GetString(body);
            lock (Seen) Seen.Add(r);
            KeyValuePair<int, string> a = _answer(r);
            byte[] text = Encoding.UTF8.GetBytes(a.Value);
            byte[] h = Encoding.ASCII.GetBytes("HTTP/1.1 " + a.Key + " X\r\nContent-Length: " + text.Length + "\r\nConnection: close\r\n\r\n");
            s.Write(h, 0, h.Length);
            s.Write(text, 0, text.Length);
        }

        public Request[] All() { lock (Seen) return Seen.ToArray(); }
        public void Dispose() { _l.Stop(); }
    }

    static KeyValuePair<int, string> Say(int status, string text) { return new KeyValuePair<int, string>(status, text); }

    // ------------------------------------------------------------------ web sockets

    static string RawRequest(int port, string request)
    {
        using (TcpClient c = new TcpClient())
        {
            c.Connect(IPAddress.Loopback, port);
            byte[] b = Encoding.ASCII.GetBytes(request);
            c.GetStream().Write(b, 0, b.Length);
            c.ReceiveTimeout = 3000;
            byte[] a = new byte[2000];
            try { return Encoding.ASCII.GetString(a, 0, c.GetStream().Read(a, 0, a.Length)); } catch (IOException) { return ""; }
        }
    }

    static void WebSockets()
    {
        List<TurboLink> got = new List<TurboLink>();
        using (WebSocketServer door = new WebSocketServer(0, l => { lock (got) got.Add(l); }))
        {
            string url = "ws://127.0.0.1:" + door.Port + "/";
            using (TurboLink viewer = WebSocketClientLink.ConnectAsync(url, CancellationToken.None).Result)
            {
                TestKit.WaitUntil(() => { lock (got) return got.Count == 1; }, 3000, 20);
                TurboLink host = got[0];
                // Every frame-length form (below 126, below 64 KB, above) in both directions, in awkward pieces.
                Random r = new Random(3);
                bool ok = true;
                foreach (int size in new[] { 1, 9, 125, 126, 127, 65535, 65536, 300000, 5 })
                {
                    byte[] data = new byte[size];
                    r.NextBytes(data);
                    foreach (TurboLink[] way in new[] { new[] { viewer, host }, new[] { host, viewer } })
                    {
                        Task send = way[0].Stream.WriteAsync(data, 0, size, CancellationToken.None);
                        byte[] back = new byte[size];
                        int at = 0;
                        while (at < size)
                        {
                            Task<int> read = way[1].Stream.ReadAsync(back, at, Math.Min(size - at, 1 + r.Next(70000)), CancellationToken.None);
                            if (!read.Wait(5000) || read.Result <= 0) break;
                            at += read.Result;
                        }
                        ok &= at == size && back.SequenceEqual(data);
                    }
                }
                TestKit.Check("a web-socket connection carries any bytes both ways", ok, null);
                viewer.Close();
                Task<int> end = host.Stream.ReadAsync(new byte[10], 0, 10, CancellationToken.None);
                bool ended = false;
                try { ended = end.Wait(5000) && end.Result == 0; } catch { ended = true; }
                TestKit.Check("...and the Host sees when it ends", ended && !host.Connected, null);
            }
            TestKit.Check("an ordinary web request is turned away politely", RawRequest(door.Port, "GET / HTTP/1.1\r\nHost: x\r\n\r\n").StartsWith("HTTP/1.1 426"), null);
            string upgrade = "GET / HTTP/1.1\r\nHost: x\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n";
            TestKit.Check("the answer to an upgrade follows the standard", RawRequest(door.Port, upgrade + "\r\n").Contains("s3pPLMBiTxaQ9kYGzzhZRbK+xOo="), null);
            TestKit.Check("a web page open on this PC cannot use the door", RawRequest(door.Port, upgrade + "Origin: https://evil.example\r\n\r\n").StartsWith("HTTP/1.1 426"), null);
            TestKit.Check("the door is closed to other PCs", !LocalAddresses.PrivateIPv4().Any(a => { try { using (TcpClient c = new TcpClient()) return c.ConnectAsync(a, door.Port).Wait(1500); } catch { return false; } }), null);
        }
    }

    static void WebTunnel()
    {
        TestKit.Check("finds the random address in cloudflared's output",
            CloudflareTunnel.ParseQuickTunnelName("INF |  https://Four-words-1.trycloudflare.com   |") == "four-words-1.trycloudflare.com" &&
            CloudflareTunnel.ParseQuickTunnelName("Requesting new quick Tunnel on api (https://api.trycloudflare.com)") == null && CloudflareTunnel.ParseQuickTunnelName(null) == null, null);

        string dir = Path.Combine(TestKit.SandboxDir, "web-host");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "settings.txt"), "publicTunnel=off\r\ndirect=off\r\nwebTunnel=quick\r\n");
        int port = TestKit.FreePort();
        Process host = TestKit.StartApp("--host --port " + port + " --pin \"" + Key + "\"", new Dictionary<string, string> { { "TURBOREMOTE_DATA_DIR", dir } });
        try
        {
            string ticket = null;
            bool published = TestKit.WaitUntil(() => (ticket = SmartRouteEngine.ResolveHostTicketFromCloudAsync(Environment.MachineName, Key).Result ?? "").Contains("wss://four-random-test-words.trycloudflare.com"), 25000, 500);
            TestKit.Check("the Host opens the web tunnel and publishes its address", published, ticket);

            // What Cloudflare would do: pass the viewer's web socket on to the door. The route list says "Tunnel only".
            Stopwatch sw = Stopwatch.StartNew();
            var route = SmartRouteEngine.RaceFastestConnectionAsync("ws://127.0.0.1:" + (port + 1), port, Key, CancellationToken.None, false, RoutePreference.Relay).Result;
            using (FakeViewer v = FakeViewer.Connect(route.Key, Key))
            {
                v.SendSettings(4, true);
                TestKit.Check("a viewer signs in through it and sees the screen", TestKit.WaitUntil(() => v.Pictures > 0, 5000, 50) && route.Value.Kind == RouteKind.Relay, v.AuthText + ", connected after " + sw.ElapsedMilliseconds + " ms");
            }
            Process[] tunnels = Process.GetProcessesByName("FakeCloudflared");
            TestKit.Check("one tunnel program runs", tunnels.Length == 1, tunnels.Length + " running");
            host.Kill(); // not closed: killed
            TestKit.Check("...and ends with the Host even when that is killed", TestKit.WaitUntil(() => Process.GetProcessesByName("FakeCloudflared").Length == 0, 5000, 50), null);
        }
        finally { TestKit.Kill(host); }

        List<string> log = new List<string>();
        Action<string> add = l => { lock (log) log.Add(l); };
        string exe = CloudflareTunnel.FindProgram();
        using (CloudflareTunnel own = new CloudflareTunnel(exe, 1, "office.example.com", "good-token", add))
            TestKit.Check("an own Cloudflare tunnel is open under the own domain", TestKit.WaitUntil(() => own.Url == "wss://office.example.com", 5000, 50), own.Url);
        using (CloudflareTunnel bad = new CloudflareTunnel(exe, 1, "office.example.com", "bad-token", add))
        {
            bool said = TestKit.WaitUntil(() => { lock (log) return log.Any(l => l.Contains("token is not valid")); }, 5000, 50);
            TestKit.Check("a wrong token is explained, and no address is claimed", said && bad.Url == "", string.Join(" | ", log));
        }
        Environment.SetEnvironmentVariable("FAKE_CLOUDFLARED_LIFE_MS", "700");
        int opened = 0;
        using (CloudflareTunnel dropping = new CloudflareTunnel(exe, 1, "", "", add))
        {
            dropping.Changed += () => { if (dropping.Url.Length > 0) Interlocked.Increment(ref opened); };
            TestKit.Check("a tunnel that ends is opened again", TestKit.WaitUntil(() => opened >= 2, 15000, 100), opened + " times open");
        }
        Environment.SetEnvironmentVariable("FAKE_CLOUDFLARED_LIFE_MS", null);
        Thread.Sleep(500);
        TestKit.Check("no tunnel program is left over", Process.GetProcessesByName("FakeCloudflared").Length == 0, null);
    }

    // ------------------------------------------------------------------ router

    const string Description = "<?xml version=\"1.0\"?><root xmlns=\"urn:schemas-upnp-org:device-1-0\"><device><deviceList><device><serviceList>" +
        "<service><serviceType>urn:schemas-upnp-org:service:Layer3Forwarding:1</serviceType><controlURL>/no</controlURL></service>" +
        "<service><serviceType>urn:schemas-upnp-org:service:WANIPConnection:1</serviceType><controlURL>/ctl</controlURL></service></serviceList></device></deviceList></device></root>";

    static string Fault(int code) { return "<s:Envelope><s:Body><s:Fault><detail><UPnPError><errorCode>" + code + "</errorCode></UPnPError></detail></s:Fault></s:Body></s:Envelope>"; }
    static string Arg(string body, string name) { return Regex.Match(body, "<" + name + ">([^<]*)<").Groups[1].Value; }

    static void Router()
    {
        Dictionary<string, string> mapped = new Dictionary<string, string>(); // "TCP 9876" -> "client:port lease"
        string outside = "203.0.113.20";
        bool onlyPermanent = false, refuse = false;
        int slowMs = 0;
        HashSet<string> taken = new HashSet<string>();
        using (FakeWeb router = new FakeWeb(r =>
        {
            if (r.Path == "/desc.xml") return Say(200, Description);
            string action = Regex.Match(r.Headers.ContainsKey("SOAPAction") ? r.Headers["SOAPAction"] : "", "#(\\w+)").Groups[1].Value;
            if (r.Path != "/ctl") return Say(404, "");
            if (slowMs > 0) Thread.Sleep(slowMs);
            lock (mapped)
            {
                string slot = Arg(r.Body, "NewProtocol") + " " + Arg(r.Body, "NewExternalPort");
                if (action == "GetExternalIPAddress") return Say(200, "<x><u:GetExternalIPAddressResponse><NewExternalIPAddress>" + outside + "</NewExternalIPAddress></u:GetExternalIPAddressResponse></x>");
                if (action == "AddPortMapping")
                {
                    if (refuse) return Say(500, Fault(606));
                    if (taken.Contains(slot)) return Say(500, Fault(718));
                    if (onlyPermanent && Arg(r.Body, "NewLeaseDuration") != "0") return Say(500, Fault(725));
                    mapped[slot] = Arg(r.Body, "NewInternalClient") + ":" + Arg(r.Body, "NewInternalPort") + " " + Arg(r.Body, "NewLeaseDuration");
                    return Say(200, "<ok/>");
                }
                if (action == "DeletePortMapping") { mapped.Remove(slot); return Say(200, "<ok/>"); }
                return Say(500, Fault(401));
            }
        }))
        {
            PortMapper.UpnpLocationOverride = router.Url + "/desc.xml";
            List<string> log = new List<string>();
            Action<string> add = l => { lock (log) log.Add(l); };
            Func<IPAddress> seen = () => IPAddress.Parse("203.0.113.20");

            PortMapper m = new PortMapper(9876, seen, add);
            TestKit.Check("UPnP: opens the port", TestKit.WaitUntil(() => m.State == PortState.Open, 8000, 50) && m.External.ToString() == "203.0.113.20:9876" && mapped["TCP 9876"] == "127.0.0.1:9876 3600" && mapped.ContainsKey("UDP 9876"),
                m.State + " " + m.External + " " + string.Join(", ", mapped));
            m.Stop(true);
            TestKit.Check("UPnP: closes it again", mapped.Count == 0, string.Join(", ", mapped));

            onlyPermanent = true;
            taken.Add("TCP 9876");
            m = new PortMapper(9876, seen, add);
            TestKit.Check("UPnP: another PC has the port, and the router knows only permanent ones: takes another outside port",
                TestKit.WaitUntil(() => m.State == PortState.Open, 8000, 50) && m.External.Port >= 20000 && mapped["TCP " + m.External.Port] == "127.0.0.1:9876 0", m.State + " " + m.External);
            m.Stop(true);
            TestKit.Check("...and removes that one too (it would stay for ever)", mapped.Count == 0, string.Join(", ", mapped));

            outside = "100.70.1.2";
            m = new PortMapper(9876, seen, add);
            TestKit.Check("a shared provider address is recognised and not offered to viewers", TestKit.WaitUntil(() => m.State == PortState.SharedAddress, 8000, 50), m.State + ": " + log.LastOrDefault());
            m.Stop(true);
            outside = "203.0.113.99"; // public, but the Internet sees another one: two routers in a row
            m = new PortMapper(9876, seen, add);
            TestKit.Check("a second router in front is recognised", TestKit.WaitUntil(() => m.State == PortState.SharedAddress, 8000, 50), m.State.ToString());
            m.Stop(true);

            refuse = true;
            m = new PortMapper(9876, seen, add);
            TestKit.Check("a router that refuses is explained", TestKit.WaitUntil(() => m.State == PortState.NotSupported, 8000, 50) && log.Last().Contains("forward TCP port 9876"), log.Last());
            m.Stop(true);

            // Wi-Fi comes up while the Host is still asking in vain: it must ask again at once, not in 5 minutes.
            outside = "203.0.113.20";
            onlyPermanent = false;
            taken.Clear();
            slowMs = 700;
            m = new PortMapper(9876, seen, add);
            Thread.Sleep(400); // the first attempt is under way
            refuse = false;
            m.AskAgain();
            slowMs = 0;
            TestKit.Check("a network change during an attempt is not missed", TestKit.WaitUntil(() => m.State == PortState.Open, 10000, 50), m.State.ToString());
            m.AskAgain();
            m.Stop(true);
            TestKit.Check("...and stopping right after one still closes the port", TestKit.WaitUntil(() => { lock (mapped) return mapped.Count == 0; }, 4000, 50), string.Join(", ", mapped));

            PortMapper.UpnpLocationOverride = "http://127.0.0.1:" + TestKit.FreePort() + "/desc.xml";
            m = new PortMapper(9876, seen, add);
            TestKit.Check("no such router at all", TestKit.WaitUntil(() => m.State == PortState.NotSupported, 12000, 50), m.State.ToString());
            m.Stop(true);
        }

        string type, control;
        TestKit.Check("a description that points to another device is not followed",
            !PortMapper.FindConnectionService(Description.Replace("/ctl", "http://192.0.2.1/ctl"), "http://192.168.1.1/desc.xml", out type, out control) &&
            PortMapper.FindConnectionService(Description, "http://192.168.1.1:5000/desc.xml", out type, out control) && control == "http://192.168.1.1:5000/ctl", control);
        bool refusedDtd = false;
        try { PortMapper.FindConnectionService("<!DOCTYPE a [<!ENTITY b SYSTEM \"file:///c:/windows/win.ini\">]><a>&b;</a>", "http://192.168.1.1/", out type, out control); } catch { refusedDtd = true; }
        TestKit.Check("...nor one with outside references in it", refusedDtd, null);

        // NAT-PMP
        using (UdpClient pmp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
        {
            List<string> asked = new List<string>();
            Task serve = Task.Run(() =>
            {
                try
                {
                    while (true)
                    {
                        IPEndPoint from = null;
                        byte[] q = pmp.Receive(ref from);
                        byte[] a = new byte[q[1] == 0 ? 12 : 16];
                        a[1] = (byte)(128 + q[1]);
                        if (q[1] == 0) { a[8] = 203; a[9] = 0; a[10] = 113; a[11] = 20; }
                        else
                        {
                            int lease = (q[8] << 24) | (q[9] << 16) | (q[10] << 8) | q[11];
                            lock (asked) asked.Add((q[1] == 2 ? "TCP " : "UDP ") + ((q[4] << 8) | q[5]) + " " + lease);
                            a[8] = q[4]; a[9] = q[5]; a[10] = 0x9C; a[11] = 0x40; // gives 40000 instead of the wanted port
                            a[15] = 100;
                        }
                        pmp.Send(a, a.Length, from);
                    }
                }
                catch { }
            });
            PortMapper.NatPmpOverride = (IPEndPoint)pmp.Client.LocalEndPoint;
            PortMapper m = new PortMapper(9876, () => IPAddress.Parse("203.0.113.20"), l => { });
            TestKit.Check("NAT-PMP: opens the port and uses the one the router gave", TestKit.WaitUntil(() => m.State == PortState.Open, 5000, 50) && m.External.ToString() == "203.0.113.20:40000", m.State + " " + m.External);
            m.Stop(true);
            TestKit.Check("NAT-PMP: closes it again", asked.Contains("TCP 9876 3600") && asked.Contains("TCP 9876 0") && asked.Contains("UDP 9876 0"), string.Join(", ", asked));
        }
        PortMapper.NatPmpOverride = null;
        PortMapper.UpnpLocationOverride = null;
    }

    // ------------------------------------------------------------------ domain

    static void Domains()
    {
        string[,] names = { { "Office.Example.com", "office.example.com" }, { "https://office.example.com:9876/x", "office.example.com" }, { "a.b.duckdns.org.", "a.b.duckdns.org" },
                            { "nodots", null }, { "192.168.1.5", null }, { "bad_name!.com", null }, { "-x.com", null }, { "", null }, { "a..b.com", null } };
        for (int i = 0; i < names.GetLength(0); i++)
            TestKit.Check("domain '" + names[i, 0] + "' -> " + (names[i, 1] ?? "refused"), DomainUpdater.CleanDomain(names[i, 0]) == names[i, 1], DomainUpdater.CleanDomain(names[i, 0]));

        IPAddress v4 = IPAddress.Parse("203.0.113.20"), v6 = IPAddress.Parse("2001:db8::20");
        List<string> log = new List<string>();
        Action<string> add = l => { lock (log) log.Add(l); };

        using (FakeWeb duck = new FakeWeb(r => Say(200, r.Path.Contains("token=good") ? "OK" : "KO")))
        {
            DomainUpdater.DuckDnsUrl = duck.Url + "/update";
            IPAddress now = v4;
            using (DomainUpdater u = new DomainUpdater("office.duckdns.org", DomainUpdater.DuckDns, "good", () => now, () => null, add))
            {
                TestKit.Check("DuckDNS: sets the address", TestKit.WaitUntil(() => u.Ok, 5000, 20) && duck.All()[0].Path == "/update?domains=office&token=good&ip=203.0.113.20", duck.All()[0].Path);
                u.CheckNow();
                Thread.Sleep(400);
                int calls = duck.All().Length;
                now = IPAddress.Parse("203.0.113.21");
                u.CheckNow();
                TestKit.Check("...again only when it changed", calls == 1 && TestKit.WaitUntil(() => duck.All().Length == 2, 3000, 20) && duck.All()[1].Path.EndsWith("ip=203.0.113.21"), calls + " call(s) before the change");
            }
            using (DomainUpdater u = new DomainUpdater("office.duckdns.org", DomainUpdater.DuckDns, "bad", () => v4, () => null, add))
                TestKit.Check("...and says when the token is wrong, without showing it", TestKit.WaitUntil(() => u.Status.Contains("token"), 5000, 20) && !u.Ok && !log.Any(l => l.Contains("bad")), u.Status);
        }

        Dictionary<string, string> dns = new Dictionary<string, string>();
        using (FakeWeb cloudflare = new FakeWeb(r =>
        {
            if (!r.Headers.ContainsKey("Authorization") || r.Headers["Authorization"] != "Bearer cf-token") return Say(403, "{\"success\":false,\"errors\":[{\"code\":10000,\"message\":\"Authentication error\"}]}");
            if (r.Path.StartsWith("/zones?name=")) return Say(200, r.Path == "/zones?name=example.com" ? "{\"result\":[{\"id\":\"zone1\",\"name\":\"example.com\"}]}" : "{\"result\":[]}");
            string type = Regex.Match(r.Path + r.Body, "type(?:=|\":\")(\\w+)").Groups[1].Value;
            lock (dns)
            {
                if (r.Method == "GET") return Say(200, dns.ContainsKey(type) ? "{\"result\":[{\"id\":\"rec" + type + "\",\"content\":\"" + dns[type] + "\",\"proxied\":false}]}" : "{\"result\":[]}");
                dns[type] = Regex.Match(r.Body, "\"content\":\"([^\"]+)\"").Groups[1].Value;
                return Say(200, "{\"result\":{\"id\":\"rec" + type + "\"}}");
            }
        }))
        {
            DomainUpdater.CloudflareApi = cloudflare.Url;
            dns["A"] = "198.51.100.1"; // an old address
            using (DomainUpdater u = new DomainUpdater("office.example.com", DomainUpdater.Cloudflare, "cf-token", () => v4, () => v6, add))
            {
                TestKit.Check("Cloudflare: changes the IPv4 record and adds the IPv6 one", TestKit.WaitUntil(() => u.Ok, 8000, 20) && dns["A"] == "203.0.113.20" && dns["AAAA"] == "2001:db8::20", string.Join(", ", dns) + " " + u.Status);
                TestKit.Check("...not through Cloudflare's web proxy", cloudflare.All().Where(r => r.Method != "GET").All(r => r.Body.Contains("\"proxied\":false")) && cloudflare.All().Any(r => r.Method == "PUT" && r.Path.EndsWith("/recA")), null);
            }
            using (DomainUpdater u = new DomainUpdater("office.example.com", DomainUpdater.Cloudflare, "other", () => v4, () => v6, add))
                TestKit.Check("...and passes on why Cloudflare refused", TestKit.WaitUntil(() => u.Status.Contains("Authentication error"), 5000, 20), u.Status);
            using (DomainUpdater u = new DomainUpdater("office.other.org", DomainUpdater.Cloudflare, "cf-token", () => v4, () => null, add))
                TestKit.Check("...or that the token does not cover the domain", TestKit.WaitUntil(() => u.Status.Contains("no access"), 5000, 20), u.Status);
        }

        using (FakeWeb any = new FakeWeb(r => Say(200, r.Path.Contains("bad") ? "badauth" : "good 203.0.113.20")))
        {
            string address = any.Url.Replace("http://", "http://me%40x:pa%3Ass@") + "/nic/update?hostname={domain}&myip={ip}&v6={ipv6}";
            using (DomainUpdater u = new DomainUpdater("office.example.com", DomainUpdater.CustomUrl, address, () => v4, () => v6, add))
            {
                bool ok = TestKit.WaitUntil(() => u.Ok, 5000, 20);
                FakeWeb.Request r = any.All()[0];
                TestKit.Check("any other provider: fills in the address and signs in", ok && r.Path == "/nic/update?hostname=office.example.com&myip=203.0.113.20&v6=2001%3Adb8%3A%3A20" &&
                    r.Headers["Authorization"] == "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("me@x:pa:ss")), r.Path);
            }
            using (DomainUpdater u = new DomainUpdater("office.example.com", DomainUpdater.CustomUrl, any.Url + "/bad?{ip}", () => v4, () => null, add))
                TestKit.Check("...and understands its refusal", TestKit.WaitUntil(() => u.Status.Contains("badauth"), 5000, 20), u.Status);
        }
        using (DomainUpdater u = new DomainUpdater("localhost.localdomain.invalid", DomainUpdater.None, "", () => v4, () => null, add))
            TestKit.Check("a domain nobody has set up yet: says where to point it", TestKit.WaitUntil(() => u.Status.Contains("203.0.113.20"), 8000, 20) && !u.Ok, u.Status);

        // Tokens are kept, but not readable in the settings file.
        SecretSettings.Set("domainSecret", "my-secret-token");
        TestKit.Check("tokens are stored encrypted", SecretSettings.Get("domainSecret") == "my-secret-token" && !File.ReadAllText(TurboSettings.FilePath).Contains("my-secret-token"), null);
        SecretSettings.Set("domainSecret", "");
        TestKit.Check("...and can be removed", SecretSettings.Get("domainSecret") == "", null);
        TurboSettings.Set("domainSecret", "not encrypted at all");
        TestKit.Check("...and a damaged one counts as none", SecretSettings.Get("domainSecret") == "", null);
    }

    static int Main(string[] args)
    {
        TestKit.Init(args);
        WebSockets();
        Router();
        Domains();
        WebTunnel();
        return TestKit.Summary();
    }
}
