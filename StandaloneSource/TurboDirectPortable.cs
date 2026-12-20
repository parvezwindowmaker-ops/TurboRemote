using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Xml;

namespace TurboCore
{
    /// <summary>Addresses of this PC that another PC could use.</summary>
    public static class LocalAddresses
    {
        /// <summary>IPv4 addresses of real networks (not loopback, not self-assigned 169.254, not Tailscale).</summary>
        public static List<IPAddress> PrivateIPv4()
        {
            return Collect(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a) && !NetAddress.IsSharedRange(a) && a.GetAddressBytes()[0] != 169);
        }

        /// <summary>
        /// Public IPv6 addresses, the lasting ones before Windows' temporary ones (those change every day). IPv6 has
        /// no shared addresses, so this also works where the provider gives no IPv4 address of one's own.
        /// </summary>
        public static List<IPAddress> PublicIPv6()
        {
            List<IPAddress> lasting = new List<IPAddress>(), temporary = new List<IPAddress>();
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    foreach (UnicastIPAddressInformation u in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (u.Address.AddressFamily != AddressFamily.InterNetworkV6 || !NetAddress.IsPublic(u.Address)) continue;
                        if (u.DuplicateAddressDetectionState != DuplicateAddressDetectionState.Preferred) continue;
                        // Temporary addresses live at most a week, usually a day; lasting ones have a long or unlimited life.
                        bool isTemporary = u.SuffixOrigin == SuffixOrigin.Random && u.AddressValidLifetime < 8 * 86400;
                        (isTemporary ? temporary : lasting).Add(u.Address);
                    }
                }
            }
            catch { }
            return lasting.Concat(temporary).Distinct().Take(3).ToList();
        }

        /// <summary>Every unicast address, for "is this peer on my own network?".</summary>
        public static List<IPAddress> All() { return Collect(a => true); }

        private static List<IPAddress> Collect(Func<IPAddress, bool> wanted)
        {
            List<IPAddress> found = new List<IPAddress>();
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (UnicastIPAddressInformation u in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (wanted(u.Address) && !found.Contains(u.Address)) found.Add(u.Address);
                    }
                }
            }
            catch { }
            return found;
        }
    }

    /// <summary>Small HTTP helper for the directory, domain providers and routers. Blocking: call it off the UI thread.</summary>
    internal static class Http
    {
        public static string Send(string method, string url, string body, string contentType, IDictionary<string, string> headers, int timeoutMs, int maxBytes = 1024 * 1024)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = method;
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.UserAgent = "TurboRemote";
            req.ServicePoint.Expect100Continue = false;
            if (req.ServicePoint.ConnectionLimit < 8) req.ServicePoint.ConnectionLimit = 8; // the knock listener holds one open
            if (headers != null) foreach (KeyValuePair<string, string> h in headers) req.Headers[h.Key] = h.Value;
            if (body != null)
            {
                byte[] data = Encoding.UTF8.GetBytes(body);
                req.ContentType = contentType ?? "text/plain; charset=utf-8";
                req.ContentLength = data.Length;
                using (Stream s = req.GetRequestStream()) s.Write(data, 0, data.Length);
            }
            using (WebResponse resp = req.GetResponse()) return ReadBody(resp, maxBytes);
        }

        public static string ReadBody(WebResponse resp, int maxBytes)
        {
            using (Stream s = resp.GetResponseStream())
            using (MemoryStream all = new MemoryStream())
            {
                byte[] buf = new byte[8192];
                int n;
                while ((n = s.Read(buf, 0, buf.Length)) > 0)
                {
                    all.Write(buf, 0, n);
                    if (all.Length > maxBytes) break;
                }
                return Encoding.UTF8.GetString(all.ToArray());
            }
        }

        /// <summary>What went wrong, in words for the Host window, with the service's own message when it sent one.</summary>
        public static string Explain(Exception ex)
        {
            WebException web = ex as WebException;
            HttpWebResponse resp = web != null ? web.Response as HttpWebResponse : null;
            if (resp == null) return ex.Message;
            string body = "";
            try { body = ReadBody(resp, 4096); } catch { }
            Match m = Regex.Match(body, "\"message\"\\s*:\\s*\"([^\"]{1,160})\"");
            return "HTTP " + (int)resp.StatusCode + (m.Success ? ": " + m.Groups[1].Value : " " + resp.StatusDescription);
        }
    }

    /// <summary>What a viewer posts so the Host opens its side of a peer-to-peer path.</summary>
    public sealed class Knock
    {
        public ulong Id;
        public List<IPEndPoint> EndPoints = new List<IPEndPoint>();
    }

    /// <summary>
    /// How the two PCs find each other for a peer-to-peer connection. The Host publishes its public address with its
    /// other addresses; the viewer posts a "knock" with its own. Both notes go through the cloud directory, sealed
    /// with a key only the access key's owners can derive; the session itself never touches that service.
    /// </summary>
    public static class PeerSignal
    {
        private const string KnockPrefix = "TRBO_KNOCK_V1:";

        public static string KnockTopic(string ticketSecret)
        {
            return "trbo3k_" + Hex(Mac(ticketSecret, "TURBOREMOTE_KNOCK_TOPIC"), 16);
        }

        /// <summary>Signs the packets that open and move the path of link <paramref name="id"/>.</summary>
        public static byte[] PathKey(string ticketSecret, ulong id)
        {
            return Mac(ticketSecret, "TURBOREMOTE_PATH_KEY:" + id.ToString("x16"));
        }

        private static byte[] Mac(string secret, string text)
        {
            using (HMACSHA256 h = new HMACSHA256(Encoding.UTF8.GetBytes(secret))) return h.ComputeHash(Encoding.UTF8.GetBytes(text));
        }

        private static string Hex(byte[] b, int count)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < count; i++) sb.Append(b[i].ToString("x2"));
            return sb.ToString();
        }

        public static ulong NewId()
        {
            byte[] b = new byte[8];
            using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
            return BitConverter.ToUInt64(b, 0);
        }

        public static string BuildKnock(ulong id, IEnumerable<IPEndPoint> endpoints, string ticketSecret)
        {
            string plain = "KNOCK|" + id.ToString("x16") + "|" + string.Join(";", endpoints.Select(e => e.ToString()));
            return KnockPrefix + SmartRouteEngine.SealForCloud(PacketType.SystemAction, plain, ticketSecret);
        }

        /// <summary>Null for anything that is not a knock sealed with this secret.</summary>
        public static Knock ParseKnock(string line, string ticketSecret)
        {
            try
            {
                int at = line.IndexOf(KnockPrefix, StringComparison.Ordinal);
                if (at < 0) return null;
                string plain = SmartRouteEngine.OpenFromCloud(PacketType.SystemAction, line.Substring(at + KnockPrefix.Length).Trim(), ticketSecret);
                string[] parts = plain.Split('|');
                if (parts.Length < 3 || parts[0] != "KNOCK") return null;
                Knock k = new Knock { Id = ulong.Parse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture) };
                foreach (string ep in parts[2].Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries).Take(12))
                {
                    IPEndPoint parsed = NetAddress.ParseEndPoint(ep);
                    if (parsed != null && IsUsableTarget(parsed)) k.EndPoints.Add(parsed);
                }
                return k;
            }
            catch { return null; }
        }

        /// <summary>Somewhere a single PC can be; never a broadcast or multicast address.</summary>
        private static bool IsUsableTarget(IPEndPoint ep)
        {
            byte[] b = ep.Address.GetAddressBytes();
            if (ep.AddressFamily == AddressFamily.InterNetwork) return b[0] != 0 && b[0] < 224 && b[3] != 255;
            return !ep.Address.IsIPv6Multicast && !ep.Address.Equals(IPAddress.IPv6Any);
        }

        /// <summary>Null on success, else why not.</summary>
        public static string Post(string topic, string text)
        {
            try
            {
                Http.Send("POST", TurboPaths.CloudDirectoryUrl + topic, text, null, null, 10000);
                return null;
            }
            catch (Exception ex) { return Http.Explain(ex); }
        }
    }

    /// <summary>Asks public STUN servers which address the Internet sees for a socket.</summary>
    public static class StunServers
    {
        /// <summary>TURBOREMOTE_STUN: "host:port,host:port" to use instead; "off" for none.</summary>
        public static List<string> Names
        {
            get
            {
                string custom = Environment.GetEnvironmentVariable("TURBOREMOTE_STUN");
                if (string.IsNullOrWhiteSpace(custom)) custom = "stun.cloudflare.com:3478,stun.l.google.com:19302,stun.nextcloud.com:3478";
                if (custom.Trim().Equals("off", StringComparison.OrdinalIgnoreCase)) return new List<string>();
                return custom.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).ToList();
            }
        }

        private static readonly Dictionary<string, IPEndPoint> _resolved = new Dictionary<string, IPEndPoint>();

        private static async Task<IPEndPoint> ResolveAsync(string name)
        {
            lock (_resolved)
            {
                IPEndPoint known;
                if (_resolved.TryGetValue(name, out known)) return known;
            }
            int colon = name.LastIndexOf(':');
            int port;
            if (colon <= 0 || !int.TryParse(name.Substring(colon + 1), out port)) return null;
            try
            {
                IPAddress[] all = await Dns.GetHostAddressesAsync(name.Substring(0, colon)).ConfigureAwait(false);
                IPAddress v4 = all.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                if (v4 == null) return null;
                IPEndPoint ep = new IPEndPoint(v4, port);
                lock (_resolved) _resolved[name] = ep;
                return ep;
            }
            catch { return null; }
        }

        private static readonly object _addressLock = new object();
        private static IPAddress _address;
        private static long _addressAtMs = long.MinValue / 2;
        private static readonly Stopwatch _clock = Stopwatch.StartNew();
        private static volatile bool _forgetAddress;

        /// <summary>This PC may be on another network: ask again next time.</summary>
        public static void ForgetAddress() { _forgetAddress = true; }

        /// <summary>This PC's public IPv4 address, or null. Blocking; asks at most every 4 minutes.</summary>
        public static IPAddress PublicAddress()
        {
            lock (_addressLock)
            {
                if (!_forgetAddress && _clock.ElapsedMilliseconds - _addressAtMs < (_address == null ? 10000 : 240000)) return _address;
                _forgetAddress = false;
                using (UdpEndpoint e = new UdpEndpoint())
                {
                    List<IPEndPoint> seen = AskAsync(e, 1, 2500, CancellationToken.None).GetAwaiter().GetResult();
                    _address = seen.Count > 0 ? seen[0].Address : null;
                }
                _addressAtMs = _clock.ElapsedMilliseconds;
                return _address;
            }
        }

        /// <summary>The server may have moved: look its name up again next time.</summary>
        public static void ForgetResolved() { lock (_resolved) _resolved.Clear(); }

        /// <summary>
        /// The answers of up to <paramref name="servers"/> servers asked at the same time (missing ones left out).
        /// With <paramref name="servers"/> = 1 the first answer of two servers counts, so one dead server costs nothing.
        /// </summary>
        public static async Task<List<IPEndPoint>> AskAsync(UdpEndpoint endpoint, int servers, int timeoutMs, CancellationToken ct)
        {
            List<string> names = Names;
            List<Task<IPEndPoint>> asks = new List<Task<IPEndPoint>>();
            foreach (string name in names.Take(Math.Max(2, servers)))
            {
                string n = name;
                asks.Add(Task.Run(async () =>
                {
                    IPEndPoint server = await ResolveAsync(n).ConfigureAwait(false);
                    return server == null ? null : await endpoint.AskStunAsync(server, timeoutMs, ct).ConfigureAwait(false);
                }));
            }
            List<IPEndPoint> got = new List<IPEndPoint>();
            Task limit = Task.Delay(timeoutMs + 500, ct);
            while (asks.Count > 0 && got.Count < servers)
            {
                Task done = await Task.WhenAny(asks.Cast<Task>().Concat(new[] { limit })).ConfigureAwait(false);
                if (done == limit) break;
                Task<IPEndPoint> answered = (Task<IPEndPoint>)done;
                asks.Remove(answered);
                if (answered.Status == TaskStatus.RanToCompletion && answered.Result != null) got.Add(answered.Result);
            }
            return got;
        }
    }

    public enum PeerReadiness { Off, Starting, Ready, Strict, NoUdp, NoDirectory }

    /// <summary>
    /// The Host's half of peer-to-peer connections: one UDP socket, its public address kept known and open, and an
    /// ear on the directory for viewers that knock. No port is opened to the Internet; strangers get no answer.
    /// </summary>
    public sealed class PeerHost : IDisposable
    {
        private const int KeepOpenMs = 20000; // routers forget an idle UDP address after 30 s or more
        private const int AcceptTimeoutMs = 10000;
        private const int MaxOpening = 8;

        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private readonly Dictionary<string, string> _secretByTopic = new Dictionary<string, string>(); // knock topic -> ticket secret
        private readonly Action<TurboLink> _onLink;
        private readonly Action<string> _log;
        private readonly Queue<ulong> _seenOrder = new Queue<ulong>();
        private readonly HashSet<ulong> _seen = new HashSet<ulong>();
        private readonly object _sync = new object();
        private HttpWebRequest _listening;
        private int _opening;
        private bool _directoryProblemLogged;
        private volatile bool _directoryOk;
        private volatile IPEndPoint _public;
        private volatile bool _strict, _asked;
        private int _noAnswers;
        private volatile TaskCompletionSource<bool> _askAgain = new TaskCompletionSource<bool>();

        public UdpEndpoint EndPoint { get; private set; }

        /// <summary>Raised (on a worker thread) when the public address or the readiness changed.</summary>
        public event Action Changed;

        /// <param name="ids">The names viewers may type: the Host ID, and this PC's own domain if it has one.</param>
        /// <param name="endpoint">The socket of a predecessor (see <see cref="Release"/>), or null for a new one.</param>
        public PeerHost(int port, IEnumerable<string> ids, string key, Action<TurboLink> onLink, Action<string> log, UdpEndpoint endpoint = null)
        {
            _onLink = onLink;
            _log = log;
            EndPoint = endpoint ?? new UdpEndpoint(port);
            List<string> names = ids.ToList();
            Task.Run(async () =>
            {
                try
                {
                    foreach (string id in names)
                    {
                        string url, secret;
                        SmartRouteEngine.DeriveCloudDirectory(id, key, out url, out secret);
                        _secretByTopic[PeerSignal.KnockTopic(secret)] = secret;
                    }
                    Thread ear = new Thread(ListenLoop) { IsBackground = true, Name = "Knock listener" };
                    ear.Start();
                    await KeepAddressAsync().ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
            });
        }

        /// <summary>This socket as seen from the Internet (IPv4), or null.</summary>
        public IPEndPoint PublicEndPoint { get { return _public; } }

        public PeerReadiness Readiness
        {
            get
            {
                if (_stop.IsCancellationRequested) return PeerReadiness.Off;
                if (!_asked) return PeerReadiness.Starting;
                bool anyAddress = _public != null || LocalAddresses.PublicIPv6().Count > 0;
                if (!anyAddress) return PeerReadiness.NoUdp;
                if (!_directoryOk) return PeerReadiness.NoDirectory;
                return _strict ? PeerReadiness.Strict : PeerReadiness.Ready;
            }
        }

        /// <summary>Where a viewer should aim: the public IPv4 address, then this PC's own IPv6 addresses.</summary>
        public List<IPEndPoint> EndPoints()
        {
            List<IPEndPoint> list = new List<IPEndPoint>();
            IPEndPoint pub = _public;
            if (pub != null) list.Add(pub);
            if (EndPoint.DualStack) foreach (IPAddress a in LocalAddresses.PublicIPv6()) list.Add(new IPEndPoint(a, EndPoint.LocalPort));
            return list;
        }

        private async Task KeepAddressAsync()
        {
            CancellationToken ct = _stop.Token;
            int round = 0;
            while (!ct.IsCancellationRequested)
            {
                // Two servers at first and every 5 minutes: different ports in their answers mean a router that uses
                // a new address for every destination, which makes a direct path less likely.
                bool thorough = round++ % 15 == 0 || _public == null || _askAgain.Task.IsCompleted;
                if (_askAgain.Task.IsCompleted) _askAgain = new TaskCompletionSource<bool>();
                List<IPEndPoint> seen = await StunServers.AskAsync(EndPoint, thorough ? 2 : 1, 2500, ct).ConfigureAwait(false);
                IPEndPoint before = _public;
                bool strictBefore = _strict, askedBefore = _asked;
                if (seen.Count > 0)
                {
                    _noAnswers = 0;
                    if (thorough && seen.Count >= 2) _strict = seen[0].Port != seen[1].Port || !seen[0].Address.Equals(seen[1].Address);
                    // Behind such a router each answer differs; that must not look like a new address every time.
                    if (before == null || !_strict || !seen.Any(s => s.Address.Equals(before.Address))) _public = seen[0];
                }
                else if (++_noAnswers >= 3)
                {
                    _public = null; // offline, or UDP is blocked here
                    StunServers.ForgetResolved();
                }
                _asked = true;
                if (!Equals(before, _public) || strictBefore != _strict || !askedBefore) RaiseChanged();
                await Task.WhenAny(_askAgain.Task, Task.Delay(_public == null ? 5000 : KeepOpenMs, ct)).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }
        }

        /// <summary>
        /// This PC may be on another network now: learn the new address, and listen again. The old connection to the
        /// directory can look open for a minute after its network is gone, and viewers would knock in vain.
        /// </summary>
        public void AskAgain()
        {
            _askAgain.TrySetResult(true);
            AbortListening();
        }

        private void AbortListening()
        {
            HttpWebRequest req;
            lock (_sync) req = _listening;
            // Abort can wait for the network: not on the caller's (UI) thread.
            if (req != null) Task.Run(() => { try { req.Abort(); } catch { } });
        }

        private void RaiseChanged()
        {
            Action changed = Changed;
            if (changed != null && !_stop.IsCancellationRequested) { try { changed(); } catch { } }
        }

        /// <summary>One long-lived request: the directory writes a line for every knock, and empty ones to stay alive.</summary>
        private void ListenLoop()
        {
            int failures = 0;
            string url = TurboPaths.CloudDirectoryUrl + string.Join(",", _secretByTopic.Keys) + "/raw?since=";
            string since = "15s";
            while (!_stop.IsCancellationRequested)
            {
                string problem;
                Stopwatch connected = new Stopwatch();
                try
                {
                    ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                    HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url + since);
                    req.Timeout = 15000;
                    req.ReadWriteTimeout = 60000; // ntfy writes an empty line every 45 s
                    req.KeepAlive = false;
                    req.UserAgent = "TurboRemote";
                    if (req.ServicePoint.ConnectionLimit < 8) req.ServicePoint.ConnectionLimit = 8;
                    lock (_sync) _listening = req;
                    if (_stop.IsCancellationRequested) return;
                    using (WebResponse resp = req.GetResponse())
                    using (StreamReader lines = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    {
                        connected.Start();
                        SetDirectoryOk(true);
                        since = "60s"; // after a break, also what came meanwhile; known knocks are skipped
                        string line;
                        while (!_stop.IsCancellationRequested && (line = lines.ReadLine()) != null)
                        {
                            failures = 0;
                            if (line.Length > 0 && line.Length < 8192) OnLine(line);
                        }
                    }
                    problem = "the service ended the request";
                }
                catch (Exception ex) { problem = Http.Explain(ex); }
                finally { lock (_sync) _listening = null; }

                if (_stop.IsCancellationRequested) return;
                failures++;
                if (failures >= 2) SetDirectoryOk(false);
                if (failures == 3 && !_directoryProblemLogged)
                {
                    _directoryProblemLogged = true;
                    _log("[Direct] The directory that announces viewers cannot be reached (" + problem + "); trying again in the background.");
                }
                int wait = failures <= 1 ? 1000 : failures == 2 ? 3000 : failures < 6 ? 10000 : 30000;
                if (connected.ElapsedMilliseconds > 30000) wait = 500; // an ordinary end after a long time
                _stop.Token.WaitHandle.WaitOne(wait);
            }
        }

        private void SetDirectoryOk(bool ok)
        {
            if (_directoryOk == ok) return;
            _directoryOk = ok;
            if (ok) _directoryProblemLogged = false;
            RaiseChanged();
        }

        private void OnLine(string line)
        {
            foreach (string secret in _secretByTopic.Values.Distinct())
            {
                Knock k = PeerSignal.ParseKnock(line, secret);
                if (k == null) continue;
                lock (_sync)
                {
                    if (!_seen.Add(k.Id)) return; // the same note again, or a replayed one
                    _seenOrder.Enqueue(k.Id);
                    if (_seenOrder.Count > 512) _seen.Remove(_seenOrder.Dequeue());
                }
                if (Interlocked.Increment(ref _opening) > MaxOpening) { Interlocked.Decrement(ref _opening); return; }
                byte[] pathKey = PeerSignal.PathKey(secret, k.Id);
                Task.Run(async () =>
                {
                    UdpLink link = null;
                    try { link = await UdpLink.AcceptAsync(EndPoint, k.Id, pathKey, k.EndPoints, AcceptTimeoutMs).ConfigureAwait(false); }
                    catch { }
                    finally { Interlocked.Decrement(ref _opening); }
                    if (link == null)
                    {
                        if (!_stop.IsCancellationRequested) _log("[Direct] A viewer asked for a direct connection, but the two networks did not let it through. It will use another way.");
                        return;
                    }
                    _onLink(link); // also after Release: the viewer knocked with the key that was valid then
                });
                return;
            }
        }

        /// <summary>
        /// Stops listening for viewers but leaves the socket, and the sessions on it, open: for a successor with
        /// another key or other names. (Changing the key from a viewer connected this way used to cut that viewer off.)
        /// </summary>
        public UdpEndpoint Release()
        {
            _stop.Cancel();
            AbortListening();
            return EndPoint;
        }

        public void Dispose()
        {
            if (_stop.IsCancellationRequested) return;
            _stop.Cancel();
            AbortListening();
            EndPoint.Dispose();
        }
    }

    /// <summary>The viewer's half of peer-to-peer connections.</summary>
    public static class PeerDialer
    {
        public const string Scheme = "p2p://";
        private static readonly Dictionary<string, List<long>> _knocks = new Dictionary<string, List<long>>();
        private static readonly Stopwatch _clock = Stopwatch.StartNew();

        /// <summary>
        /// Whether knocking at this Host again now is fine. The directory allows about 250 notes a day per public
        /// address; a viewer retrying every 5 s through a long outage would use that up within half an hour.
        /// </summary>
        public static bool MayKnock(string topic, long nowMs)
        {
            lock (_knocks)
            {
                List<long> times;
                if (!_knocks.TryGetValue(topic, out times)) _knocks[topic] = times = new List<long>();
                times.RemoveAll(t => nowMs - t > 3600000);
                int n = times.Count;
                long gap = n < 4 ? 0 : n < 10 ? 30000 : n < 20 ? 120000 : 300000;
                if (n > 0 && nowMs - times[n - 1] < gap) return false;
                times.Add(nowMs);
                return true;
            }
        }

        /// <summary>After a session worked, the next drop may knock at once again.</summary>
        public static void Forgive(string topic) { lock (_knocks) _knocks.Remove(topic); }

        /// <summary>
        /// Opens a socket and learns its public address while the Host is still being looked up, then knocks and
        /// meets the Host half way. Throws when the Host offers no peer-to-peer path or none opens.
        /// </summary>
        public static async Task<TurboLink> ConnectAsync(string hostId, string pin, Task<List<IPEndPoint>> hostEndPoints, int timeoutMs, CancellationToken ct)
        {
            UdpEndpoint endpoint = new UdpEndpoint { DisposeWhenUnused = true };
            bool handedOver = false;
            try
            {
                Task<List<IPEndPoint>> stun = StunServers.AskAsync(endpoint, 1, 1500, ct);
                List<IPEndPoint> targets = await hostEndPoints.ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (targets == null || targets.Count == 0) throw new TimeoutException("The Host offers no direct connection.");

                string url, secret;
                SmartRouteEngine.DeriveCloudDirectory(hostId, pin, out url, out secret);
                string topic = PeerSignal.KnockTopic(secret);
                if (!MayKnock(topic, _clock.ElapsedMilliseconds)) throw new TimeoutException("Waiting before asking for a direct connection again.");

                List<IPEndPoint> mine = new List<IPEndPoint>();
                try { foreach (IPEndPoint seen in await stun.ConfigureAwait(false)) if (!mine.Contains(seen)) mine.Add(seen); }
                catch (OperationCanceledException) { throw; }
                catch { }
                if (endpoint.DualStack) foreach (IPAddress a in LocalAddresses.PublicIPv6()) mine.Add(new IPEndPoint(a, endpoint.LocalPort));
                foreach (IPAddress a in LocalAddresses.PrivateIPv4().Take(3)) mine.Add(new IPEndPoint(a, endpoint.LocalPort));

                ulong id = PeerSignal.NewId();
                string note = PeerSignal.BuildKnock(id, mine, secret);
                handedOver = true; // from here the link closes the socket
                Task<UdpLink> open = UdpLink.ConnectAsync(endpoint, id, PeerSignal.PathKey(secret, id), targets, timeoutMs, ct);
                string problem = await Task.Run(() => PeerSignal.Post(topic, note)).ConfigureAwait(false);
                if (problem != null)
                {
                    // Without the note the Host does not know: no point in waiting the whole time.
                    Task ignored = open.ContinueWith(t => { if (t.Status == TaskStatus.RanToCompletion) t.Result.Close(); else { Exception seen = t.Exception; } });
                    endpoint.Dispose();
                    throw new IOException("The directory did not take the note for the Host (" + problem + ").");
                }
                UdpLink link = await open.ConfigureAwait(false);
                Forgive(topic);
                return link;
            }
            finally
            {
                if (!handedOver) endpoint.Dispose();
            }
        }
    }

    public enum PortState { Off, Working, Open, SharedAddress, NotSupported }

    /// <summary>
    /// Asks the router to pass this PC's port on from the Internet (NAT-PMP, then UPnP), renews it while the Host
    /// runs and removes it afterwards. Works when the router supports it and the provider gives an address of one's
    /// own; otherwise it says which of the two is missing.
    /// </summary>
    public sealed class PortMapper : IDisposable
    {
        private const int LeaseSeconds = 3600;
        private const string Description = "TurboRemote";

        /// <summary>Tests only: ask this "router" instead of searching the network.</summary>
        public static string UpnpLocationOverride;
        public static IPEndPoint NatPmpOverride;

        private readonly int _port;
        private readonly Action<string> _log;
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private readonly Func<IPAddress> _publicAddress;
        private string _lastLogged = "";

        // What was opened, for removing it again
        private string _upnpControl, _upnpService;
        private IPEndPoint _pmpRouter;

        public PortState State { get; private set; }
        /// <summary>Public address and port while <see cref="State"/> is Open, or the router's outside address.</summary>
        public IPEndPoint External { get; private set; }
        public event Action Changed;

        private volatile TaskCompletionSource<bool> _askAgain = new TaskCompletionSource<bool>();
        /// <summary>This PC may have another address, or stand behind another router, now.</summary>
        public void AskAgain()
        {
            _findRouterAgain = true;
            _askAgain.TrySetResult(true);
        }

        private volatile bool _findRouterAgain;

        /// <param name="publicAddress">What the Internet sees (from STUN), to notice a second router or a shared address.</param>
        public PortMapper(int port, Func<IPAddress> publicAddress, Action<string> log)
        {
            _port = port;
            _publicAddress = publicAddress;
            _log = log;
            State = PortState.Working;
            Task.Run(() => RunAsync());
        }

        private async Task RunAsync()
        {
            CancellationToken ct = _stop.Token;
            while (!ct.IsCancellationRequested)
            {
                // Before the attempt, which can take 10 s: the network may change again while it runs.
                _askAgain = new TaskCompletionSource<bool>();
                if (_findRouterAgain) { _findRouterAgain = false; _upnpControl = null; }
                IPEndPoint got = null;
                try { got = TryNatPmp(LeaseSeconds) ?? TryUpnp(); } catch { }
                if (ct.IsCancellationRequested) { RemoveNow(); return; }
                Apply(got);
                await Task.WhenAny(_askAgain.Task, Task.Delay(State == PortState.Open ? TimeSpan.FromSeconds(LeaseSeconds / 2) : TimeSpan.FromMinutes(5), ct)).ConfigureAwait(false);
            }
        }

        private void Apply(IPEndPoint got)
        {
            PortState was = State;
            IPEndPoint before = External;
            IPAddress seen = null;
            try { seen = _publicAddress(); } catch { }
            if (got == null)
            {
                State = PortState.NotSupported; // before External: whoever sees "Open" finds an address
                External = null;
                Say("[Router] Your router did not open the port by itself. Turn on UPnP (or NAT-PMP) in the router, or forward TCP port " + _port + " to this PC there. The peer-to-peer way needs neither.");
            }
            else if (!NetAddress.IsPublic(got.Address) || (seen != null && !seen.Equals(got.Address)))
            {
                External = got;
                State = PortState.SharedAddress;
                Say("[Router] The router opened the port, but its own outside address (" + got.Address + ") is not a public one: your provider or a second router shares one address between several customers. Use the peer-to-peer way, IPv6, Tailscale or a tunnel instead.");
            }
            else
            {
                External = got;
                State = PortState.Open;
                Say("[Router] Port opened: this PC can be reached at " + got + " from the Internet.");
            }
            if ((was != State || !Equals(before, External)) && Changed != null) { try { Changed(); } catch { } }
        }

        private void Say(string text)
        {
            if (text == _lastLogged) return;
            _lastLogged = text;
            _log(text);
        }

        // ---- NAT-PMP (RFC 6886) ----

        private static IPAddress Gateway(out IPAddress local)
        {
            local = null;
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                IPInterfaceProperties props = ni.GetIPProperties();
                foreach (GatewayIPAddressInformation g in props.GatewayAddresses)
                {
                    if (g.Address.AddressFamily != AddressFamily.InterNetwork || g.Address.Equals(IPAddress.Any) || !NetAddress.IsPrivate(g.Address)) continue;
                    UnicastIPAddressInformation own = props.UnicastAddresses.FirstOrDefault(u => u.Address.AddressFamily == AddressFamily.InterNetwork);
                    if (own == null) continue;
                    local = own.Address;
                    return g.Address;
                }
            }
            return null;
        }

        private IPEndPoint TryNatPmp(int lease)
        {
            IPAddress local;
            IPEndPoint router = NatPmpOverride;
            if (router == null)
            {
                if (UpnpLocationOverride != null) return null;
                IPAddress gw = Gateway(out local);
                if (gw == null) return null;
                router = new IPEndPoint(gw, 5351);
            }
            using (UdpClient udp = new UdpClient(AddressFamily.InterNetwork))
            {
                udp.Connect(router);
                byte[] address = PmpAsk(udp, new byte[] { 0, 0 }, 128, 12);
                if (address == null) return null;
                IPAddress outside = new IPAddress(new[] { address[8], address[9], address[10], address[11] });
                int tcp = PmpMap(udp, 2, lease);
                if (tcp == 0) return null;
                PmpMap(udp, 1, lease); // UDP too, if it can: helps peer-to-peer
                _pmpRouter = router;
                return new IPEndPoint(outside, tcp);
            }
        }

        private int PmpMap(UdpClient udp, byte op, int lease)
        {
            byte[] ask = new byte[12];
            ask[1] = op;
            ask[4] = (byte)(_port >> 8); ask[5] = (byte)_port;
            if (lease > 0) { ask[6] = ask[4]; ask[7] = ask[5]; }
            ask[8] = (byte)(lease >> 24); ask[9] = (byte)(lease >> 16); ask[10] = (byte)(lease >> 8); ask[11] = (byte)lease;
            byte[] answer = PmpAsk(udp, ask, (byte)(128 + op), 16);
            return answer == null ? 0 : (answer[10] << 8) | answer[11];
        }

        private static byte[] PmpAsk(UdpClient udp, byte[] ask, byte expectedOp, int length)
        {
            int wait = 250;
            for (int attempt = 0; attempt < 3; attempt++, wait *= 2)
            {
                try
                {
                    udp.Send(ask, ask.Length);
                    udp.Client.ReceiveTimeout = wait;
                    IPEndPoint from = null;
                    byte[] a = udp.Receive(ref from);
                    if (a.Length >= length && a[0] == 0 && a[1] == expectedOp && a[2] == 0 && a[3] == 0) return a;
                }
                catch (SocketException ex)
                {
                    if (ex.SocketErrorCode == SocketError.ConnectionReset) return null; // the router says: not here
                }
            }
            return null;
        }

        // ---- UPnP ----

        private IPEndPoint TryUpnp()
        {
            if (_upnpControl == null && !FindUpnpRouter()) return null;
            IPAddress local = LocalAddressTowards(new Uri(_upnpControl).Host);
            string answer = Soap("GetExternalIPAddress", "");
            IPAddress outside;
            if (answer == null || !IPAddress.TryParse(Tag(answer, "NewExternalIPAddress"), out outside))
            {
                _upnpControl = null; // look for it again next time: the router may have restarted
                return null;
            }

            // This PC got another address: the opening for the old one leads nowhere now.
            if (_openedFor != null && !_openedFor.Equals(local)) RemoveUpnp();
            _openedFor = local;

            Random random = new Random();
            int external = _port;
            for (int attempt = 0; attempt < 6; attempt++)
            {
                string code = UpnpMap(external, "TCP", local, LeaseSeconds);
                if (code == "725" || code == "402" || code == "501") code = UpnpMap(external, "TCP", local, 0); // only knows permanent ones
                if (code == null)
                {
                    if (UpnpMap(external, "UDP", local, LeaseSeconds) == "725") UpnpMap(external, "UDP", local, 0);
                    return new IPEndPoint(outside, external);
                }
                if (code != "718" && code != "729") return null; // refused
                // Taken by another PC, or by us on an earlier run under another address: take another outside port.
                external = random.Next(20000, 60000);
            }
            return null;
        }

        /// <summary>Null when opened, else the router's error code ("" when it did not say).</summary>
        private string UpnpMap(int external, string protocol, IPAddress local, int lease)
        {
            string fault;
            string answer = Soap("AddPortMapping",
                "<NewRemoteHost></NewRemoteHost><NewExternalPort>" + external + "</NewExternalPort><NewProtocol>" + protocol + "</NewProtocol>" +
                "<NewInternalPort>" + _port + "</NewInternalPort><NewInternalClient>" + local + "</NewInternalClient><NewEnabled>1</NewEnabled>" +
                "<NewPortMappingDescription>" + Description + "</NewPortMappingDescription><NewLeaseDuration>" + lease + "</NewLeaseDuration>", out fault);
            if (answer == null) return fault ?? "";
            lock (_opened)
            {
                _opened[protocol] = external;
                _openedAt = _upnpControl;
                _openedAtService = _upnpService;
            }
            return null;
        }

        private readonly Dictionary<string, int> _opened = new Dictionary<string, int>();
        private IPAddress _openedFor;
        private string _openedAt, _openedAtService; // the router that has them, also when it is being looked for anew

        private bool FindUpnpRouter()
        {
            List<string> locations = UpnpLocationOverride != null ? new List<string> { UpnpLocationOverride } : Discover();
            foreach (string location in locations)
            {
                if (_stop.IsCancellationRequested) return false;
                try
                {
                    string xml = Http.Send("GET", location, null, null, null, 4000, 256 * 1024);
                    string service, control;
                    if (!FindConnectionService(xml, location, out service, out control)) continue;
                    _upnpService = service;
                    _upnpControl = control;
                    return true;
                }
                catch { }
            }
            return false;
        }

        /// <summary>The part of a router's description that opens ports. The address must be on the same device.</summary>
        public static bool FindConnectionService(string xml, string location, out string serviceType, out string controlUrl)
        {
            serviceType = controlUrl = null;
            XmlDocument doc = new XmlDocument { XmlResolver = null };
            using (XmlReader r = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null })) doc.Load(r);
            foreach (XmlNode s in doc.GetElementsByTagName("service"))
            {
                string type = null, url = null;
                foreach (XmlNode c in s.ChildNodes)
                {
                    if (c.LocalName == "serviceType") type = c.InnerText.Trim();
                    if (c.LocalName == "controlURL") url = c.InnerText.Trim();
                }
                if (type == null || url == null) continue;
                if (type.IndexOf(":WANIPConnection:", StringComparison.Ordinal) < 0 && type.IndexOf(":WANPPPConnection:", StringComparison.Ordinal) < 0) continue;
                Uri from = new Uri(location), full = new Uri(from, url);
                if (full.Host != from.Host || full.Scheme != "http") continue;
                serviceType = type;
                controlUrl = full.ToString();
                return true;
            }
            return false;
        }

        private static List<string> Discover()
        {
            List<string> found = new List<string>();
            List<UdpClient> sockets = new List<UdpClient>();
            try
            {
                foreach (IPAddress local in LocalAddresses.PrivateIPv4())
                {
                    try
                    {
                        UdpClient u = new UdpClient(new IPEndPoint(local, 0));
                        sockets.Add(u);
                        foreach (string what in new[] { "urn:schemas-upnp-org:device:InternetGatewayDevice:1", "urn:schemas-upnp-org:service:WANIPConnection:1", "urn:schemas-upnp-org:service:WANPPPConnection:1", "upnp:rootdevice" })
                        {
                            byte[] ask = Encoding.ASCII.GetBytes("M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 2\r\nST: " + what + "\r\n\r\n");
                            u.Send(ask, ask.Length, new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900));
                        }
                    }
                    catch (SocketException) { }
                }
                Stopwatch sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 2600)
                {
                    bool any = false;
                    foreach (UdpClient u in sockets)
                    {
                        while (u.Available > 0)
                        {
                            any = true;
                            IPEndPoint from = null;
                            string text;
                            try { text = Encoding.ASCII.GetString(u.Receive(ref from)); } catch (SocketException) { break; }
                            Match m = Regex.Match(text, @"^LOCATION:\s*(\S+)", RegexOptions.IgnoreCase | RegexOptions.Multiline);
                            Uri uri;
                            // Only a description on the very device that answered: never fetch what someone else points to.
                            if (m.Success && Uri.TryCreate(m.Groups[1].Value, UriKind.Absolute, out uri) && uri.Scheme == "http" && uri.Host == from.Address.ToString() && !found.Contains(uri.ToString()))
                                found.Add(uri.ToString());
                        }
                    }
                    if (!any) Thread.Sleep(50);
                }
            }
            finally { foreach (UdpClient u in sockets) u.Close(); }
            return found;
        }

        private static IPAddress LocalAddressTowards(string host)
        {
            using (Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                s.Connect(IPAddress.Parse(host), 9); // sends nothing; Windows picks the network card
                return ((IPEndPoint)s.LocalEndPoint).Address;
            }
        }

        private string Soap(string action, string args) { string ignored; return Soap(action, args, out ignored); }

        private string Soap(string action, string args, out string fault) { return Soap(_upnpControl, _upnpService, action, args, out fault); }

        private static string Soap(string control, string service, string action, string args, out string fault)
        {
            fault = null;
            string body = "<?xml version=\"1.0\"?><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\"><s:Body><u:" +
                action + " xmlns:u=\"" + service + "\">" + args + "</u:" + action + "></s:Body></s:Envelope>";
            try
            {
                return Http.Send("POST", control, body, "text/xml; charset=\"utf-8\"",
                    new Dictionary<string, string> { { "SOAPAction", "\"" + service + "#" + action + "\"" } }, 5000, 65536);
            }
            catch (WebException ex)
            {
                try { if (ex.Response != null) fault = Tag(Http.ReadBody(ex.Response, 65536), "errorCode"); } catch { }
                return null;
            }
        }

        private static string Tag(string xml, string name)
        {
            Match m = Regex.Match(xml, "<(?:\\w+:)?" + name + "[^>]*>([^<]*)</");
            return m.Success ? m.Groups[1].Value.Trim() : null;
        }

        private void RemoveNow()
        {
            try
            {
                if (_pmpRouter != null)
                {
                    using (UdpClient udp = new UdpClient(AddressFamily.InterNetwork))
                    {
                        udp.Connect(_pmpRouter);
                        PmpMap(udp, 2, 0);
                        PmpMap(udp, 1, 0);
                    }
                    _pmpRouter = null;
                }
            }
            catch { }
            RemoveUpnp();
        }

        private void RemoveUpnp()
        {
            List<KeyValuePair<string, int>> opened;
            string control, service, ignored;
            lock (_opened)
            {
                opened = _opened.ToList();
                _opened.Clear();
                control = _openedAt;
                service = _openedAtService;
            }
            foreach (KeyValuePair<string, int> o in opened)
            {
                try { Soap(control, service, "DeletePortMapping", "<NewRemoteHost></NewRemoteHost><NewExternalPort>" + o.Value + "</NewExternalPort><NewProtocol>" + o.Key + "</NewProtocol>", out ignored); }
                catch { }
            }
        }

        /// <summary>Closes the port again. <paramref name="wait"/>: give the router a moment (the program is ending).</summary>
        public void Stop(bool wait)
        {
            if (_stop.IsCancellationRequested) return;
            _stop.Cancel();
            State = PortState.Off;
            Task remove = Task.Run(() => RemoveNow());
            if (wait) { try { remove.Wait(2500); } catch { } }
        }

        public void Dispose() { Stop(false); }
    }

    /// <summary>Settings worth protecting (domain tokens): encrypted for this Windows user, never in plain text.</summary>
    public static class SecretSettings
    {
        private static readonly byte[] Purpose = Encoding.UTF8.GetBytes("TurboRemote settings");

        public static void Set(string key, string value)
        {
            if (string.IsNullOrEmpty(value)) { TurboSettings.Set(key, ""); return; }
            TurboSettings.Set(key, Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), Purpose, DataProtectionScope.CurrentUser)));
        }

        public static string Get(string key)
        {
            string stored = TurboSettings.Get(key, "");
            if (stored.Length == 0) return "";
            try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored), Purpose, DataProtectionScope.CurrentUser)); }
            catch { return ""; } // another Windows user's file: ask again
        }
    }

    /// <summary>Keeps a domain name pointing at this PC when its public address changes.</summary>
    public sealed class DomainUpdater : IDisposable
    {
        public const string None = "none", DuckDns = "duckdns", Cloudflare = "cloudflare", CustomUrl = "url";

        /// <summary>Tests only.</summary>
        public static string CloudflareApi = "https://api.cloudflare.com/client/v4";
        public static string DuckDnsUrl = "https://www.duckdns.org/update";

        private readonly string _domain, _provider, _secret;
        private readonly Func<IPAddress> _ipv4;
        private readonly Func<IPAddress> _ipv6;
        private readonly Action<string> _log;
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private readonly AutoResetEvent _now = new AutoResetEvent(false);
        private string _lastLogged = "", _lastSent = "";

        /// <summary>For the Host window: what the domain does right now.</summary>
        public string Status { get; private set; }
        public bool Ok { get; private set; }
        public event Action Changed;

        public DomainUpdater(string domain, string provider, string secret, Func<IPAddress> ipv4, Func<IPAddress> ipv6, Action<string> log)
        {
            _domain = domain;
            _provider = provider;
            _secret = secret;
            _ipv4 = ipv4;
            _ipv6 = ipv6;
            _log = log;
            Status = "checking…";
            new Thread(Loop) { IsBackground = true, Name = "Domain updater" }.Start();
        }

        /// <summary>The public address may have changed: look now instead of at the next 5-minute check.</summary>
        public void CheckNow() { try { _now.Set(); } catch (ObjectDisposedException) { } }

        /// <summary>"pc.example.com", without scheme, port, path or spaces; null when it cannot be a domain name.</summary>
        public static string CleanDomain(string typed)
        {
            string d = (typed ?? "").Trim().ToLowerInvariant();
            int scheme = d.IndexOf("://", StringComparison.Ordinal);
            if (scheme >= 0) d = d.Substring(scheme + 3);
            int end = d.IndexOfAny(new[] { '/', ':', '?' });
            if (end >= 0) d = d.Substring(0, end);
            d = d.TrimEnd('.');
            IPAddress ip;
            if (d.Length > 253 || d.IndexOf('.') <= 0 || IPAddress.TryParse(d, out ip)) return null;
            return Regex.IsMatch(d, @"^([a-z0-9]([a-z0-9\-]{0,61}[a-z0-9])?\.)+[a-z0-9\-]{2,63}$") ? d : null;
        }

        private void Loop()
        {
            int failures = 0;
            WaitHandle[] wake = { _stop.Token.WaitHandle, _now };
            while (!_stop.IsCancellationRequested)
            {
                int wait = 300000;
                try
                {
                    IPAddress v4 = _ipv4(), v6 = _ipv6();
                    if (v4 == null && v6 == null)
                    {
                        Set(false, "waiting for this PC's public address", null);
                        wait = 5000;
                    }
                    else
                    {
                        string error = Update(v4, v6);
                        failures = error == null ? 0 : failures + 1;
                        if (error != null)
                        {
                            Set(false, error, "[Domain] " + _domain + " was not updated: " + error + ".");
                            wait = failures < 3 ? 30000 : 300000;
                        }
                    }
                }
                catch (Exception ex)
                {
                    failures++;
                    string why = Http.Explain(ex);
                    Set(false, why, "[Domain] " + _domain + " was not updated: " + why + ".");
                    wait = failures < 3 ? 30000 : 300000;
                }
                WaitHandle.WaitAny(wake, wait);
            }
        }

        private void Set(bool ok, string status, string logLine)
        {
            bool changed = ok != Ok || status != Status;
            Ok = ok;
            Status = status;
            if (logLine != null && logLine != _lastLogged) { _lastLogged = logLine; _log(logLine); }
            if (changed && Changed != null && !_stop.IsCancellationRequested) { try { Changed(); } catch { } }
        }

        /// <summary>Null when the domain is right now, else why not.</summary>
        private string Update(IPAddress v4, IPAddress v6)
        {
            string addresses = v4 + "|" + v6;
            string where = string.Join(" and ", new object[] { v4, v6 }.Where(a => a != null).Select(a => a.ToString()));
            if (_provider == None)
            {
                IPAddress[] points;
                try { points = Dns.GetHostAddresses(_domain); }
                catch (SocketException) { return "the name does not exist yet; point it to " + where; }
                if (!points.Any(p => p.Equals(v4) || p.Equals(v6))) return "it points to " + string.Join(", ", points.Take(2).Select(p => p.ToString())) + ", but this PC is " + where;
                Set(true, "points to this PC", "[Domain] " + _domain + " points to this PC (" + where + ").");
                return null;
            }

            if (addresses != _lastSent)
            {
                string error = _provider == DuckDns ? UpdateDuckDns(v4, v6) : _provider == Cloudflare ? UpdateCloudflare(v4, v6) : UpdateCustom(v4, v6);
                if (error != null) return error;
                _lastSent = addresses;
                _log("[Domain] " + _domain + " now points to " + where + ".");
            }
            Set(true, "points to this PC", null);
            return null;
        }

        private string UpdateDuckDns(IPAddress v4, IPAddress v6)
        {
            string name = _domain.EndsWith(".duckdns.org") ? _domain.Substring(0, _domain.Length - 12) : _domain;
            string answer = Http.Send("GET", DuckDnsUrl + "?domains=" + Uri.EscapeDataString(name) + "&token=" + Uri.EscapeDataString(_secret) +
                (v4 != null ? "&ip=" + v4 : "") + (v6 != null ? "&ipv6=" + Uri.EscapeDataString(v6.ToString()) : ""), null, null, null, 15000);
            return answer.TrimStart().StartsWith("OK", StringComparison.OrdinalIgnoreCase) ? null : "DuckDNS refused it; check the name and the token";
        }

        private string UpdateCustom(IPAddress v4, IPAddress v6)
        {
            Uri uri;
            string url = _secret.Replace("{domain}", Uri.EscapeDataString(_domain)).Replace("{ip}", v4 == null ? "" : v4.ToString())
                                .Replace("{ipv6}", v6 == null ? "" : Uri.EscapeDataString(v6.ToString()));
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri) || (uri.Scheme != "https" && uri.Scheme != "http")) return "the update address is not a web address";
            Dictionary<string, string> headers = new Dictionary<string, string>();
            if (uri.UserInfo.Length > 0)
            {
                // "https://user:password@provider/..." as most providers document it
                headers["Authorization"] = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(Uri.UnescapeDataString(uri.UserInfo)));
                url = uri.Scheme + "://" + uri.Authority + uri.PathAndQuery;
            }
            string answer = Http.Send("GET", url, null, null, headers, 15000).Trim();
            // The "dyndns2" words that mean no; they come with HTTP 200.
            Match bad = Regex.Match(answer, @"^(badauth|nohost|notfqdn|abuse|badagent|911|KO)\b", RegexOptions.IgnoreCase);
            return bad.Success ? "the provider answered \"" + bad.Value + "\"" : null;
        }

        private string UpdateCloudflare(IPAddress v4, IPAddress v6)
        {
            Dictionary<string, string> auth = new Dictionary<string, string> { { "Authorization", "Bearer " + _secret } };
            // The zone is the domain itself or one of its parents.
            string zone = null;
            string[] labels = _domain.Split('.');
            for (int i = 0; i < labels.Length - 1 && zone == null; i++)
            {
                ArrayList zones = Results(Http.Send("GET", CloudflareApi + "/zones?name=" + string.Join(".", labels.Skip(i)), null, null, auth, 15000));
                if (zones.Count > 0) zone = (string)((Dictionary<string, object>)zones[0])["id"];
            }
            if (zone == null) return "this Cloudflare token has no access to " + _domain;
            if (v4 != null) PutCloudflareRecord(zone, "A", v4, auth);
            if (v6 != null) PutCloudflareRecord(zone, "AAAA", v6, auth);
            return null;
        }

        private void PutCloudflareRecord(string zone, string type, IPAddress address, Dictionary<string, string> auth)
        {
            string records = CloudflareApi + "/zones/" + zone + "/dns_records";
            ArrayList existing = Results(Http.Send("GET", records + "?type=" + type + "&name=" + _domain, null, null, auth, 15000));
            // Not proxied: Cloudflare's proxy only passes web traffic, a direct connection needs the real address.
            string body = new JavaScriptSerializer().Serialize(new Dictionary<string, object>
            {
                { "type", type }, { "name", _domain }, { "content", address.ToString() }, { "ttl", 60 }, { "proxied", false }, { "comment", "TurboRemote" }
            });
            if (existing.Count == 0) { Http.Send("POST", records, body, "application/json", auth, 15000); return; }
            Dictionary<string, object> record = (Dictionary<string, object>)existing[0];
            if ((string)record["content"] == address.ToString() && Equals(record.ContainsKey("proxied") ? record["proxied"] : false, false)) return;
            Http.Send("PUT", records + "/" + (string)record["id"], body, "application/json", auth, 15000);
        }

        private static ArrayList Results(string json)
        {
            Dictionary<string, object> all = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
            object result;
            return all != null && all.TryGetValue("result", out result) && result is ArrayList ? (ArrayList)result : new ArrayList();
        }

        public void Dispose()
        {
            _stop.Cancel();
            CheckNow();
        }
    }

    /// <summary>
    /// Cloudflare Tunnel: a web address that reaches this PC from any network, also where only web traffic gets out.
    /// Needs Cloudflare's free program cloudflared on the Host; viewers need nothing. Without a token it opens a
    /// "quick tunnel" under a random name; with one, the user's own tunnel and domain.
    /// </summary>
    public sealed class CloudflareTunnel : IDisposable
    {
        private readonly int _webPort;
        private readonly string _domain, _token, _exe;
        private readonly Action<string> _log;
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private Process _process;
        private readonly object _sync = new object();
        private string _lastLogged = "";

        /// <summary>"wss://name" while the tunnel is up, else "".</summary>
        public string Url { get; private set; }
        public event Action Changed;

        public CloudflareTunnel(string exe, int webPort, string domain, string token, Action<string> log)
        {
            _exe = exe;
            _webPort = webPort;
            _domain = domain;
            _token = token;
            _log = log;
            Url = "";
            Task.Run(() => SuperviseAsync());
        }

        /// <summary>cloudflared.exe from TURBOREMOTE_CLOUDFLARED, next to TurboRemote, its installer's folder or PATH; null if absent.</summary>
        public static string FindProgram()
        {
            List<string> places = new List<string>();
            string custom = Environment.GetEnvironmentVariable("TURBOREMOTE_CLOUDFLARED");
            if (!string.IsNullOrWhiteSpace(custom)) return File.Exists(custom.Trim()) ? custom.Trim() : null;
            places.Add(AppDomain.CurrentDomain.BaseDirectory);
            places.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "cloudflared"));
            places.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "cloudflared"));
            places.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WinGet\Links"));
            places.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'));
            foreach (string dir in places)
            {
                try
                {
                    string exe = Path.Combine(dir.Trim().Trim('"'), "cloudflared.exe");
                    if (Path.IsPathRooted(exe) && File.Exists(exe)) return exe;
                }
                catch { }
            }
            return null;
        }

        /// <summary>"https://words-like-these.trycloudflare.com" in a line of cloudflared's output, or null.</summary>
        public static string ParseQuickTunnelName(string line)
        {
            Match m = Regex.Match(line ?? "", @"https://([a-z0-9\-]+\.trycloudflare\.com)", RegexOptions.IgnoreCase);
            // It also prints the address of its own service.
            return m.Success && !m.Groups[1].Value.StartsWith("api.", StringComparison.OrdinalIgnoreCase) ? m.Groups[1].Value.ToLowerInvariant() : null;
        }

        private async Task SuperviseAsync()
        {
            int failures = 0;
            while (!_stop.IsCancellationRequested)
            {
                Stopwatch ran = Stopwatch.StartNew();
                try { await RunOnceAsync().ConfigureAwait(false); }
                catch (Exception ex) { Say("[Cloudflare] cloudflared could not be started: " + ex.Message); }
                SetUrl("");
                if (_stop.IsCancellationRequested) return;
                failures = ran.ElapsedMilliseconds > 120000 ? 1 : failures + 1;
                if (failures == 1) Say("[Cloudflare] The tunnel closed; opening it again.");
                try { await Task.Delay(failures < 4 ? 5000 : 60000, _stop.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            }
        }

        private Task RunOnceAsync()
        {
            bool own = !string.IsNullOrEmpty(_token);
            ProcessStartInfo psi = new ProcessStartInfo
            {
                FileName = _exe,
                Arguments = own ? "tunnel --no-autoupdate run" : "tunnel --no-autoupdate --url http://127.0.0.1:" + _webPort,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            // In the environment, not on the command line, where every program on this PC could read it.
            if (own) psi.EnvironmentVariables["TUNNEL_TOKEN"] = _token;
            TaskCompletionSource<bool> ended = new TaskCompletionSource<bool>();
            Process p = new Process { StartInfo = psi, EnableRaisingEvents = true };
            p.OutputDataReceived += (s, e) => OnLine(e.Data, own);
            p.ErrorDataReceived += (s, e) => OnLine(e.Data, own);
            p.Exited += (s, e) => ended.TrySetResult(true);
            lock (_sync)
            {
                if (_stop.IsCancellationRequested) return Task.FromResult(0);
                p.Start();
                ChildPrograms.Tie(p);
                _process = p;
            }
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            return ended.Task;
        }

        private void OnLine(string line, bool own)
        {
            if (string.IsNullOrEmpty(line) || _stop.IsCancellationRequested) return;
            if (own)
            {
                if (line.IndexOf("Registered tunnel connection", StringComparison.OrdinalIgnoreCase) >= 0) SetUrl("wss://" + _domain);
            }
            else
            {
                string name = ParseQuickTunnelName(line);
                if (name != null) SetUrl("wss://" + name);
            }
            Match error = Regex.Match(line, @"\b(ERR|error)\b\s*(.{3,200})");
            if (error.Success && Url.Length == 0) Say("[Cloudflare] " + error.Groups[2].Value.Trim());
        }

        private void SetUrl(string url)
        {
            if (Url == url) return;
            Url = url;
            if (url.Length > 0) Say("[Cloudflare] Tunnel open: viewers can connect to " + url + " from any network.");
            if (Changed != null && !_stop.IsCancellationRequested) { try { Changed(); } catch { } }
        }

        private void Say(string text)
        {
            if (text == _lastLogged) return;
            _lastLogged = text;
            _log(text);
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_stop.IsCancellationRequested) return;
                _stop.Cancel();
                try { if (_process != null && !_process.HasExited) _process.Kill(); } catch { }
            }
        }
    }
}
