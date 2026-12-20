using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TurboCore
{
    /// <summary>
    /// One connection to the other PC, whatever carries it: TCP, a web socket (domain behind Cloudflare or a reverse
    /// proxy) or peer-to-peer UDP. The sign-in and the encrypted session on top are the same for all of them.
    /// </summary>
    public abstract class TurboLink : IDisposable
    {
        public abstract Stream Stream { get; }
        public abstract bool Connected { get; }
        public abstract void Close();

        /// <summary>The peer's address as seen from here; null when unknown. Never an IPv4-mapped IPv6 address.</summary>
        public IPEndPoint RemoteEndPoint { get; protected set; }

        /// <summary>For logs: "1.2.3.4:5678", or what else is known about the peer.</summary>
        public virtual string RemoteText { get { return RemoteEndPoint != null ? RemoteEndPoint.ToString() : "Unknown"; } }

        public void Dispose() { Close(); }

        public static TurboLink FromTcp(TcpClient client) { return new TcpTurboLink(client); }
    }

    public sealed class TcpTurboLink : TurboLink
    {
        private readonly TcpClient _client;

        public TcpTurboLink(TcpClient client)
        {
            _client = client;
            try { RemoteEndPoint = NetAddress.Normalize(client.Client.RemoteEndPoint as IPEndPoint); } catch { }
        }

        public TcpClient Client { get { return _client; } }
        public override Stream Stream { get { return _client.GetStream(); } }
        public override bool Connected { get { try { return _client.Connected; } catch { return false; } } }
        public override void Close() { try { _client.Close(); } catch { } }

        private int _sendBuffer;

        /// <summary>
        /// No Nagle delay and OS keep-alive. The receive buffer is left to Windows, which lets it grow with the link: a
        /// fixed 256 KB allowed no more than 20 Mbit/s over a 100 ms connection.
        /// </summary>
        public void Tune()
        {
            _client.NoDelay = true;
            NetworkHelper.EnableKeepAlive(_client.Client);
            FitSendBuffer(256 * 1024);
        }

        /// <summary>
        /// How much may wait inside Windows. As much as the link holds and a little more: less wastes speed, more puts
        /// a running file transfer in front of every picture.
        /// </summary>
        public void FitSendBuffer(double bytes)
        {
            int size = (int)Math.Max(48 * 1024, Math.Min(2 * 1024 * 1024, bytes));
            if (_sendBuffer > 0 && Math.Abs(size - _sendBuffer) < _sendBuffer / 4) return;
            _sendBuffer = size;
            try { _client.SendBufferSize = size; } catch { }
        }
    }

    /// <summary>Questions about IP addresses that decide routes, lock-outs and what may face the Internet.</summary>
    public static class NetAddress
    {
        /// <summary>
        /// A dual-stack socket reports IPv4 peers as ::ffff:a.b.c.d. Left like that, 127.0.0.1 no longer counted as
        /// loopback and LAN addresses no longer counted as LAN.
        /// </summary>
        public static IPAddress Normalize(IPAddress a)
        {
            if (a == null) return null;
            if (a.IsIPv4MappedToIPv6) return a.MapToIPv4();
            return a;
        }

        public static IPEndPoint Normalize(IPEndPoint ep)
        {
            if (ep == null) return null;
            return ep.Address.IsIPv4MappedToIPv6 ? new IPEndPoint(ep.Address.MapToIPv4(), ep.Port) : ep;
        }

        /// <summary>10/8, 172.16/12, 192.168/16, 169.254/16; IPv6 link-local and fc00::/7.</summary>
        public static bool IsPrivate(IPAddress address)
        {
            IPAddress a = Normalize(address);
            if (a == null) return false;
            byte[] b = a.GetAddressBytes();
            if (a.AddressFamily == AddressFamily.InterNetwork)
            {
                return b[0] == 10 || (b[0] == 172 && (b[1] & 0xF0) == 16) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
            }
            return a.IsIPv6LinkLocal || a.IsIPv6SiteLocal || (b[0] & 0xFE) == 0xFC;
        }

        /// <summary>100.64.0.0/10: Tailscale's range, and what providers use behind their shared addresses (CGNAT).</summary>
        public static bool IsSharedRange(IPAddress address)
        {
            IPAddress a = Normalize(address);
            if (a == null || a.AddressFamily != AddressFamily.InterNetwork) return false;
            byte[] b = a.GetAddressBytes();
            return b[0] == 100 && (b[1] & 0xC0) == 0x40;
        }

        /// <summary>An address other Internet users can have or reach: not loopback, private, shared, multicast or unset.</summary>
        public static bool IsPublic(IPAddress address)
        {
            IPAddress a = Normalize(address);
            if (a == null || IPAddress.IsLoopback(a) || IsPrivate(a) || IsSharedRange(a)) return false;
            byte[] b = a.GetAddressBytes();
            if (a.AddressFamily == AddressFamily.InterNetwork) return b[0] != 0 && b[0] < 224;
            return (b[0] & 0xE0) == 0x20; // 2000::/3, the global unicast range
        }

        /// <summary>
        /// What a wrong key is counted against. One IPv6 customer has at least a whole /64 and could otherwise use a
        /// fresh address for every guess. On one's own network the /64 is everybody at home or in the office, so there
        /// each PC counts for itself.
        /// </summary>
        public static string LockoutBucket(IPAddress address, bool onOwnNetwork = false)
        {
            IPAddress a = Normalize(address);
            if (a == null) return "unknown";
            if (a.AddressFamily != AddressFamily.InterNetworkV6 || IPAddress.IsLoopback(a)) return a.ToString();
            if (onOwnNetwork || IsPrivate(a)) return new IPAddress(a.GetAddressBytes()).ToString(); // without the adapter number
            byte[] b = a.GetAddressBytes();
            for (int i = 8; i < 16; i++) b[i] = 0;
            return new IPAddress(b) + "/64";
        }

        /// <summary>True for a public IPv6 address in one of this PC's own /64 networks: the same home or office.</summary>
        public static bool IsOnOwnIPv6Network(IPAddress address, IEnumerable<IPAddress> ownAddresses)
        {
            IPAddress a = Normalize(address);
            if (a == null || a.AddressFamily != AddressFamily.InterNetworkV6) return false;
            byte[] b = a.GetAddressBytes();
            foreach (IPAddress own in ownAddresses)
            {
                if (own.AddressFamily != AddressFamily.InterNetworkV6) continue;
                byte[] o = own.GetAddressBytes();
                bool same = true;
                for (int i = 0; i < 8 && same; i++) same = b[i] == o[i];
                if (same) return true;
            }
            return false;
        }

        /// <summary>"1.2.3.4:80", "[2001:db8::1]:80"; null when it is not an address with a port.</summary>
        public static IPEndPoint ParseEndPoint(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            int colon = text.LastIndexOf(':');
            if (colon <= 0) return null;
            string host = text.Substring(0, colon);
            if (host.StartsWith("[") && host.EndsWith("]")) host = host.Substring(1, host.Length - 2);
            else if (host.IndexOf(':') >= 0) return null; // an IPv6 address without brackets is ambiguous
            IPAddress a;
            int port;
            if (!IPAddress.TryParse(host, out a) || !int.TryParse(text.Substring(colon + 1), out port) || port < 1 || port > 65535) return null;
            return new IPEndPoint(a, port);
        }
    }

    /// <summary>
    /// The viewer's end of a web-socket connection. Windows' own client is used, so a company proxy set in Windows
    /// is used too: for some networks this is the only way out.
    /// </summary>
    public sealed class WebSocketClientLink : TurboLink
    {
        private readonly ClientWebSocket _ws;
        private readonly ClientStream _stream;
        private readonly string _url;
        private int _closed;

        private WebSocketClientLink(ClientWebSocket ws, string url)
        {
            _ws = ws;
            _url = url;
            _stream = new ClientStream(ws);
        }

        public override Stream Stream { get { return _stream; } }
        public override bool Connected { get { return Volatile.Read(ref _closed) == 0 && _ws.State == WebSocketState.Open; } }
        public override string RemoteText { get { return _url; } }

        public override void Close()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            try { _ws.Abort(); } catch { }
            try { _ws.Dispose(); } catch { }
        }

        public static async Task<TurboLink> ConnectAsync(string url, CancellationToken ct)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            ClientWebSocket ws = new ClientWebSocket();
            try
            {
                ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
                ws.Options.SetBuffer(64 * 1024, 64 * 1024);
                ws.Options.AddSubProtocol(WebSocketServer.SubProtocol);
                await ws.ConnectAsync(new Uri(url), ct).ConfigureAwait(false);
                return new WebSocketClientLink(ws, url);
            }
            catch
            {
                try { ws.Dispose(); } catch { }
                throw;
            }
        }

        private sealed class ClientStream : ByteStream
        {
            private readonly ClientWebSocket _ws;
            public ClientStream(ClientWebSocket ws) { _ws = ws; }

            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
            {
                while (true)
                {
                    WebSocketReceiveResult r = await _ws.ReceiveAsync(new ArraySegment<byte>(buffer, offset, count), ct).ConfigureAwait(false);
                    if (r.MessageType == WebSocketMessageType.Close) return 0;
                    if (r.Count > 0) return r.Count; // an empty frame is not the end of the stream
                }
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
            {
                if (count == 0) return Task.FromResult(0);
                return _ws.SendAsync(new ArraySegment<byte>(buffer, offset, count), WebSocketMessageType.Binary, true, ct);
            }
        }
    }

    /// <summary>A read/write stream without positions; only the async half is used by TurboRemote.</summary>
    public abstract class ByteStream : Stream
    {
        public override bool CanRead { get { return true; } }
        public override bool CanSeek { get { return false; } }
        public override bool CanWrite { get { return true; } }
        public override long Length { get { throw new NotSupportedException(); } }
        public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) { return Task.FromResult(0); }
        public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
        public override void SetLength(long value) { throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) { return ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult(); }
        public override void Write(byte[] buffer, int offset, int count) { WriteAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult(); }
    }

    /// <summary>
    /// The Host's web-socket door, for Cloudflare Tunnel and reverse proxies that run on this PC. It listens on
    /// 127.0.0.1 only: from outside it is reachable solely through such a program.
    /// </summary>
    public sealed class WebSocketServer : IDisposable
    {
        public const string SubProtocol = "turboremote";
        private const string AcceptGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
        private const int MaxHeadBytes = 16 * 1024;
        private const int HeadTimeoutMs = 10000;

        private readonly TcpListener _listener;
        private readonly Action<TurboLink> _onLink;

        public int Port { get; private set; }

        public WebSocketServer(int port, Action<TurboLink> onLink)
        {
            _onLink = onLink;
            _listener = new TcpListener(IPAddress.Loopback, port);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Task.Run(() => AcceptLoopAsync());
        }

        private async Task AcceptLoopAsync()
        {
            while (true)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false); }
                catch (ObjectDisposedException) { return; }
                catch (InvalidOperationException) { return; }
                catch (SocketException)
                {
                    // One aborted connection must not close the door; a closed listener throws one of the above next.
                    if (!_listener.Server.IsBound) return;
                    continue;
                }
                Task serve = Task.Run(() => ServeAsync(client));
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            try
            {
                TcpTurboLink tcp = new TcpTurboLink(client);
                tcp.Tune();
                NetworkStream stream = client.GetStream();
                string head;
                // On .NET Framework a pending socket read ignores its token, so a timeout closes the socket.
                using (CancellationTokenSource limit = new CancellationTokenSource(HeadTimeoutMs))
                using (limit.Token.Register(() => { try { client.Close(); } catch { } }))
                {
                    head = await ReadHeadAsync(stream).ConfigureAwait(false);
                }
                string key = head == null ? null : UpgradeKey(head);
                if (key == null)
                {
                    byte[] no = Encoding.ASCII.GetBytes("HTTP/1.1 426 Upgrade Required\r\nUpgrade: websocket\r\nConnection: close\r\nContent-Length: 0\r\n\r\n");
                    await stream.WriteAsync(no, 0, no.Length).ConfigureAwait(false);
                    client.Close();
                    return;
                }
                bool named = HeaderValue(head, "Sec-WebSocket-Protocol").IndexOf(SubProtocol, StringComparison.OrdinalIgnoreCase) >= 0;
                byte[] yes = Encoding.ASCII.GetBytes("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " +
                    AcceptFor(key) + "\r\n" + (named ? "Sec-WebSocket-Protocol: " + SubProtocol + "\r\n" : "") + "\r\n");
                await stream.WriteAsync(yes, 0, yes.Length).ConfigureAwait(false);
                _onLink(new ServerLink(tcp, stream));
            }
            catch
            {
                try { client.Close(); } catch { }
            }
        }

        /// <summary>
        /// The client's key when <paramref name="head"/> is a web-socket upgrade TurboRemote may take, else null.
        /// Browsers always send Origin and the viewer never does, so a web page open on this PC cannot use the door.
        /// </summary>
        public static string UpgradeKey(string head)
        {
            if (!head.StartsWith("GET ", StringComparison.Ordinal)) return null;
            if (HeaderValue(head, "Upgrade").IndexOf("websocket", StringComparison.OrdinalIgnoreCase) < 0) return null;
            if (HeaderValue(head, "Origin").Length > 0) return null;
            string key = HeaderValue(head, "Sec-WebSocket-Key");
            return key.Length > 0 && key.Length < 100 ? key : null;
        }

        private static string HeaderValue(string head, string name)
        {
            foreach (string line in head.Split('\n'))
            {
                int colon = line.IndexOf(':');
                if (colon > 0 && line.Substring(0, colon).Trim().Equals(name, StringComparison.OrdinalIgnoreCase)) return line.Substring(colon + 1).Trim();
            }
            return "";
        }

        private static string AcceptFor(string key)
        {
            using (SHA1 sha = SHA1.Create()) return Convert.ToBase64String(sha.ComputeHash(Encoding.ASCII.GetBytes(key + AcceptGuid)));
        }

        private static async Task<string> ReadHeadAsync(Stream s)
        {
            // Byte by byte, so nothing after the blank line is swallowed; it is a few hundred bytes from this same PC.
            byte[] one = new byte[1];
            StringBuilder head = new StringBuilder();
            while (head.Length < MaxHeadBytes)
            {
                if (await s.ReadAsync(one, 0, 1).ConfigureAwait(false) <= 0) return null;
                head.Append((char)one[0]);
                int n = head.Length;
                if (one[0] == '\n' && n >= 4 && head[n - 2] == '\r' && head[n - 3] == '\n' && head[n - 4] == '\r') return head.ToString();
            }
            return null;
        }

        public void Dispose() { try { _listener.Stop(); } catch { } }

        private sealed class ServerLink : TurboLink
        {
            private readonly TcpTurboLink _tcp;
            private readonly ServerStream _stream;

            public ServerLink(TcpTurboLink tcp, NetworkStream inner)
            {
                _tcp = tcp;
                _stream = new ServerStream(inner);
                RemoteEndPoint = tcp.RemoteEndPoint;
            }

            public override Stream Stream { get { return _stream; } }
            public override bool Connected { get { return _tcp.Connected && !_stream.PeerClosed; } }
            public override string RemoteText { get { return base.RemoteText + " (web)"; } }
            public override void Close() { _tcp.Close(); }
        }

        /// <summary>Server side of RFC 6455 as a byte stream: payloads in order, pings answered, frames sent unmasked.</summary>
        internal sealed class ServerStream : ByteStream
        {
            private readonly Stream _inner;
            private readonly SemaphoreSlim _writeLock = new SemaphoreSlim(1, 1);
            private readonly byte[] _head = new byte[14];
            private readonly byte[] _mask = new byte[4];
            private long _left;      // payload bytes of the current data frame still to come
            private int _maskPos;
            public volatile bool PeerClosed;

            public ServerStream(Stream inner) { _inner = inner; }

            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
            {
                while (_left == 0)
                {
                    if (PeerClosed || !await ReadFrameHeadAsync(ct).ConfigureAwait(false)) { PeerClosed = true; return 0; }
                }
                int n = await _inner.ReadAsync(buffer, offset, (int)Math.Min(count, _left), ct).ConfigureAwait(false);
                if (n <= 0) { PeerClosed = true; return 0; }
                for (int i = 0; i < n; i++) buffer[offset + i] ^= _mask[(_maskPos + i) & 3];
                _maskPos = (_maskPos + n) & 3;
                _left -= n;
                return n;
            }

            /// <summary>Reads up to the next data frame's payload. False at the end of the connection.</summary>
            private async Task<bool> ReadFrameHeadAsync(CancellationToken ct)
            {
                if (!await FillAsync(_head, 2, ct).ConfigureAwait(false)) return false;
                int opcode = _head[0] & 0x0F;
                bool masked = (_head[1] & 0x80) != 0;
                long length = _head[1] & 0x7F;
                if (!masked) throw new InvalidDataException("Web socket client frame without a mask.");
                if (length == 126)
                {
                    if (!await FillAsync(_head, 2, ct).ConfigureAwait(false)) return false;
                    length = (_head[0] << 8) | _head[1];
                }
                else if (length == 127)
                {
                    if (!await FillAsync(_head, 8, ct).ConfigureAwait(false)) return false;
                    length = 0;
                    for (int i = 0; i < 8; i++) length = (length << 8) | _head[i];
                    if (length < 0) throw new InvalidDataException("Web socket frame length out of range.");
                }
                if (!await FillAsync(_mask, 4, ct).ConfigureAwait(false)) return false;
                _maskPos = 0;

                if (opcode <= 2) { _left = length; return true; } // continuation, text or binary: all just bytes here
                if (length > 125) throw new InvalidDataException("Web socket control frame too long.");
                byte[] control = new byte[(int)length];
                if (length > 0 && !await FillAsync(control, (int)length, ct).ConfigureAwait(false)) return false;
                for (int i = 0; i < control.Length; i++) control[i] ^= _mask[i & 3];
                if (opcode == 8) return false;
                if (opcode == 9) await SendFrameAsync(0x8A, control, 0, control.Length, ct).ConfigureAwait(false);
                return true; // pong or ping handled; the caller looks at the next frame
            }

            private async Task<bool> FillAsync(byte[] target, int count, CancellationToken ct)
            {
                int got = 0;
                while (got < count)
                {
                    int n = await _inner.ReadAsync(target, got, count - got, ct).ConfigureAwait(false);
                    if (n <= 0) return false;
                    got += n;
                }
                return true;
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
            {
                return count == 0 ? Task.FromResult(0) : SendFrameAsync(0x82, buffer, offset, count, ct);
            }

            private async Task SendFrameAsync(byte first, byte[] buffer, int offset, int count, CancellationToken ct)
            {
                int headLen = count < 126 ? 2 : count < 65536 ? 4 : 10;
                byte[] frame = new byte[headLen + count];
                frame[0] = first;
                if (headLen == 2) frame[1] = (byte)count;
                else if (headLen == 4) { frame[1] = 126; frame[2] = (byte)(count >> 8); frame[3] = (byte)count; }
                else
                {
                    frame[1] = 127;
                    long len = count;
                    for (int i = 9; i >= 2; i--) { frame[i] = (byte)len; len >>= 8; }
                }
                Buffer.BlockCopy(buffer, offset, frame, headLen, count);
                // A pong is written from the reading side while frames are written from the sending side.
                await _writeLock.WaitAsync(ct).ConfigureAwait(false);
                try { await _inner.WriteAsync(frame, 0, frame.Length, ct).ConfigureAwait(false); }
                finally { _writeLock.Release(); }
            }
        }
    }

    /// <summary>
    /// Ties tunnel programs (ssh, cloudflared) to this process: Windows ends them with it, also when it crashes or is
    /// killed. Otherwise they stayed behind and kept a public address open that leads to this PC.
    /// </summary>
    public static class ChildPrograms
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateJobObject(IntPtr attributes, string name);
        [DllImport("kernel32.dll")] private static extern bool SetInformationJobObject(IntPtr job, int kind, byte[] info, int length);
        [DllImport("kernel32.dll")] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        private static readonly IntPtr _job = Create();

        private static IntPtr Create()
        {
            try
            {
                IntPtr job = CreateJobObject(IntPtr.Zero, null);
                // JOBOBJECT_EXTENDED_LIMIT_INFORMATION with only LimitFlags = KILL_ON_JOB_CLOSE set. The job closes
                // when this process is gone, however that happened.
                byte[] info = new byte[IntPtr.Size == 8 ? 144 : 112];
                BitConverter.GetBytes(0x2000).CopyTo(info, 16);
                if (job != IntPtr.Zero && SetInformationJobObject(job, 9, info, info.Length)) return job;
            }
            catch { }
            return IntPtr.Zero;
        }

        public static void Tie(Process child)
        {
            try { if (_job != IntPtr.Zero) AssignProcessToJobObject(_job, child.Handle); } catch { }
        }
    }
}
