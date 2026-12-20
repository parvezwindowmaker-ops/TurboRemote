using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;

/// <summary>
/// A bad network on this PC, for UDP: what arrives at <see cref="ViewerSide"/> leaves from <see cref="HostSide"/>
/// towards the Host and back, with delay, jitter, loss, duplicates, a bandwidth limit and a queue. To both ends it
/// looks like the other end's router.
/// </summary>
public sealed class NetSim : IDisposable
{
    private sealed class Packet { public byte[] Data; public long DueUs; public bool ToHost; }

    private readonly Socket _viewerSide;
    private Socket _hostSide;
    private readonly IPEndPoint _host;
    private EndPoint _viewer;
    private readonly List<Packet> _queue = new List<Packet>();
    private readonly Random _random = new Random(12345);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly long[] _linkFreeUs = new long[2];
    private volatile bool _stop;
    private readonly AutoResetEvent _arrived = new AutoResetEvent(false);

    public double OneWayMs = 0, JitterMs = 0, Loss = 0, Duplicate = 0;
    /// <summary>0 = unlimited. Bytes per second in each direction.</summary>
    public double BytesPerSecond = 0;
    /// <summary>How much the bottleneck's queue holds before it drops.</summary>
    public int QueueBytes = 256 * 1024;
    /// <summary>Nothing gets through in either direction.</summary>
    public volatile bool Down;
    public int Dropped;
    /// <summary>What arrived here from each side.</summary>
    public long PacketsFromViewer, BytesFromViewer, BytesFromHost;

    /// <summary>Where the viewer sends to.</summary>
    public IPEndPoint ViewerSide { get { return new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)_viewerSide.LocalEndPoint).Port); } }
    /// <summary>Where the Host sees the viewer.</summary>
    public IPEndPoint HostSide { get { return new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)_hostSide.LocalEndPoint).Port); } }

    public NetSim(int hostPort)
    {
        _host = new IPEndPoint(IPAddress.Loopback, hostPort);
        _viewerSide = NewSocket();
        _hostSide = NewSocket();
        Start(() => Receive(_viewerSide, true));
        Socket h = _hostSide;
        Start(() => Receive(h, false));
        Start(Deliver);
    }

    private static void Start(ThreadStart run) { new Thread(run) { IsBackground = true, Priority = ThreadPriority.AboveNormal }.Start(); }

    private static Socket NewSocket()
    {
        Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        s.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        s.ReceiveBufferSize = 4 * 1024 * 1024;
        s.IOControl(unchecked((int)0x9800000C), new byte[] { 0, 0, 0, 0 }, null);
        return s;
    }

    /// <summary>The viewer's router gives it a new public address (another network, or an expired mapping).</summary>
    public void MoveViewer()
    {
        Socket old = _hostSide;
        Socket fresh = NewSocket();
        _hostSide = fresh;
        Start(() => Receive(fresh, false));
        old.Close();
    }

    private void Receive(Socket s, bool toHost)
    {
        byte[] buf = new byte[65536];
        while (!_stop)
        {
            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
            int n;
            try { n = s.ReceiveFrom(buf, ref from); }
            catch (SocketException) { if (_stop || !s.IsBound) return; continue; }
            catch (ObjectDisposedException) { return; }
            if (toHost) { _viewer = from; Interlocked.Increment(ref PacketsFromViewer); Interlocked.Add(ref BytesFromViewer, n + 28); }
            else Interlocked.Add(ref BytesFromHost, n + 28);
            byte[] data = new byte[n];
            Buffer.BlockCopy(buf, 0, data, 0, n);
            lock (_queue)
            {
                if (Down || _random.NextDouble() < Loss) { Dropped++; continue; }
                long now = _clock.ElapsedTicks * 1000000 / Stopwatch.Frequency;
                int d = toHost ? 0 : 1;
                long leaves = now;
                if (BytesPerSecond > 0)
                {
                    long free = Math.Max(now, _linkFreeUs[d]);
                    if ((free - now) * BytesPerSecond / 1e6 > QueueBytes) { Dropped++; continue; }
                    leaves = free + (long)((n + 28) * 1e6 / BytesPerSecond);
                    _linkFreeUs[d] = leaves;
                }
                long due = leaves + (long)((OneWayMs + _random.NextDouble() * JitterMs) * 1000);
                Insert(new Packet { Data = data, DueUs = due, ToHost = toHost });
                if (_random.NextDouble() < Duplicate) Insert(new Packet { Data = data, DueUs = due + 500, ToHost = toHost });
                _arrived.Set();
            }
        }
    }

    private void Insert(Packet p)
    {
        int i = _queue.Count;
        while (i > 0 && _queue[i - 1].DueUs > p.DueUs) i--;
        _queue.Insert(i, p);
    }

    private void Deliver()
    {
        List<Packet> due = new List<Packet>();
        TurboCore.PreciseWait precise = new TurboCore.PreciseWait();
        while (!_stop)
        {
            double waitMs = 0;
            due.Clear();
            lock (_queue)
            {
                long now = _clock.ElapsedTicks * 1000000 / Stopwatch.Frequency;
                int n = 0;
                while (n < _queue.Count && _queue[n].DueUs <= now) n++;
                if (n > 0) { due.AddRange(_queue.GetRange(0, n)); _queue.RemoveRange(0, n); }
                else waitMs = _queue.Count == 0 ? 50 : Math.Max(0.1, Math.Min(50, (_queue[0].DueUs - now) / 1000.0));
            }
            if (waitMs > 0) precise.Wait(waitMs, _arrived);
            foreach (Packet p in due)
            {
                try
                {
                    if (p.ToHost) _hostSide.SendTo(p.Data, _host);
                    else if (_viewer != null) _viewerSide.SendTo(p.Data, _viewer);
                }
                catch { }
            }
        }
    }

    public void Dispose()
    {
        _stop = true;
        try { _viewerSide.Close(); } catch { }
        try { _hostSide.Close(); } catch { }
    }
}
