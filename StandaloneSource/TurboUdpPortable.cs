using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TurboCore
{
    /// <summary>
    /// Waits of a few milliseconds that are really that long. Windows' ordinary timers tick every 15.6 ms, so a "2 ms"
    /// wait took 16 and 60 pictures per second were out of reach; and Windows 11 ignores a program's wish for finer
    /// ticks while its window is covered or minimized, the normal state of a Host. High-resolution waitable timers
    /// (Windows 10 1803 and later) are not affected by that. One instance per waiting thread.
    /// </summary>
    public sealed class PreciseWait : IDisposable
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWaitableTimerEx(IntPtr attributes, string name, uint flags, uint access);
        [DllImport("kernel32.dll")] private static extern bool SetWaitableTimer(IntPtr timer, ref long due, int period, IntPtr routine, IntPtr arg, bool resume);
        [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
        [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint ms);

        private sealed class TimerHandle : WaitHandle
        {
            public TimerHandle(IntPtr h) { SafeWaitHandle = new Microsoft.Win32.SafeHandles.SafeWaitHandle(h, true); }
        }

        private readonly TimerHandle _timer;
        private readonly bool _finerTicks;
        private readonly WaitHandle[] _two = new WaitHandle[2];

        public PreciseWait()
        {
            IntPtr h = CreateWaitableTimerEx(IntPtr.Zero, null, 2 /* high resolution */, 0x1F0003);
            if (h == IntPtr.Zero)
            {
                h = CreateWaitableTimerEx(IntPtr.Zero, null, 0, 0x1F0003);
                try { timeBeginPeriod(1); _finerTicks = true; } catch { }
            }
            _timer = new TimerHandle(h);
        }

        /// <summary>Waits this long, or until <paramref name="wake"/> is set: then true.</summary>
        public bool Wait(double ms, WaitHandle wake = null)
        {
            if (ms <= 0) return wake != null && wake.WaitOne(0);
            long due = -(long)(Math.Min(ms, 60000) * 10000); // in 100 ns, negative for "from now"
            if (!SetWaitableTimer(_timer.SafeWaitHandle.DangerousGetHandle(), ref due, 0, IntPtr.Zero, IntPtr.Zero, false))
            {
                if (wake != null) return wake.WaitOne((int)Math.Ceiling(ms));
                Thread.Sleep((int)Math.Ceiling(ms));
                return false;
            }
            if (wake == null) { _timer.WaitOne(); return false; }
            _two[0] = wake;
            _two[1] = _timer;
            return WaitHandle.WaitAny(_two) == 0;
        }

        public void Dispose()
        {
            _timer.Dispose();
            if (_finerTicks) { try { timeEndPeriod(1); } catch { } }
        }
    }

    /// <summary>
    /// One UDP socket that carries any number of peer-to-peer links, and asks STUN servers for this PC's public
    /// address through that same socket (the address is only valid for the socket that asked).
    /// Packets for links it does not know are dropped without an answer, so a port scan sees nothing.
    /// </summary>
    public sealed class UdpEndpoint : IDisposable
    {
        private const int SIO_UDP_CONNRESET = unchecked((int)0x9800000C);

        [DllImport("ws2_32.dll", SetLastError = true)]
        private static extern int sendto(IntPtr socket, byte[] buffer, int length, int flags, byte[] to, int toLength);

        private readonly Socket _socket;
        private readonly IntPtr _handle;
        private readonly Dictionary<ulong, UdpLink> _links = new Dictionary<ulong, UdpLink>();
        private readonly Dictionary<string, TaskCompletionSource<IPEndPoint>> _stun = new Dictionary<string, TaskCompletionSource<IPEndPoint>>();
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);
        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private volatile bool _disposed;

        /// <summary>The viewer's socket serves one link: close it once that link is gone.</summary>
        public bool DisposeWhenUnused { get; set; }

        /// <summary>No new links; the socket closes when the last one that is open now has ended.</summary>
        public void Retire()
        {
            lock (_links)
            {
                DisposeWhenUnused = true;
                if (_links.Count > 0) return;
            }
            Dispose();
        }

        public bool DualStack { get; private set; }
        public int LocalPort { get; private set; }

        /// <summary>Monotonic microseconds.</summary>
        internal static long NowUs() { return Clock.ElapsedTicks * 1000000 / Stopwatch.Frequency; }

        /// <summary>Binds <paramref name="port"/>, or any free port when it is 0 or taken.</summary>
        public UdpEndpoint(int port = 0)
        {
            _socket = Bind(port);
            LocalPort = ((IPEndPoint)_socket.LocalEndPoint).Port;
            _handle = _socket.Handle;
            try { _socket.ReceiveBufferSize = 4 * 1024 * 1024; _socket.SendBufferSize = 2 * 1024 * 1024; } catch { }
            // Otherwise an ICMP "port unreachable" from one peer fails the next receive for everyone.
            try { _socket.IOControl(SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null); } catch { }
            new Thread(ReceiveLoop) { IsBackground = true, Name = "UDP receive", Priority = ThreadPriority.AboveNormal }.Start();
            new Thread(TimerLoop) { IsBackground = true, Name = "UDP timer", Priority = ThreadPriority.AboveNormal }.Start();
        }

        private Socket Bind(int port)
        {
            for (int attempt = 0; ; attempt++)
            {
                int p = attempt == 0 ? port : 0;
                if (Socket.OSSupportsIPv6)
                {
                    Socket s6 = null;
                    try
                    {
                        s6 = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
                        s6.DualMode = true;
                        s6.Bind(new IPEndPoint(IPAddress.IPv6Any, p));
                        DualStack = true;
                        return s6;
                    }
                    catch (SocketException) { if (s6 != null) s6.Close(); }
                }
                Socket s4 = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                try
                {
                    s4.Bind(new IPEndPoint(IPAddress.Any, p));
                    return s4;
                }
                catch (SocketException)
                {
                    s4.Close();
                    if (attempt > 0 || port == 0) throw;
                }
            }
        }

        /// <summary>The address family this socket needs; null when it cannot reach <paramref name="ep"/> at all.</summary>
        internal byte[] ToSockAddr(IPEndPoint ep)
        {
            if (ep.AddressFamily == AddressFamily.InterNetwork && DualStack) ep = new IPEndPoint(ep.Address.MapToIPv6(), ep.Port);
            else if (ep.AddressFamily == AddressFamily.InterNetworkV6 && !DualStack) return null;
            SocketAddress sa = ep.Serialize();
            byte[] raw = new byte[sa.Size];
            for (int i = 0; i < raw.Length; i++) raw[i] = sa[i];
            return raw;
        }

        /// <summary>Straight to Winsock: Socket.SendTo allocates and re-encodes the address for every packet.</summary>
        internal void Send(byte[] buffer, int length, byte[] sockAddr)
        {
            if (_disposed || sockAddr == null) return;
            sendto(_handle, buffer, length, 0, sockAddr, sockAddr.Length); // a failed send is a lost packet: the link repeats it
        }

        internal void Wake() { try { _wake.Set(); } catch (ObjectDisposedException) { } }

        private void ReceiveLoop()
        {
            byte[] buf = new byte[65536];
            EndPoint any = new IPEndPoint(DualStack ? IPAddress.IPv6Any : IPAddress.Any, 0);
            int errors = 0;
            List<UdpLink> touched = new List<UdpLink>();
            while (!_disposed)
            {
                int n;
                EndPoint from = any;
                try
                {
                    n = _socket.ReceiveFrom(buf, ref from);
                    errors = 0;
                }
                catch (ObjectDisposedException) { return; }
                catch (SocketException)
                {
                    if (_disposed) return;
                    if (++errors > 20) Thread.Sleep(20); // an oversized datagram, or an adapter that just went away
                    continue;
                }

                try { Dispatch(buf, n, NetAddress.Normalize((IPEndPoint)from), touched); }
                catch { } // a malformed packet from anyone must not stop the socket

                // One acknowledgement for everything that arrived together.
                int waiting;
                try { waiting = _socket.Available; } catch { waiting = 0; }
                if (waiting == 0 && touched.Count > 0)
                {
                    foreach (UdpLink l in touched) l.AfterReceiveBurst();
                    touched.Clear();
                }
            }
        }

        private void Dispatch(byte[] buf, int n, IPEndPoint from, List<UdpLink> touched)
        {
            if (n >= 20 && buf[0] <= 1 && buf[4] == 0x21 && buf[5] == 0x12 && buf[6] == 0xA4 && buf[7] == 0x42)
            {
                OnStunPacket(buf, n);
                return;
            }
            if (n < 9) return;
            UdpLink link;
            lock (_links)
            {
                if (!_links.TryGetValue(BitConverter.ToUInt64(buf, 1), out link)) return;
            }
            if (link.OnPacket(buf, n, from) && !touched.Contains(link)) touched.Add(link);
        }

        private void TimerLoop()
        {
            List<UdpLink> now = new List<UdpLink>();
            using (PreciseWait wait = new PreciseWait())
            {
                while (!_disposed)
                {
                    now.Clear();
                    lock (_links) now.AddRange(_links.Values);
                    long t = NowUs();
                    long next = t + 1000000;
                    foreach (UdpLink l in now)
                    {
                        long due;
                        try { due = l.OnTimer(t); } catch { due = t + 10000; }
                        if (due < next) next = due;
                    }
                    long waitUs = next - NowUs();
                    if (waitUs <= 0) continue;
                    try
                    {
                        if (now.Count == 0) _wake.WaitOne(); // nothing to do until a link is added
                        else wait.Wait(waitUs / 1000.0, _wake);
                    }
                    catch (ObjectDisposedException) { return; }
                }
            }
        }

        internal void Add(UdpLink link)
        {
            lock (_links)
            {
                if (_disposed) throw new ObjectDisposedException("UdpEndpoint");
                _links[link.Id] = link;
            }
            Wake();
        }

        internal void Remove(UdpLink link)
        {
            lock (_links)
            {
                UdpLink current;
                if (_links.TryGetValue(link.Id, out current) && ReferenceEquals(current, link)) _links.Remove(link.Id);
                if (_links.Count > 0 || !DisposeWhenUnused) return;
            }
            Task.Run(() => Dispose());
        }

        public bool Knows(ulong id) { lock (_links) return _links.ContainsKey(id); }
        public int LinkCount { get { lock (_links) return _links.Count; } }

        /// <summary>
        /// This socket's address as <paramref name="server"/> sees it, or null when it does not answer in time.
        /// </summary>
        public async Task<IPEndPoint> AskStunAsync(IPEndPoint server, int timeoutMs, CancellationToken ct)
        {
            byte[] to = ToSockAddr(server);
            if (to == null) return null;
            byte[] req = new byte[20];
            req[1] = 1; // binding request
            req[4] = 0x21; req[5] = 0x12; req[6] = 0xA4; req[7] = 0x42;
            byte[] id = new byte[12];
            using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(id);
            Buffer.BlockCopy(id, 0, req, 8, 12);
            string key = Convert.ToBase64String(id);
            TaskCompletionSource<IPEndPoint> answer = new TaskCompletionSource<IPEndPoint>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_stun) _stun[key] = answer;
            try
            {
                Stopwatch sw = Stopwatch.StartNew();
                int wait = 200;
                while (sw.ElapsedMilliseconds < timeoutMs)
                {
                    Send(req, req.Length, to);
                    int slice = (int)Math.Min(wait, Math.Max(1, timeoutMs - sw.ElapsedMilliseconds));
                    if (await Task.WhenAny(answer.Task, Task.Delay(slice, ct)).ConfigureAwait(false) == answer.Task) return answer.Task.Result;
                    ct.ThrowIfCancellationRequested();
                    wait *= 2;
                }
                return null;
            }
            finally
            {
                lock (_stun) _stun.Remove(key);
            }
        }

        private void OnStunPacket(byte[] buf, int n)
        {
            if (buf[0] != 1 || buf[1] != 1) return; // only "binding success"
            string key = Convert.ToBase64String(buf, 8, 12);
            TaskCompletionSource<IPEndPoint> waiting;
            lock (_stun) if (!_stun.TryGetValue(key, out waiting)) return;
            IPEndPoint mapped = ParseStunAddress(buf, n);
            if (mapped != null) waiting.TrySetResult(mapped);
        }

        /// <summary>XOR-MAPPED-ADDRESS (0x0020), or the older MAPPED-ADDRESS (0x0001), of a STUN answer.</summary>
        public static IPEndPoint ParseStunAddress(byte[] buf, int n)
        {
            IPEndPoint plain = null;
            int end = Math.Min(n, 20 + ((buf[2] << 8) | buf[3]));
            for (int i = 20; i + 4 <= end; )
            {
                int type = (buf[i] << 8) | buf[i + 1];
                int len = (buf[i + 2] << 8) | buf[i + 3];
                int v = i + 4;
                if (v + len > end) break;
                if ((type == 0x0020 || type == 0x0001) && len >= 8)
                {
                    bool xor = type == 0x0020;
                    int size = buf[v + 1] == 2 ? 16 : 4;
                    if (len >= 4 + size)
                    {
                        int port = (buf[v + 2] << 8) | buf[v + 3];
                        byte[] a = new byte[size];
                        Buffer.BlockCopy(buf, v + 4, a, 0, size);
                        if (xor)
                        {
                            port ^= 0x2112;
                            for (int k = 0; k < size; k++) a[k] ^= buf[4 + k]; // cookie, then transaction id
                        }
                        IPEndPoint ep = NetAddress.Normalize(new IPEndPoint(new IPAddress(a), port));
                        if (port > 0)
                        {
                            if (xor) return ep;
                            plain = ep;
                        }
                    }
                }
                i = v + ((len + 3) & ~3);
            }
            return plain;
        }

        public void Dispose()
        {
            if (_disposed) return;
            List<UdpLink> links;
            lock (_links) links = new List<UdpLink>(_links.Values);
            foreach (UdpLink l in links) l.Abort("The connection was closed.");
            _disposed = true;
            try { _socket.Close(); } catch { }
            _wake.Set();
            lock (_links) _links.Clear();
        }
    }

    /// <summary>
    /// A reliable, ordered byte stream between two PCs over UDP, so it can pass home routers that let no TCP
    /// connection in. Both sides send to each other at the same moment ("hole punching"), which makes each router
    /// take the other's packets for answers.
    /// Compared with TCP over the same path: one lost packet is repeated after about one round trip instead of
    /// slowing the whole stream, the speed follows the measured bandwidth (in the manner of BBR) rather than halving
    /// at every loss, and the session survives the viewer moving to another network.
    /// What it carries is encrypted and authenticated by the session on top; the packets that open and move the
    /// path carry their own signature.
    /// </summary>
    public sealed class UdpLink : TurboLink
    {
        private const byte TypeData = 0xD1, TypeFin = 0xD2, TypeAck = 0xA1, TypeProbe = 0xB1;
        private const byte FlagReply = 1, FlagUse = 2, FlagFromHost = 4, FlagClose = 8;
        internal const int HeaderSize = 21;    // type, link id (8), packet number (4), stream offset (8)
        internal const int MaxPayload = 1200;  // fits every path with IPv6's minimum packet size
        private const int ProbeSize = 34;      // type, link id (8), flags, stamp (8), signature (16)
        private const int MaxCandidates = 16;
        private const int MaxAckRanges = 48;
        private const long ReceiveWindow = 8 * 1024 * 1024;
        private const long SilenceLimitUs = 10 * 1000000L;
        private const long QuietUs = 1500000;  // longer than the probes' usual answer: look for another way
        private const long LingerUs = 3 * 1000000L;
        private const long AckDelayUs = 4000;

        private enum Phase { Opening, Open, Closing, Closed }

        private sealed class Segment
        {
            public long Offset;
            public int Length;
            public byte[] Packet; // header + payload, ready to send (only the packet number changes)
            public bool Acked, Fin, Sent;
        }

        private struct SentPacket
        {
            public Segment Seg;
            public long SentUs, DeliveredAtSend, DeliveredTimeAtSend, FirstSentAtSend;
            public int Bytes;
            public bool Acked, Lost, AppLimited;
        }

        private sealed class Path
        {
            public IPEndPoint Ep;
            public byte[] SockAddr;
            public bool Validated;
            public long RttUs = long.MaxValue, HeardUs;
        }

        private readonly UdpEndpoint _endpoint;
        private readonly object _sync = new object();
        private readonly bool _isViewer;
        private readonly byte[] _idBytes;
        private readonly HMACSHA256 _probeMac;
        private readonly LinkStream _stream;
        private Phase _phase = Phase.Opening;
        private string _failure;

        // Paths
        private readonly List<Path> _paths = new List<Path>();
        private Path _path;                       // the one in use
        private long _openStartedUs, _openLimitUs, _firstValidUs, _nextProbeUs, _lastHeardUs, _lastPeerStamp;
        private TaskCompletionSource<bool> _opened = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Sending
        private readonly Queue<Segment> _unsent = new Queue<Segment>();
        private readonly Queue<Segment> _repeat = new Queue<Segment>();
        private Segment _tail;                    // last unsent segment; small writes join it
        private SentPacket[] _sent = new SentPacket[1024];
        private uint _sentFirst = 1, _nextPacket = 1; // [_sentFirst, _nextPacket) are in _sent, by number modulo its length
        private long _writeOffset, _buffered, _inflight, _peerMaxData = 256 * 1024;
        private TaskCompletionSource<bool> _writeWaiter;
        private long _srtt, _rttVar, _lastElicitUs, _lossTimerUs = long.MaxValue;
        private int _ptoCount;
        private uint _largestAcked;
        private uint _reorder = 3;
        private Segment _finSegment;
        private long _closeStartedUs;
        private long _timerPlanUs;                // when the timer thread will look at this link again

        // Repeating the last packet of a burst on a lossy path
        private Segment _echo;
        private long _echoDueUs = long.MaxValue;
        private double _lossRate;

        // Speed control
        private enum Mode { Startup, Drain, ProbeBandwidth, ProbeRtt }
        private Mode _mode = Mode.Startup;
        private const int InitialWindow = 32 * MaxPayload;
        private long _cwnd = InitialWindow;
        private long _delivered, _deliveredTimeUs, _firstSentUs, _appLimitedUntil = -1, _nextRoundDelivered;
        private long _round, _bwInsertRound = -1;
        private readonly double[] _bwRing = new double[10];  // bytes per microsecond, best of each of the last rounds
        private int _bwIndex;
        private double _fullBandwidth;
        private int _fullRounds, _cycle;
        private long _cycleStartUs, _probeRttEndUs;
        // Smallest round trip of this and the previous 10 s: the path without queues, following it when it changes.
        private long _minRtt = long.MaxValue, _minRttNow = long.MaxValue, _minRttBefore = long.MaxValue, _minRttSinceUs;
        private double _tokens;
        private long _tokensAtUs;
        private long _lostThisRound, _ackedThisRound;
        private static readonly double[] CycleGain = { 1.25, 0.75, 1, 1, 1, 1, 1, 1 };

        // Receiving
        private readonly uint[] _ackStart = new uint[MaxAckRanges], _ackEnd = new uint[MaxAckRanges]; // newest first
        private readonly int[] _ackTold = new int[MaxAckRanges]; // how often each range was reported unchanged
        private int _ackRanges;
        private long _largestAtUs, _ackDueUs = long.MaxValue;
        private int _unackedPackets;
        private bool _ackNow;
        private long _receiveNext, _consumed, _finOffset = -1, _advertised;
        private readonly Dictionary<long, byte[]> _early = new Dictionary<long, byte[]>();
        private readonly Queue<byte[]> _ready = new Queue<byte[]>();
        private int _readyPos;
        private TaskCompletionSource<bool> _readWaiter;

        // For tests and the status line
        public long PacketsSent { get; private set; }
        public long PacketsRepeated { get; private set; }

        public ulong Id { get; private set; }

        internal UdpLink(UdpEndpoint endpoint, ulong id, byte[] key, bool isViewer, IEnumerable<IPEndPoint> candidates, int openTimeoutMs)
        {
            _endpoint = endpoint;
            Id = id;
            _isViewer = isViewer;
            _idBytes = BitConverter.GetBytes(id);
            _probeMac = new HMACSHA256(key);
            _stream = new LinkStream(this);
            long now = UdpEndpoint.NowUs();
            _openStartedUs = now;
            _openLimitUs = now + openTimeoutMs * 1000L;
            _nextProbeUs = now;
            _lastHeardUs = now;
            foreach (IPEndPoint ep in candidates) AddPath(ep);
        }

        /// <summary>
        /// Viewer side: opens a link to a Host that has been told about <paramref name="id"/>. Throws
        /// TimeoutException when neither router lets the other side through.
        /// </summary>
        public static async Task<UdpLink> ConnectAsync(UdpEndpoint endpoint, ulong id, byte[] key, IEnumerable<IPEndPoint> candidates, int timeoutMs, CancellationToken ct)
        {
            UdpLink link = new UdpLink(endpoint, id, key, true, candidates, timeoutMs);
            endpoint.Add(link);
            using (ct.Register(() => link.Abort("Cancelled.")))
            {
                bool ok = await link._opened.Task.ConfigureAwait(false);
                if (ok && !ct.IsCancellationRequested) return link;
                link.Abort("Cancelled.");
                ct.ThrowIfCancellationRequested();
                throw new TimeoutException("The two networks do not let a direct connection through.");
            }
        }

        /// <summary>Host side: answers the viewer that announced <paramref name="id"/>; false when it never got through.</summary>
        public static async Task<UdpLink> AcceptAsync(UdpEndpoint endpoint, ulong id, byte[] key, IEnumerable<IPEndPoint> candidates, int timeoutMs)
        {
            UdpLink link = new UdpLink(endpoint, id, key, false, candidates, timeoutMs);
            endpoint.Add(link);
            return await link._opened.Task.ConfigureAwait(false) ? link : null;
        }

        public override Stream Stream { get { return _stream; } }
        public override bool Connected { get { lock (_sync) return _phase == Phase.Open; } }
        public override string RemoteText { get { return base.RemoteText + " (peer-to-peer)"; } }
        public double RttMs { get { lock (_sync) return _srtt / 1000.0; } }
        public double MegabitsPerSecond { get { lock (_sync) return Bandwidth() * 8; } }

        // ------------------------------------------------------------------ paths

        private Path AddPath(IPEndPoint ep)
        {
            ep = NetAddress.Normalize(ep);
            foreach (Path known in _paths) if (known.Ep.Equals(ep)) return known;
            byte[] sa = _endpoint.ToSockAddr(ep);
            if (sa == null) return null;
            if (_paths.Count >= MaxCandidates)
            {
                // A viewer that keeps changing networks: forget an address that never answered, else the oldest.
                Path drop = _paths.Find(x => !x.Validated && !ReferenceEquals(x, _path)) ?? _paths.Find(x => !ReferenceEquals(x, _path));
                _paths.Remove(drop);
            }
            Path p = new Path { Ep = ep, SockAddr = sa };
            _paths.Add(p);
            return p;
        }

        private byte[] BuildProbe(byte flags, long stamp)
        {
            byte[] b = new byte[ProbeSize];
            b[0] = TypeProbe;
            Buffer.BlockCopy(_idBytes, 0, b, 1, 8);
            b[9] = (byte)(flags | (_isViewer ? 0 : FlagFromHost));
            Buffer.BlockCopy(BitConverter.GetBytes(stamp), 0, b, 10, 8);
            byte[] mac = _probeMac.ComputeHash(b, 0, 18);
            Buffer.BlockCopy(mac, 0, b, 18, 16);
            return b;
        }

        private bool ProbeIsGenuine(byte[] buf, int n)
        {
            if (n != ProbeSize) return false;
            // From the other side, not our own packet bounced back at us.
            if (((buf[9] & FlagFromHost) != 0) != _isViewer) return false;
            byte[] mac = _probeMac.ComputeHash(buf, 0, 18);
            int diff = 0;
            for (int i = 0; i < 16; i++) diff |= mac[i] ^ buf[18 + i];
            return diff == 0;
        }

        private void SendProbe(Path p, byte flags, long stamp)
        {
            byte[] b = BuildProbe(flags, stamp);
            _endpoint.Send(b, b.Length, p.SockAddr);
        }

        private void OnProbe(byte[] buf, int n, IPEndPoint from, long now)
        {
            if (!ProbeIsGenuine(buf, n)) return;
            byte flags = buf[9];
            long stamp = BitConverter.ToInt64(buf, 10);
            _lastHeardUs = now;

            if ((flags & FlagClose) != 0)
            {
                // Everything sent before the close has its own offsets; an abort means the rest no longer matters.
                FailLocked("The other PC closed the connection.", false);
                return;
            }

            Path p = AddPath(from); // also an address nobody announced: a router that picked another port for us
            if (p == null) return;
            p.HeardUs = now;
            if ((flags & FlagReply) != 0)
            {
                p.Validated = true;
                long rtt = now - stamp;
                if (rtt > 0 && rtt < 30000000) p.RttUs = Math.Min(p.RttUs, rtt);
                if (_firstValidUs == 0) _firstValidUs = now;
                if (_isViewer && _phase == Phase.Opening && now - _firstValidUs >= SettleUs()) ChoosePathLocked(now);
                else if (_isViewer && _phase == Phase.Open && !ReferenceEquals(p, _path) && now - _path.HeardUs > QuietUs)
                {
                    // The way in use is dead and this one answers (this PC left the network it began on): change over.
                    _path = p;
                    RemoteEndPoint = p.Ep;
                    SendProbe(p, FlagUse, now);
                }
                return;
            }

            SendProbe(p, FlagReply, stamp);
            if (!_isViewer && (flags & FlagUse) != 0 && stamp > _lastPeerStamp)
            {
                // The viewer decides which path is used, and moves it when its own network changes. The stamp only
                // ever goes up, so a recorded packet cannot pull the session elsewhere.
                _lastPeerStamp = stamp;
                p.Validated = true;
                if (!ReferenceEquals(_path, p))
                {
                    _path = p;
                    RemoteEndPoint = p.Ep;
                }
                if (_phase == Phase.Opening) OpenLocked(now);
            }
        }

        /// <summary>How long to look for a better path once one works: LAN and IPv6 answers come within this.</summary>
        private long SettleUs()
        {
            long best = long.MaxValue;
            foreach (Path p in _paths) if (p.Validated && p.RttUs < best) best = p.RttUs;
            return best == long.MaxValue ? 60000 : Math.Max(10000, Math.Min(120000, best));
        }

        private void ChoosePathLocked(long now)
        {
            Path best = null;
            foreach (Path p in _paths)
            {
                if (p.Validated && (best == null || p.RttUs < best.RttUs)) best = p;
            }
            if (best == null) return;
            _path = best;
            RemoteEndPoint = best.Ep;
            SendProbe(best, FlagUse, now);
            _nextProbeUs = now + 50000;
            OpenLocked(now);
        }

        private void OpenLocked(long now)
        {
            _phase = Phase.Open;
            _lastHeardUs = now;
            _path.HeardUs = now;
            _minRttSinceUs = now;
            _cycleStartUs = now;
            _tokensAtUs = now;
            _timerPlanUs = long.MaxValue;
            if (_path.RttUs != long.MaxValue)
            {
                _srtt = _path.RttUs;
                _rttVar = _srtt / 2;
                _minRtt = _minRttNow = _path.RttUs;
            }
            _opened.TrySetResult(true);
        }

        // ------------------------------------------------------------------ timers (the endpoint's timer thread)

        /// <summary>Does what is due and returns when it wants to be called again.</summary>
        internal long OnTimer(long now)
        {
            lock (_sync)
            {
                if (_phase == Phase.Closed) return long.MaxValue;
                if (_phase == Phase.Opening) return OnOpeningTimer(now);

                if (now - _lastHeardUs > SilenceLimitUs)
                {
                    FailLocked("The direct connection went silent.", true);
                    return long.MaxValue;
                }
                if (_phase == Phase.Closing && (now - _closeStartedUs > LingerUs || (_finSegment != null && _finSegment.Acked && _buffered <= 0)))
                {
                    FinishCloseLocked();
                    return long.MaxValue;
                }

                if (now >= _nextProbeUs)
                {
                    // Keeps both routers' doors open, measures, and (from the viewer) moves the path when its network
                    // changed. When the other side has gone quiet, ask more often: that is how a move is noticed.
                    bool quiet = _path != null && now - _path.HeardUs > QuietUs;
                    if (_path != null) SendProbe(_path, _isViewer ? FlagUse : (byte)0, now);
                    if (quiet && _isViewer)
                    {
                        foreach (Path p in _paths) if (!ReferenceEquals(p, _path)) SendProbe(p, 0, now);
                    }
                    _nextProbeUs = now + (quiet ? 250000 : _isViewer && now - _openStartedUs < 2000000 ? 200000 : 1000000);
                }

                if (now >= _lossTimerUs) DetectLossLocked(now);
                long pto = PtoDeadline();
                if (now >= pto) OnProbeTimeoutLocked(now);
                if (now >= _ackDueUs) SendAckLocked(now);
                if (now >= _echoDueUs) SendEchoLocked(now);
                _timerPlanUs = NextDue(PumpLocked(now));
                if (_phase == Phase.Closing) _timerPlanUs = Math.Min(_timerPlanUs, now + 20000);
                return _timerPlanUs;
            }
        }

        private long NextDue(long paced)
        {
            long next = Math.Min(_nextProbeUs, Math.Min(_lossTimerUs, Math.Min(PtoDeadline(), Math.Min(_ackDueUs, Math.Min(_echoDueUs, paced)))));
            return next;
        }

        /// <summary>Sends what may go out now; true when the timer thread must be woken for an earlier appointment.</summary>
        private bool PumpAndPlanLocked(long now)
        {
            return NextDue(PumpLocked(now)) < _timerPlanUs - 300;
        }

        /// <summary>
        /// When the last packet of a burst is lost, nothing after it reveals the loss and it takes a whole timeout to
        /// notice: the pointer or the end of a picture hangs. On a lossy path that one packet is simply sent twice.
        /// </summary>
        private void SendEchoLocked(long now)
        {
            Segment s = _echo;
            _echo = null;
            _echoDueUs = long.MaxValue;
            if (s != null && !s.Acked && _inflight + s.Length < _cwnd) Transmit(s, now);
        }

        private long OnOpeningTimer(long now)
        {
            if (now > _openLimitUs)
            {
                FailLocked("No direct path.", false);
                return long.MaxValue;
            }
            if (_isViewer && _firstValidUs != 0 && now - _firstValidUs >= SettleUs())
            {
                ChoosePathLocked(now);
                return now;
            }
            if (now >= _nextProbeUs)
            {
                foreach (Path p in _paths) SendProbe(p, 0, now);
                _nextProbeUs = now + (now - _openStartedUs < 2000000 ? 40000 : 150000);
            }
            long due = _nextProbeUs;
            if (_isViewer && _firstValidUs != 0) due = Math.Min(due, _firstValidUs + SettleUs());
            return due;
        }

        // ------------------------------------------------------------------ packets in (the endpoint's receive thread)

        /// <summary>True when the packet was data: <see cref="AfterReceiveBurst"/> should follow.</summary>
        internal bool OnPacket(byte[] buf, int n, IPEndPoint from)
        {
            lock (_sync)
            {
                if (_phase == Phase.Closed) return false;
                long now = UdpEndpoint.NowUs();
                if (buf[0] == TypeProbe) { OnProbe(buf, n, from, now); return false; }
                if (_phase == Phase.Opening) return false;
                Path path = _path == null ? null : KnownPath(from);
                if (path == null) return false;
                path.HeardUs = now;
                _lastHeardUs = now;
                switch (buf[0])
                {
                    case TypeData:
                    case TypeFin:
                        return OnDataLocked(buf, n, now);
                    case TypeAck:
                        OnAckLocked(buf, n, now);
                        return false;
                }
                return false;
            }
        }

        private Path KnownPath(IPEndPoint from)
        {
            if (_path.Ep.Equals(from)) return _path;
            foreach (Path p in _paths) if (p.Validated && p.Ep.Equals(from)) return p;
            return null;
        }

        private bool OnDataLocked(byte[] buf, int n, long now)
        {
            if (n < HeaderSize) return false;
            uint pn = BitConverter.ToUInt32(buf, 9);
            long offset = BitConverter.ToInt64(buf, 13);
            int len = n - HeaderSize;
            if (offset < 0 || offset + len > _consumed + ReceiveWindow) return false;

            if (RecordPacket(pn, now)) _ackNow = true; // a gap or a repeat: tell the sender at once
            _unackedPackets++;

            if (buf[0] == TypeFin && _finOffset < 0) _finOffset = offset;
            TaskCompletionSource<bool> wake = null;
            if (len > 0 && offset >= _receiveNext && _phase == Phase.Open)
            {
                byte[] data = new byte[len];
                Buffer.BlockCopy(buf, HeaderSize, data, 0, len);
                if (offset == _receiveNext)
                {
                    while (data != null)
                    {
                        _ready.Enqueue(data);
                        _receiveNext += data.Length;
                        if (_early.Count > 0 && _early.TryGetValue(_receiveNext, out data)) _early.Remove(_receiveNext);
                        else data = null;
                    }
                    wake = _readWaiter;
                    _readWaiter = null;
                }
                else if (_early.Count < 16384) _early[offset] = data;
            }
            if (_finOffset >= 0 && _receiveNext >= _finOffset && _readWaiter != null) { wake = _readWaiter; _readWaiter = null; }
            if (wake != null) wake.TrySetResult(true);
            return true;
        }

        /// <summary>Adds a packet number to the list to acknowledge. True when it was not simply the next one.</summary>
        private bool RecordPacket(uint pn, long now)
        {
            if (_ackRanges > 0 && pn == _ackEnd[0] + 1)
            {
                _ackEnd[0] = pn;
                _largestAtUs = now;
                return false;
            }
            if (_ackRanges == 0 || pn > _ackEnd[0])
            {
                InsertRange(0, pn);
                _largestAtUs = now;
                return true;
            }
            for (int i = 0; i < _ackRanges; i++)
            {
                if (pn >= _ackStart[i] && pn <= _ackEnd[i]) return true; // seen before
                if (pn == _ackStart[i] - 1)
                {
                    _ackStart[i] = pn;
                    _ackTold[i] = 0;
                    if (i + 1 < _ackRanges && _ackEnd[i + 1] + 1 == pn) { _ackStart[i] = _ackStart[i + 1]; RemoveRange(i + 1); }
                    return true;
                }
                if (pn == _ackEnd[i] + 1) { _ackEnd[i] = pn; _ackTold[i] = 0; return true; }
                if (pn > _ackEnd[i]) { InsertRange(i, pn); return true; }
            }
            if (_ackRanges < MaxAckRanges) InsertRange(_ackRanges, pn);
            return true;
        }

        private void InsertRange(int at, uint pn)
        {
            int last = Math.Min(_ackRanges, MaxAckRanges - 1);
            for (int i = last; i > at; i--) { _ackStart[i] = _ackStart[i - 1]; _ackEnd[i] = _ackEnd[i - 1]; _ackTold[i] = _ackTold[i - 1]; }
            _ackStart[at] = pn;
            _ackEnd[at] = pn;
            _ackTold[at] = 0;
            if (_ackRanges < MaxAckRanges) _ackRanges++;
        }

        private void RemoveRange(int at)
        {
            for (int i = at; i < _ackRanges - 1; i++) { _ackStart[i] = _ackStart[i + 1]; _ackEnd[i] = _ackEnd[i + 1]; _ackTold[i] = _ackTold[i + 1]; }
            _ackRanges--;
        }

        /// <summary>Everything that had arrived is processed: acknowledge now, or shortly if it was a single packet.</summary>
        internal void AfterReceiveBurst()
        {
            bool wake = false;
            lock (_sync)
            {
                if (_phase == Phase.Closed || _unackedPackets == 0) return;
                long now = UdpEndpoint.NowUs();
                if (_ackNow || _unackedPackets >= 2) SendAckLocked(now);
                else if (_ackDueUs == long.MaxValue) { _ackDueUs = now + AckDelayUs; wake = _ackDueUs < _timerPlanUs - 300; }
            }
            if (wake) _endpoint.Wake();
        }

        private void SendAckLocked(long now)
        {
            _ackDueUs = long.MaxValue;
            _unackedPackets = 0;
            _ackNow = false;
            if (_path == null || _ackRanges == 0) return;
            byte[] b = new byte[26 + _ackRanges * 8];
            b[0] = TypeAck;
            Buffer.BlockCopy(_idBytes, 0, b, 1, 8);
            PutUInt32(b, 9, _ackEnd[0]);
            PutUInt32(b, 13, (uint)Math.Max(0, Math.Min(1000000, now - _largestAtUs)));
            _advertised = _consumed + ReceiveWindow;
            PutInt64(b, 17, _advertised);
            b[25] = (byte)_ackRanges;
            for (int i = 0; i < _ackRanges; i++)
            {
                PutUInt32(b, 26 + i * 8, _ackStart[i]);
                PutUInt32(b, 30 + i * 8, _ackEnd[i]);
            }
            _endpoint.Send(b, b.Length, _path.SockAddr);

            // A lost packet's number never comes (its data is repeated under a new one), so every loss leaves a gap for
            // good. What was reported a dozen times has arrived; repeating all of it made each answer 400 bytes long,
            // which a mobile connection's slow upload notices.
            for (int i = _ackRanges - 1; i > 0; i--) if (++_ackTold[i] >= 12) RemoveRange(i);
        }

        private static void PutUInt32(byte[] b, int at, uint v)
        {
            b[at] = (byte)v; b[at + 1] = (byte)(v >> 8); b[at + 2] = (byte)(v >> 16); b[at + 3] = (byte)(v >> 24);
        }

        private static void PutInt64(byte[] b, int at, long v)
        {
            for (int i = 0; i < 8; i++) { b[at + i] = (byte)v; v >>= 8; }
        }

        // ------------------------------------------------------------------ acknowledgements and losses

        private void OnAckLocked(byte[] buf, int n, long now)
        {
            if (n < 26) return;
            uint largest = BitConverter.ToUInt32(buf, 9);
            long ackDelay = Math.Min(BitConverter.ToUInt32(buf, 13), 25000u);
            long maxData = BitConverter.ToInt64(buf, 17);
            int ranges = buf[25];
            if (n < 26 + ranges * 8 || largest >= _nextPacket) return;
            if (maxData > _peerMaxData) _peerMaxData = maxData;

            long ackedBytes = 0;
            bool anyNew = false;
            long newestSent = -1;
            SentPacket newest = default(SentPacket);
            for (int r = 0; r < ranges; r++)
            {
                uint from = BitConverter.ToUInt32(buf, 26 + r * 8), to = BitConverter.ToUInt32(buf, 30 + r * 8);
                if (from > to || to >= _nextPacket || to < _sentFirst) continue;
                if (from < _sentFirst) from = _sentFirst;
                for (uint pn = from; pn <= to; pn++)
                {
                    int i = (int)(pn % (uint)_sent.Length);
                    if (_sent[i].Acked) continue;
                    _sent[i].Acked = true;
                    anyNew = true;
                    if (_sent[i].Lost)
                    {
                        // It was only late: this path reorders packets more than assumed. Wait longer from now on.
                        uint distance = Math.Max(largest, _largestAcked) - pn;
                        _reorder = Math.Min(400u, Math.Max(_reorder, distance + 2));
                    }
                    else _inflight -= _sent[i].Bytes;
                    ackedBytes += _sent[i].Bytes;
                    _delivered += _sent[i].Bytes;
                    Segment s = _sent[i].Seg;
                    if (!s.Acked)
                    {
                        s.Acked = true;
                        _buffered -= s.Length;
                        s.Packet = null;
                    }
                    if (_sent[i].SentUs >= newestSent) { newestSent = _sent[i].SentUs; newest = _sent[i]; }
                }
            }

            if (anyNew)
            {
                _ptoCount = 0;
                _deliveredTimeUs = now;
                if (largest > _largestAcked) _largestAcked = largest;
                long rtt = now - newest.SentUs - ackDelay;
                if (rtt < 1) rtt = Math.Max(1, now - newest.SentUs);
                UpdateRtt(rtt, now);
                _ackedThisRound += ackedBytes;
                UpdateSpeedLocked(newest, ackedBytes, now);
                _firstSentUs = newest.SentUs;
                DetectLossLocked(now);
                ForgetSettled(now);
            }
            if (PumpAndPlanLocked(now)) _endpoint.Wake();
            ReleaseWriter();
        }

        private void UpdateRtt(long rtt, long now)
        {
            if (_srtt == 0) { _srtt = rtt; _rttVar = rtt / 2; }
            else
            {
                _rttVar += (Math.Abs(_srtt - rtt) - _rttVar) / 4;
                _srtt += (rtt - _srtt) / 8;
            }
            if (rtt < _minRttNow) _minRttNow = rtt;
            _minRtt = Math.Min(_minRttNow, _minRttBefore);
        }

        private void NextRttPeriod(long now)
        {
            _minRttBefore = _minRttNow;
            _minRttNow = long.MaxValue;
            _minRttSinceUs = now;
            _minRtt = _minRttBefore;
        }

        private void DetectLossLocked(long now)
        {
            _lossTimerUs = long.MaxValue;
            long wait = Math.Max(_srtt, 1000) + Math.Max(2000, _srtt / 4);
            for (uint pn = _sentFirst; pn < _largestAcked; pn++)
            {
                int i = (int)(pn % (uint)_sent.Length);
                if (_sent[i].Acked || _sent[i].Lost) continue;
                if (_largestAcked - pn >= _reorder || now - _sent[i].SentUs >= wait)
                {
                    MarkLost(i, true);
                }
                else
                {
                    long due = _sent[i].SentUs + wait;
                    if (due < _lossTimerUs) _lossTimerUs = due;
                }
            }
        }

        private void MarkLost(int i, bool repeatLater)
        {
            _sent[i].Lost = true;
            _inflight -= _sent[i].Bytes;
            _lostThisRound += _sent[i].Bytes;
            if (repeatLater && !_sent[i].Seg.Acked) _repeat.Enqueue(_sent[i].Seg);
        }

        private void ForgetSettled(long now)
        {
            long keepLost = _srtt + 100000; // a "lost" packet acknowledged within this shows it was only late
            while (_sentFirst < _nextPacket)
            {
                int i = (int)(_sentFirst % (uint)_sent.Length);
                if (!_sent[i].Acked && !(_sent[i].Lost && now - _sent[i].SentUs > keepLost)) break;
                _sent[i] = default(SentPacket);
                _sentFirst++;
            }
        }

        private long PtoDeadline()
        {
            bool blockedByPeer = _inflight <= 0 && _unsent.Count > 0;
            if (_inflight <= 0 && _repeat.Count == 0 && !blockedByPeer) return long.MaxValue;
            long pto = _srtt == 0 ? 300000 : _srtt + Math.Max(4 * _rttVar, 2000) + AckDelayUs + 3000;
            pto <<= Math.Min(_ptoCount, 6);
            return _lastElicitUs + Math.Min(pto, 1500000);
        }

        /// <summary>No acknowledgement in time: the end of a burst was lost, or all of it. Repeat the oldest data.</summary>
        private void OnProbeTimeoutLocked(long now)
        {
            _ptoCount++;
            if (_ptoCount >= 3)
            {
                for (uint pn = _sentFirst; pn < _nextPacket; pn++)
                {
                    int i = (int)(pn % (uint)_sent.Length);
                    if (!_sent[i].Acked && !_sent[i].Lost) MarkLost(i, true);
                }
                _inflight = 0;
                _cwnd = Math.Max(4 * MaxPayload, _cwnd / 2);
            }
            int sent = 0;
            for (uint pn = _sentFirst; pn < _nextPacket && sent < 2; pn++)
            {
                int i = (int)(pn % (uint)_sent.Length);
                if (_sent[i].Acked || _sent[i].Lost || _sent[i].Seg.Acked) continue;
                Segment s = _sent[i].Seg;
                MarkLost(i, false);
                Transmit(s, now); // right now, not through the queue
                sent++;
            }
            if (sent == 0)
            {
                // Nothing in flight, but the other side's window was full: ask for an update with an empty packet.
                Segment ping = new Segment { Offset = _unsent.Count > 0 ? _unsent.Peek().Offset : _writeOffset, Length = 0, Packet = NewPacket(0) };
                WriteHeader(ping, TypeData);
                Segment first = _repeat.Count > 0 ? _repeat.Dequeue() : ping;
                Transmit(first.Acked ? ping : first, now);
            }
            _lastElicitUs = now;
        }

        // ------------------------------------------------------------------ speed

        private double Bandwidth()
        {
            double best = 0;
            for (int i = 0; i < _bwRing.Length; i++) if (_bwRing[i] > best) best = _bwRing[i];
            return best;
        }

        private long Bdp(double gain)
        {
            double bw = Bandwidth();
            if (bw <= 0 || _minRtt == long.MaxValue) return InitialWindow;
            // The extra milliseconds cover delayed acknowledgements and 1 ms timers on very short paths.
            return (long)(gain * bw * _minRtt + bw * 4000) + 3 * MaxPayload;
        }

        private double PacingRate()
        {
            double gain = _mode == Mode.Startup ? 2.89 : _mode == Mode.Drain ? 0.35 : _mode == Mode.ProbeBandwidth ? CycleGain[_cycle] : 1;
            double bw = Bandwidth();
            if (bw <= 0) return 2.89 * InitialWindow / Math.Max(1000.0, _srtt == 0 ? 50000 : _srtt);
            return Math.Max(gain * bw, 0.002); // never below 2 KB/s
        }

        private void UpdateSpeedLocked(SentPacket p, long ackedBytes, long now)
        {
            bool roundStart = p.DeliveredAtSend >= _nextRoundDelivered;
            if (roundStart)
            {
                _nextRoundDelivered = _delivered;
                _round++;
                OnRoundEnd();
            }

            long interval = Math.Max(p.SentUs - p.FirstSentAtSend, now - p.DeliveredTimeAtSend);
            if (interval > 0 && (_minRtt == long.MaxValue || interval >= _minRtt / 2))
            {
                double rate = (_delivered - p.DeliveredAtSend) / (double)interval;
                // While the app had nothing to send, a low rate says nothing about the path.
                if (!p.AppLimited || rate >= Bandwidth())
                {
                    if (_bwInsertRound != _round)
                    {
                        _bwInsertRound = _round;
                        _bwIndex = (_bwIndex + 1) % _bwRing.Length;
                        _bwRing[_bwIndex] = 0;
                    }
                    if (rate > _bwRing[_bwIndex]) _bwRing[_bwIndex] = rate;
                }
            }

            if (_mode == Mode.Startup && roundStart && !p.AppLimited)
            {
                double bw = Bandwidth();
                if (bw >= _fullBandwidth * 1.25) { _fullBandwidth = bw; _fullRounds = 0; }
                else if (++_fullRounds >= 3) _mode = Mode.Drain;
            }
            if (_mode == Mode.Drain && _inflight <= Bdp(1)) { _mode = Mode.ProbeBandwidth; _cycle = 2; _cycleStartUs = now; }
            if (_mode == Mode.ProbeBandwidth)
            {
                long inPhase = now - _cycleStartUs;
                bool next = inPhase > _minRtt;
                if (_cycle == 1 && _inflight <= Bdp(1)) next = true; // drained: no need to hold back longer
                if (next) { _cycle = (_cycle + 1) % CycleGain.Length; _cycleStartUs = now; }
            }

            // A long transfer keeps a small queue in the routers, which hides the true round trip. When this period's
            // shortest one looks worse than the last period's, send less for a moment and look again. Screen traffic
            // pauses by itself, so its measurements are already good.
            if (_mode == Mode.ProbeRtt)
            {
                if (now > _probeRttEndUs) { _mode = Mode.ProbeBandwidth; _cycle = 2; _cycleStartUs = now; NextRttPeriod(now); }
            }
            else if (now - _minRttSinceUs > 10000000 && _minRttNow != long.MaxValue)
            {
                if (_mode != Mode.Startup && !p.AppLimited && _minRttBefore != long.MaxValue && _minRttNow > _minRttBefore + _minRttBefore / 10)
                {
                    _mode = Mode.ProbeRtt;
                    _probeRttEndUs = now + 80000 + _srtt;
                }
                else NextRttPeriod(now);
            }

            long target = _mode == Mode.Startup ? Bdp(2.89) : _mode == Mode.ProbeRtt ? Bdp(0.5) : Bdp(1.5);
            if (_mode == Mode.Startup) { if (_cwnd < target || _delivered < InitialWindow) _cwnd += ackedBytes; }
            else _cwnd = Math.Min(_cwnd + ackedBytes, target);
            if (_mode == Mode.ProbeRtt) _cwnd = target;
            if (_cwnd < 4 * MaxPayload) _cwnd = 4 * MaxPayload;
        }

        /// <summary>
        /// Some loss is normal on Wi-Fi and mobile links and does not slow the link down. Losing a large part of a
        /// round trip's packets means the path got narrower, or a router drops what exceeds its limit.
        /// </summary>
        private void OnRoundEnd()
        {
            long total = _ackedThisRound + _lostThisRound;
            if (total > 0) _lossRate += (_lostThisRound / (double)total - _lossRate) / 16;
            if (total > 24 * MaxPayload && _lostThisRound > total * 0.2)
            {
                for (int i = 0; i < _bwRing.Length; i++) _bwRing[i] *= 0.8;
                if (_mode == Mode.Startup) _mode = Mode.Drain;
            }
            _ackedThisRound = 0;
            _lostThisRound = 0;
        }

        // ------------------------------------------------------------------ packets out

        private byte[] NewPacket(int payload) { return new byte[HeaderSize + payload]; }

        private void WriteHeader(Segment s, byte type)
        {
            s.Packet[0] = type;
            Buffer.BlockCopy(_idBytes, 0, s.Packet, 1, 8);
            PutInt64(s.Packet, 13, s.Offset);
        }

        /// <summary>Sends what the path can take now. Returns when to look again (only when waiting for its turn).</summary>
        private long PumpLocked(long now)
        {
            if (_phase != Phase.Open && _phase != Phase.Closing) return long.MaxValue;
            double rate = PacingRate();
            double burst = Math.Max(10 * MaxPayload, rate * 4000);
            _tokens = Math.Min(burst, _tokens + rate * Math.Max(0, now - _tokensAtUs));
            _tokensAtUs = now;

            while (true)
            {
                while (_repeat.Count > 0 && _repeat.Peek().Acked) _repeat.Dequeue();
                bool repeat = _repeat.Count > 0;
                if (!repeat && _unsent.Count == 0)
                {
                    if (_inflight < _cwnd) _appLimitedUntil = Math.Max(1, _delivered + _inflight);
                    return long.MaxValue;
                }
                Segment s = repeat ? _repeat.Peek() : _unsent.Peek();
                if (_inflight > 0 && _inflight + s.Length > _cwnd) return long.MaxValue; // an acknowledgement will call again
                if (!repeat && s.Offset + s.Length > _peerMaxData) return long.MaxValue;
                if (_tokens <= 0)
                {
                    double quantum = Math.Max(MaxPayload, rate * 1000);
                    return now + (long)Math.Max(500, (quantum - _tokens) / rate);
                }
                if (repeat) { _repeat.Dequeue(); PacketsRepeated++; }
                else { _unsent.Dequeue(); if (ReferenceEquals(s, _tail)) _tail = null; }
                Transmit(s, now);
                _tokens -= HeaderSize + s.Length + 28;
                if (_lossRate > 0.003 && _unsent.Count == 0 && _repeat.Count == 0) { _echo = s; _echoDueUs = now + 3000; }
            }
        }

        private void Transmit(Segment s, long now)
        {
            if (_nextPacket - _sentFirst >= (uint)_sent.Length) GrowSent();
            uint pn = _nextPacket++;
            if (_inflight <= 0) { _firstSentUs = now; _deliveredTimeUs = now; }
            int bytes = HeaderSize + s.Length;
            _sent[(int)(pn % (uint)_sent.Length)] = new SentPacket
            {
                Seg = s, SentUs = now, Bytes = bytes,
                DeliveredAtSend = _delivered, DeliveredTimeAtSend = _deliveredTimeUs, FirstSentAtSend = _firstSentUs,
                AppLimited = _appLimitedUntil >= _delivered
            };
            _inflight += bytes;
            _lastElicitUs = now;
            s.Sent = true;
            PutUInt32(s.Packet, 9, pn);
            PacketsSent++;
            _endpoint.Send(s.Packet, bytes, _path.SockAddr);
        }

        private void GrowSent()
        {
            SentPacket[] bigger = new SentPacket[_sent.Length * 2];
            for (uint pn = _sentFirst; pn < _nextPacket; pn++) bigger[(int)(pn % (uint)bigger.Length)] = _sent[(int)(pn % (uint)_sent.Length)];
            _sent = bigger;
        }

        // ------------------------------------------------------------------ the stream

        /// <summary>
        /// How much may wait here to be sent. Small on slow paths, so a file transfer cannot put seconds of data in
        /// front of the next picture; large enough to keep a fast path busy.
        /// </summary>
        private long SendBufferLimit()
        {
            double bw = Bandwidth();
            long rtt = _minRtt == long.MaxValue ? 50000 : _minRtt;
            return Math.Max(96 * 1024, Math.Min(8 * 1024 * 1024, (long)(bw * (2 * rtt + 40000))));
        }

        private void ReleaseWriter()
        {
            if (_writeWaiter != null && _buffered < SendBufferLimit())
            {
                TaskCompletionSource<bool> w = _writeWaiter;
                _writeWaiter = null;
                w.TrySetResult(true);
            }
        }

        private async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            using (ct.Register(() => CancelWaiter(true)))
            {
                while (count > 0)
                {
                    Task wait = null;
                    bool wake = false;
                    lock (_sync)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (_phase != Phase.Open) throw new IOException(_failure ?? "The connection is closed.");
                        long room = SendBufferLimit() - _buffered;
                        if (room <= 0)
                        {
                            if (_writeWaiter == null) _writeWaiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                            wait = _writeWaiter.Task;
                        }
                        else
                        {
                            int take = (int)Math.Min(count, Math.Max(room, MaxPayload));
                            QueueLocked(buffer, offset, take);
                            offset += take;
                            count -= take;
                            wake = PumpAndPlanLocked(UdpEndpoint.NowUs());
                        }
                    }
                    if (wake) _endpoint.Wake();
                    if (wait != null) await wait.ConfigureAwait(false);
                }
            }
        }

        private void QueueLocked(byte[] buffer, int offset, int count)
        {
            _buffered += count;
            while (count > 0)
            {
                int take;
                if (_tail != null && !_tail.Sent && !_tail.Fin && _tail.Length < MaxPayload)
                {
                    take = Math.Min(count, MaxPayload - _tail.Length);
                    if (_tail.Packet.Length < HeaderSize + _tail.Length + take)
                    {
                        byte[] bigger = NewPacket(MaxPayload);
                        Buffer.BlockCopy(_tail.Packet, 0, bigger, 0, HeaderSize + _tail.Length);
                        _tail.Packet = bigger;
                    }
                    Buffer.BlockCopy(buffer, offset, _tail.Packet, HeaderSize + _tail.Length, take);
                    _tail.Length += take;
                }
                else
                {
                    take = Math.Min(count, MaxPayload);
                    _tail = new Segment { Offset = _writeOffset, Length = take, Packet = NewPacket(take) };
                    Buffer.BlockCopy(buffer, offset, _tail.Packet, HeaderSize, take);
                    WriteHeader(_tail, TypeData);
                    _unsent.Enqueue(_tail);
                }
                _writeOffset += take;
                offset += take;
                count -= take;
            }
        }

        private async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            if (count == 0) return 0;
            using (ct.Register(() => CancelWaiter(false)))
            {
                while (true)
                {
                    Task wait;
                    lock (_sync)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (_ready.Count > 0)
                        {
                            int got = 0;
                            while (got < count && _ready.Count > 0)
                            {
                                byte[] d = _ready.Peek();
                                int take = Math.Min(count - got, d.Length - _readyPos);
                                Buffer.BlockCopy(d, _readyPos, buffer, offset + got, take);
                                got += take;
                                _readyPos += take;
                                if (_readyPos == d.Length) { _ready.Dequeue(); _readyPos = 0; }
                            }
                            _consumed += got;
                            // The sender may be waiting for room: tell it once a good part of the window is free again.
                            if (_phase == Phase.Open && _consumed + ReceiveWindow - _advertised > ReceiveWindow / 4) SendAckLocked(UdpEndpoint.NowUs());
                            return got;
                        }
                        if (_finOffset >= 0 && _receiveNext >= _finOffset) return 0;
                        if (_phase != Phase.Open) throw new IOException(_failure ?? "The connection is closed.");
                        if (_readWaiter == null) _readWaiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        wait = _readWaiter.Task;
                    }
                    await wait.ConfigureAwait(false);
                }
            }
        }

        private void CancelWaiter(bool writer)
        {
            TaskCompletionSource<bool> w;
            lock (_sync)
            {
                w = writer ? _writeWaiter : _readWaiter;
                if (writer) _writeWaiter = null; else _readWaiter = null;
            }
            if (w != null) w.TrySetResult(false); // the loop then sees the cancelled token
        }

        // ------------------------------------------------------------------ closing

        /// <summary>Like closing a TCP connection: what was written still goes out, then the other side sees the end.</summary>
        public override void Close()
        {
            lock (_sync)
            {
                if (_phase == Phase.Opening) { FailLocked("The connection was closed.", false); return; }
                if (_phase != Phase.Open) return;
                _phase = Phase.Closing;
                _failure = "The connection was closed.";
                _closeStartedUs = UdpEndpoint.NowUs();
                _ready.Clear();
                _readyPos = 0;
                _early.Clear();
                _finSegment = new Segment { Offset = _writeOffset, Length = 0, Fin = true, Packet = NewPacket(0) };
                WriteHeader(_finSegment, TypeFin);
                _unsent.Enqueue(_finSegment);
                _tail = null;
                WakeWaitersLocked();
                PumpLocked(_closeStartedUs);
            }
            _endpoint.Wake();
        }

        /// <summary>Ends the link at once, telling the other side if it can.</summary>
        internal void Abort(string why)
        {
            lock (_sync) FailLocked(why, true);
        }

        private void FinishCloseLocked()
        {
            for (int i = 0; i < 2; i++) SendClose();
            _phase = Phase.Closed;
            _endpoint.Remove(this);
        }

        private void SendClose()
        {
            if (_path == null) return;
            SendProbe(_path, FlagClose, UdpEndpoint.NowUs());
        }

        private void FailLocked(string why, bool tellPeer)
        {
            if (_phase == Phase.Closed) return;
            if (tellPeer) SendClose();
            _phase = Phase.Closed;
            if (_failure == null) _failure = why;
            _unsent.Clear();
            _repeat.Clear();
            _early.Clear();
            _opened.TrySetResult(false);
            WakeWaitersLocked();
            _endpoint.Remove(this);
        }

        private void WakeWaitersLocked()
        {
            if (_readWaiter != null) { _readWaiter.TrySetResult(false); _readWaiter = null; }
            if (_writeWaiter != null) { _writeWaiter.TrySetResult(false); _writeWaiter = null; }
        }

        private sealed class LinkStream : ByteStream
        {
            private readonly UdpLink _link;
            public LinkStream(UdpLink link) { _link = link; }
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) { return _link.ReadAsync(buffer, offset, count, ct); }
            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) { return _link.WriteAsync(buffer, offset, count, ct); }
            protected override void Dispose(bool disposing) { if (disposing) _link.Close(); base.Dispose(disposing); }
        }
    }
}
