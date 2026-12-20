using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Threading;
using System.Windows.Forms;
using TurboCore;

// Times each step of the screen pipeline on this PC. Not part of run-tests.ps1 (numbers, not pass/fail):
//   powershell -ExecutionPolicy Bypass -File Tests\bench\run-bench.ps1 -Only PipelineBench
// The screen is captured into memory only; nothing is saved or sent.
class PipelineBench
{
    static void Time(string name, int rounds, Action work)
    {
        work(); // warm up (JIT, buffers)
        List<double> ms = new List<double>();
        for (int i = 0; i < rounds; i++)
        {
            Stopwatch sw = Stopwatch.StartNew();
            work();
            ms.Add(sw.Elapsed.TotalMilliseconds);
        }
        ms.Sort();
        Console.WriteLine("{0,-62} median {1,7:F2} ms   p90 {2,7:F2} ms", name, ms[ms.Count / 2], ms[(int)(ms.Count * 0.9)]);
    }

    [STAThread]
    static void Main()
    {
        Rectangle phys = Displays.PhysicalBounds(0);
        Console.WriteLine("Cores: " + Environment.ProcessorCount + ", screen: " + phys.Width + "x" + phys.Height);
        StreamConfig cfg = new StreamConfig();
        cfg.ApplyPreset(BandwidthProfile.Turbo_Broadband);

        using (FrameEncoder enc = new FrameEncoder())
        using (RemoteScreen screen = new RemoteScreen())
        {
            byte[] full = null;
            Time("Host: whole screen, capture to packet, quality " + cfg.JpegQuality, 25, () => { enc.ForceFullKeyFrame(); full = enc.Next(cfg, 0, null); });
            Console.WriteLine("   capture through the " + (enc.UsesGraphicsCard ? "graphics card" : "slow GDI way") + ", packet " + full.Length / 1024 + " KB");
            Time("Viewer: decodes that picture", 25, () => screen.Apply(full));
            screen.SetView(1230, 660);
            Time("Viewer: decodes it and scales it to a 1230x660 window", 25, () => screen.Apply(full));
            using (Form f = new Form { ClientSize = new Size(1230, 660), FormBorderStyle = FormBorderStyle.None, ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(0, 0) })
            {
                f.Show();
                using (Graphics g = f.CreateGraphics())
                {
                    Time("Viewer: shows it in the window (on the window's thread)", 25, () => screen.Paint(g, new Rectangle(0, 0, 1230, 660)));
                    Time("Viewer: shows a small change (on the window's thread)", 25, () => screen.Paint(g, new Rectangle(300, 300, 60, 30)));
                }
            }

            // A resting screen: how much processor time does watching it take?
            Process me = Process.GetCurrentProcess();
            TimeSpan cpu = me.TotalProcessorTime;
            Stopwatch sw = Stopwatch.StartNew();
            int sent = 0;
            while (sw.ElapsedMilliseconds < 3000) if (enc.Next(cfg, 50, null) != null) sent++;
            me.Refresh();
            Console.WriteLine("Host: watching this screen for 3 s used {0:F1}% of one core ({1} pictures with changes)", (me.TotalProcessorTime - cpu).TotalMilliseconds / sw.ElapsedMilliseconds * 100, sent);

            // A window of 900x600 whose whole content changes all the time: pictures per second, start to end.
            using (Form f = new Form { Size = new Size(900, 600), StartPosition = FormStartPosition.Manual, Location = new Point(40, 40), FormBorderStyle = FormBorderStyle.None, ShowInTaskbar = false, TopMost = true })
            {
                typeof(Form).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).SetValue(f, true, null);
                int n = 0;
                f.Paint += (s, e) =>
                {
                    n++;
                    e.Graphics.Clear(Color.FromArgb(n * 3 % 256, 90, 140));
                    using (Font font = new Font("Segoe UI", 11f)) for (int y = 0; y < 600; y += 22) e.Graphics.DrawString("Line " + (n + y) + " the quick brown fox jumps over the lazy dog, again and again", font, Brushes.White, 10, y);
                };
                {
                    bool stop = false;
                    int pictures = 0, bytes = 0;
                    double encodeMs = 0, drawMs = 0;
                    Thread host = new Thread(() =>
                    {
                        while (!stop)
                        {
                            Stopwatch one = Stopwatch.StartNew();
                            byte[] p = enc.Next(cfg, 50, null);
                            double a = one.Elapsed.TotalMilliseconds;
                            if (p == null) continue;
                            screen.Apply(p);
                            drawMs += one.Elapsed.TotalMilliseconds - a;
                            encodeMs += a;
                            bytes += p.Length;
                            pictures++;
                        }
                    });
                    f.Show();
                    Application.DoEvents();
                    host.Start();
                    sw.Restart();
                    while (sw.ElapsedMilliseconds < 4000) { f.Invalidate(); Application.DoEvents(); Thread.Sleep(1); }
                    stop = true;
                    host.Join();
                    Console.WriteLine("900x600 window in motion: {0:F0} pictures/s captured, encoded and drawn one after the other ({1} KB each; waiting+encoding {2:F1} ms, drawing {3:F1} ms)",
                        pictures / 4.0, bytes / Math.Max(1, pictures) / 1024, encodeMs / Math.Max(1, pictures), drawMs / Math.Max(1, pictures));
                }
            }
        }

        byte[] payload = new byte[400 * 1024];
        new Random(5).NextBytes(payload);
        using (SecurityContext s = new SecurityContext("bench", new byte[16], new byte[16]))
        using (SecurityContext v = new SecurityContext("bench", new byte[16], new byte[16]))
        {
            Time("Encrypt and sign 400 KB", 40, () => s.EncryptAndAuthenticate(PacketType.ScreenFrame, payload));
            Time("Encrypt, check and decrypt 400 KB", 40, () => v.VerifyAndDecrypt(PacketType.ScreenFrame, s.EncryptAndAuthenticate(PacketType.ScreenFrame, payload)));
        }
        Time("Sign-in key derivation", 5, () => new SecurityContext("bench", new byte[16], Guid.NewGuid().ToByteArray()).Dispose());
        using (PreciseWait precise = new PreciseWait())
        {
            Stopwatch w = Stopwatch.StartNew();
            for (int i = 0; i < 50; i++) precise.Wait(2);
            Console.WriteLine("A 2 ms wait takes {0:F1} ms during a session", w.Elapsed.TotalMilliseconds / 50);
        }
    }
}
