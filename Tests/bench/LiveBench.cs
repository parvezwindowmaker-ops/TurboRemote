using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using TurboCore;

// How old is the picture a viewer sees, and how many does it get? Starts a Host program, shows a window in constant
// motion that carries the time as black and white blocks, and reads that time from the received pictures. The
// connection goes through a simulated link (speed limit and delay).
//   LiveBench.exe <TurboRemote.exe> [seconds]
class LiveBench
{
    static readonly Stopwatch Clock = Stopwatch.StartNew();
    const int Blocks = 20, BlockSize = 36, Left = 64, Top = 64;

    /// <summary>A TCP link with a speed limit (bytes per ms) and a delay in each direction.</summary>
    static int Link(int target, double bytesPerMs, double oneWayMs)
    {
        TcpListener l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        new Thread(() =>
        {
            while (true)
            {
                TcpClient a;
                try { a = l.AcceptTcpClient(); } catch { return; }
                TcpClient b = new TcpClient();
                // Small buffers: what does not fit on the link waits in the sender, as on a real one.
                a.SendBufferSize = b.ReceiveBufferSize = 32768;
                try { b.Connect(IPAddress.Loopback, target); } catch (SocketException) { a.Close(); continue; }
                a.NoDelay = b.NoDelay = true;
                Pump(b, a, bytesPerMs, oneWayMs);
                Pump(a, b, bytesPerMs, oneWayMs);
            }
        }) { IsBackground = true }.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    static void Pump(TcpClient from, TcpClient to, double bytesPerMs, double oneWayMs)
    {
        Queue<KeyValuePair<double, byte[]>> way = new Queue<KeyValuePair<double, byte[]>>();
        new Thread(() =>
        {
            using (PreciseWait wait = new PreciseWait())
            try
            {
                NetworkStream s = from.GetStream();
                double free = 0;
                byte[] buf = new byte[(int)Math.Max(1500, Math.Min(32768, bytesPerMs * 2))];
                while (true)
                {
                    int n = s.Read(buf, 0, buf.Length);
                    if (n <= 0) break;
                    double now = Clock.Elapsed.TotalMilliseconds;
                    free = Math.Max(free, now) + n / bytesPerMs;
                    lock (way) way.Enqueue(new KeyValuePair<double, byte[]>(free + oneWayMs, buf.Take(n).ToArray()));
                    if (free - now > 1) wait.Wait(free - now);
                }
            }
            catch { }
        }) { IsBackground = true }.Start();
        new Thread(() =>
        {
            using (PreciseWait wait = new PreciseWait())
            try
            {
                NetworkStream s = to.GetStream();
                while (true)
                {
                    KeyValuePair<double, byte[]> next;
                    lock (way) next = way.Count > 0 ? way.Dequeue() : default(KeyValuePair<double, byte[]>);
                    if (next.Value == null) { wait.Wait(0.5); continue; }
                    wait.Wait(next.Key - Clock.Elapsed.TotalMilliseconds);
                    s.Write(next.Value, 0, next.Value.Length);
                }
            }
            catch { }
        }) { IsBackground = true }.Start();
    }

    sealed class Motion : Form
    {
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
        [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr to, int x, int y, int w, int h, IntPtr from, int sx, int sy, int op);
        readonly IntPtr _dc = CreateCompatibleDC(IntPtr.Zero);
        int _n;
        Bitmap _page; // drawn once, then only copied: the window must not be what limits the numbers
        public int Painted;
        public Motion()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            Rectangle screen = Displays.LogicalBounds(0);
            Bounds = new Rectangle(Left, Top, Math.Min(1300, screen.Width - 100), Math.Min(760, screen.Height - 130));
            SetStyle(ControlStyles.Opaque | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint, true);
            _page = new Bitmap(Width, Height + 24 * 40, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (Graphics g = Graphics.FromImage(_page))
            using (Font f = new Font("Segoe UI", 11f))
            {
                g.Clear(Color.WhiteSmoke);
                for (int y = 0; y < _page.Height; y += 24) g.DrawString("Row " + y / 24 % 40 + ": a page of ordinary text that scrolls by, as in a browser or an editor, row after row after row", f, Brushes.Black, 10, y);
            }
            SelectObject(_dc, _page.GetHbitmap());
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override void OnPaint(PaintEventArgs e)
        {
            _n++;
            Painted++;
            IntPtr hdc = e.Graphics.GetHdc();
            BitBlt(hdc, 0, BlockSize, Width, Height - BlockSize, _dc, 0, _n * 8 % (24 * 40), 0x00CC0020);
            e.Graphics.ReleaseHdc(hdc);
            long ms = Clock.ElapsedMilliseconds;
            // Magenta, the bits of the time, magenta: found again wherever Windows puts and however it enlarges this window.
            e.Graphics.FillRectangle(Brushes.Magenta, 0, 0, BlockSize, BlockSize);
            for (int i = 0; i < Blocks; i++) e.Graphics.FillRectangle(((ms >> i) & 1) == 1 ? Brushes.White : Brushes.Black, (i + 1) * BlockSize, 0, BlockSize, BlockSize);
            e.Graphics.FillRectangle(Brushes.Magenta, (Blocks + 1) * BlockSize, 0, BlockSize, BlockSize);
        }
    }

    static int _x, _y, _size; // the marker's place in the picture

    static bool IsMagenta(RemoteScreen s, int x, int y)
    {
        if (x < 0 || y < 0 || x >= s.Width || y >= s.Height) return false;
        Color c = s.PixelAt(x, y);
        return c.R > 190 && c.B > 190 && c.G < 90;
    }

    /// <summary>The time in the picture; -1 when the marker is not in it.</summary>
    static long ReadTime(RemoteScreen s)
    {
        int end = _x + _size * (Blocks + 1) + _size / 2;
        if (_size == 0 || !IsMagenta(s, _x + _size / 2, _y + _size / 2) || !IsMagenta(s, end, _y + _size / 2))
        {
            _size = 0;
            for (int y = 4; y < s.Height && _size == 0; y += 8)
                for (int x = 4; x < s.Width / 2 && _size == 0; x += 8)
                {
                    if (!IsMagenta(s, x, y)) continue;
                    int left = x, right = x, top = y;
                    while (IsMagenta(s, left - 1, y)) left--;
                    while (IsMagenta(s, right + 1, y)) right++;
                    while (IsMagenta(s, x, top - 1)) top--;
                    _x = left; _y = top; _size = right - left + 1;
                }
            if (_size == 0) return -1;
        }
        long ms = 0;
        for (int i = 0; i < Blocks; i++) if (s.PixelAt(_x + _size * (i + 1) + _size / 2, _y + _size / 2).G > 127) ms |= 1L << i;
        return ms;
    }

    [STAThread]
    static void Main(string[] args)
    {
        string exe = args[0];
        int seconds = args.Length > 1 ? int.Parse(args[1]) : 10;
        string dir = Path.Combine(Path.GetTempPath(), "TurboRemoteBench");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "settings.txt"), "publicTunnel=off\r\n");
        Environment.SetEnvironmentVariable("TURBOREMOTE_DATA_DIR", dir);
        TcpListener free = new TcpListener(IPAddress.Loopback, 0);
        free.Start();
        int port = ((IPEndPoint)free.LocalEndpoint).Port;
        free.Stop();
        Process host = Process.Start(new ProcessStartInfo(exe, "--host --port " + port + " --pin 2580") { UseShellExecute = false, WindowStyle = ProcessWindowStyle.Minimized });
        for (int t = 0; t < 100; t++) { try { using (TcpClient c = new TcpClient()) c.Connect(IPAddress.Loopback, port); break; } catch (SocketException) { Thread.Sleep(200); } }
        Console.WriteLine(exe + ", page of text scrolling in a window over most of the screen, quality Auto");
        try
        {
            using (Motion w = new Motion())
            {
                w.Show();
                double[,] links = { { 125000, 0.2 }, { 12500, 10 }, { 2500, 20 }, { 625, 40 } };
                string[] names = { "LAN (1 Gbit/s)", "100 Mbit/s, 20 ms round trip", "20 Mbit/s, 40 ms round trip", "5 Mbit/s, 80 ms round trip" };
                for (int i = 0; i < names.Length; i++)
                {
                    int via = Link(port, links[i, 0], links[i, 1]);
                    FakeViewer v = null;
                    for (int t = 0; t < 60 && v == null; t++) { try { v = Task.Run(() => FakeViewer.Connect("127.0.0.1", via, "2580")).Result; } catch { Application.DoEvents(); Thread.Sleep(250); } }
                    RemoteScreen s = new RemoteScreen();
                    List<double> ages = new List<double>();
                    long from = Clock.ElapsedMilliseconds + 3000, bytes = 0, last = -1;
                    v.OnPicture = p =>
                    {
                        s.Apply(p);
                        double now = Clock.Elapsed.TotalMilliseconds;
                        if (now < from) return;
                        bytes += p.Length;
                        long shown = ReadTime(s);
                        if (shown == last || shown < 0) return;
                        last = shown;
                        ages.Add(now - shown);
                    };
                    Task.Run(() => v.SendSettings(4, true)).Wait();
                    host.Refresh();
                    TimeSpan cpu = host.TotalProcessorTime;
                    Stopwatch run = Stopwatch.StartNew();
                    int painted = w.Painted;
                    long nextPing = 0;
                    using (PreciseWait wait = new PreciseWait())
                        while (run.ElapsedMilliseconds < 3000 + seconds * 1000)
                        {
                            w.Invalidate();
                            Application.DoEvents();
                            if (run.ElapsedMilliseconds > nextPing) { nextPing += 1000; Task ping = Task.Run(() => v.Ping()); }
                            wait.Wait(8);
                        }
                    host.Refresh();
                    double used = (host.TotalProcessorTime - cpu).TotalMilliseconds / run.ElapsedMilliseconds * 100;
                    v.OnPicture = null;
                    v.Dispose();
                    lock (ages)
                    {
                        List<double> a = ages.OrderBy(x => x).ToList();
                        Console.WriteLine("{0,-30} {1,5:F1} pictures/s   age of the picture: median {2,5:F0} ms, p95 {3,5:F0} ms   {4,6:F0} KB/s   Host uses {5,3:F0}% of one core   {6}x{7}, window drawn {8:F0} times/s",
                            names[i], a.Count / (double)seconds, a.Count == 0 ? -1 : a[a.Count / 2], a.Count == 0 ? -1 : a[(int)(a.Count * 0.95)], bytes / 1024.0 / seconds, used, s.Width, s.Height, (w.Painted - painted) / (run.ElapsedMilliseconds / 1000.0));
                    }
                    Thread.Sleep(1500);
                }
            }
        }
        finally { try { host.Kill(); } catch { } }
    }
}
