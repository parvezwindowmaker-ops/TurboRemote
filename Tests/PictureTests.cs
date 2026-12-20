using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TurboCore;

// The way of a picture: captured, divided, encoded, encrypted, paced to the link, decoded and scaled for the window.
class PictureTests
{
    // ------------------------------------------------------------------ packet building blocks

    static byte[] Packet(int w, int h, params KeyValuePair<Rectangle, Color>[] parts)
    {
        ImageCodecInfo jpg = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
        using (MemoryStream ms = new MemoryStream())
        using (BinaryWriter bw = new BinaryWriter(ms))
        {
            bw.Write((ushort)w); bw.Write((ushort)h); bw.Write((ushort)w); bw.Write((ushort)h); bw.Write((byte)0); bw.Write((ushort)parts.Length);
            foreach (KeyValuePair<Rectangle, Color> p in parts)
            {
                using (Bitmap b = new Bitmap(p.Key.Width, p.Key.Height))
                using (Graphics g = Graphics.FromImage(b))
                using (MemoryStream j = new MemoryStream())
                using (EncoderParameters q = new EncoderParameters(1))
                {
                    g.Clear(p.Value);
                    q.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 95L);
                    b.Save(j, jpg, q);
                    bw.Write((ushort)p.Key.X); bw.Write((ushort)p.Key.Y); bw.Write((ushort)p.Key.Width); bw.Write((ushort)p.Key.Height);
                    bw.Write((int)j.Length);
                    bw.Write(j.ToArray());
                }
            }
            bw.Flush();
            return StoredDeflate.Wrap(ms.ToArray(), (int)ms.Length);
        }
    }

    static KeyValuePair<Rectangle, Color> Part(int x, int y, int w, int h, Color c) { return new KeyValuePair<Rectangle, Color>(new Rectangle(x, y, w, h), c); }
    static bool Near(Color a, Color b, int by = 6) { return Math.Abs(a.R - b.R) <= by && Math.Abs(a.G - b.G) <= by && Math.Abs(a.B - b.B) <= by; }

    static void Format()
    {
        Random r = new Random(1);
        bool ok = true;
        foreach (int n in new[] { 0, 1, 65534, 65535, 65536, 131070, 200001 })
        {
            byte[] d = new byte[n];
            r.NextBytes(d);
            byte[] w = StoredDeflate.Wrap(d, n);
            ok &= StoredDeflate.Unwrap(w).SequenceEqual(d);
            ok &= TurboProtocol.DecompressFast(w).SequenceEqual(d); // what older viewers do
        }
        TestKit.Check("pictures are wrapped so that any deflate reader can open them", ok, null);
        byte[] really = TurboProtocol.CompressFast(Encoding.ASCII.GetBytes(new string('a', 5000)));
        bool safe = StoredDeflate.Unwrap(really) == null && StoredDeflate.Unwrap(new byte[0]) == null;
        for (int i = 0; i < 20000 && safe; i++) { byte[] junk = new byte[r.Next(40)]; r.NextBytes(junk); if (junk.Length > 0) junk[0] &= 1; try { StoredDeflate.Unwrap(junk); } catch { safe = false; } }
        TestKit.Check("...and packets that are really compressed, or broken, are told apart", safe, null);

        ok = true;
        for (int round = 0; round < 300 && ok; round++)
        {
            int cols = r.Next(1, 40), rows = r.Next(1, 25), max = r.Next(1, 200);
            double density = r.NextDouble();
            bool[] marked = new bool[cols * rows];
            for (int i = 0; i < marked.Length; i++) marked[i] = r.NextDouble() < density;
            int[] covered = new int[marked.Length];
            foreach (Rectangle t in FrameEncoder.Merge(marked, cols, rows, max))
                for (int y = t.Top; y < t.Bottom; y++) for (int x = t.Left; x < t.Right; x++) covered[y * cols + x]++;
            for (int i = 0; i < marked.Length; i++) ok &= covered[i] == (marked[i] ? 1 : 0);
        }
        TestKit.Check("every changed tile is sent exactly once, nothing else", ok, null);
        bool[] all = Enumerable.Repeat(true, 30 * 17).ToArray();
        TestKit.Check("a whole screen goes out in a few large pieces", FrameEncoder.Merge(all, 30, 17, 128).Count <= 6, FrameEncoder.Merge(all, 30, 17, 128).Count + " pieces");
    }

    static void Viewer()
    {
        using (RemoteScreen s = new RemoteScreen())
        {
            s.Apply(Packet(640, 360, Part(0, 0, 640, 360, Color.SteelBlue)));
            Rectangle changed = s.Apply(Packet(640, 360, Part(64, 64, 64, 64, Color.Orange), Part(512, 256, 64, 64, Color.Green)));
            TestKit.Check("only the changed parts of the picture change", Near(s.PixelAt(70, 70), Color.Orange) && Near(s.PixelAt(520, 300), Color.Green) && Near(s.PixelAt(300, 200), Color.SteelBlue) && changed == new Rectangle(64, 64, 512, 256), changed.ToString());

            // Scaled for the window: the same result whether a change is scaled alone or everything at once.
            foreach (Size window in new[] { new Size(417, 233), new Size(1000, 700), new Size(640, 360), new Size(90, 50) })
            {
                using (RemoteScreen step = new RemoteScreen())
                using (RemoteScreen once = new RemoteScreen())
                {
                    step.SetView(window.Width, window.Height);
                    step.Apply(Packet(640, 360, Part(0, 0, 640, 360, Color.SteelBlue)));
                    byte[] change = Packet(640, 360, Part(64, 64, 64, 64, Color.Orange), Part(512, 256, 64, 64, Color.Green), Part(0, 320, 128, 40, Color.White));
                    step.Apply(change);
                    once.Apply(Packet(640, 360, Part(0, 0, 640, 360, Color.SteelBlue)));
                    once.Apply(change);
                    once.SetView(window.Width, window.Height);
                    int wrong = 0;
                    for (int y = 0; y < window.Height; y++) for (int x = 0; x < window.Width; x++) if (step.ViewPixelAt(x, y) != once.ViewPixelAt(x, y)) wrong++;
                    TestKit.Check("in a " + window.Width + "x" + window.Height + " window, parts and whole look the same", wrong == 0 && Near(once.ViewPixelAt(96 * window.Width / 640, 96 * window.Height / 360), Color.Orange), wrong + " pixels differ");
                }
            }
        }

        // Pictures arrive on threads that come and go; the window must be able to show them long after.
        using (RemoteScreen s = new RemoteScreen())
        using (Bitmap window = new Bitmap(300, 200, PixelFormat.Format32bppRgb))
        {
            s.SetView(300, 200);
            Thread maker = new Thread(() => s.Apply(Packet(640, 360, Part(0, 0, 640, 360, Color.SeaGreen))));
            maker.Start();
            maker.Join();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Thread.Sleep(300);
            using (Graphics g = Graphics.FromImage(window)) { g.Clear(Color.Black); s.Paint(g, new Rectangle(0, 0, 300, 200)); }
            TestKit.Check("a picture can be shown after the thread that received it has ended", Near(window.GetPixel(150, 100), Color.SeaGreen), window.GetPixel(150, 100).ToString());
        }

        // Whatever a broken or hostile Host sends must end in an ordinary error.
        Random r = new Random(2);
        byte[] good = Packet(640, 360, Part(0, 0, 640, 360, Color.Red), Part(64, 64, 64, 64, Color.Blue));
        int refused = 0, taken = 0;
        string bad = null;
        using (RemoteScreen s = new RemoteScreen())
        {
            for (int i = 0; i < 4000 && bad == null; i++)
            {
                byte[] p = (byte[])good.Clone();
                for (int k = r.Next(1, 6); k > 0; k--) p[r.Next(Math.Min(p.Length, 60))] = (byte)r.Next(256);
                if (i % 3 == 0) Array.Resize(ref p, r.Next(p.Length));
                if (p.Length > 12) { p[10] &= 0x0F; p[12] &= 0x0F; } // keep the claimed size under a few MB so the test is quick
                if (i == 100) { for (int k = 9; k < 13; k++) p[k] = 0xFF; } // 65535 x 65535
                try { s.Apply(p); taken++; }
                catch (InvalidDataException) { refused++; }
                catch (ArgumentException) { refused++; }
                catch (EndOfStreamException) { refused++; }
                catch (AggregateException) { refused++; }
                catch (Exception ex) { bad = ex.ToString(); }
            }
        }
        TestKit.Check("4000 damaged picture packets do no harm", bad == null, bad ?? refused + " refused, " + taken + " shown");
    }

    static void Screen()
    {
        StreamConfig cfg = new StreamConfig();
        cfg.ApplyPreset(BandwidthProfile.Turbo_Broadband);
        using (FrameEncoder enc = new FrameEncoder())
        using (RemoteScreen s = new RemoteScreen())
        {
            s.Apply(enc.Next(cfg, 0, null));
            // Against what GDI sees, at points all over the screen. A clock or video may change meanwhile.
            int far = 0, points = 0;
            using (Bitmap real = new Bitmap(enc.NativeWidth, enc.NativeHeight, PixelFormat.Format32bppRgb))
            {
                Rectangle b = Displays.PhysicalBounds(0);
                using (Graphics g = Graphics.FromImage(real)) g.CopyFromScreen(b.Location, Point.Empty, b.Size);
                for (int y = 5; y < real.Height; y += 23) for (int x = 5; x < real.Width; x += 29) { points++; if (!Near(real.GetPixel(x, y), s.PixelAt(x, y), 40)) far++; }
            }
            TestKit.Check("the monitor's size is known exactly, whatever the display scaling", Displays.PhysicalBounds(0).Size == new Size(enc.NativeWidth, enc.NativeHeight), Displays.PhysicalBounds(0) + ", logical " + Displays.LogicalBounds(0).Size);
            TestKit.Check("the viewer's picture is the real screen", far * 20 < points, far + " of " + points + " points differ, capture through the " + (enc.UsesGraphicsCard ? "graphics card" : "GDI way"));

            foreach (BandwidthProfile p in new[] { BandwidthProfile.UltraLow_2G, BandwidthProfile.Low_3G, BandwidthProfile.Balanced_4G })
            {
                cfg.ApplyPreset(p);
                byte[] packet = enc.Next(cfg, 0, null);
                s.Apply(packet);
                bool size = Math.Abs(s.Width - enc.NativeWidth * cfg.Scale) < 9;
                Color c = s.PixelAt(s.Width / 2, s.Height / 2);
                TestKit.Check("quality " + p + ": a whole picture in its own size" + (cfg.Grayscale ? ", gray" : ""), size && enc.TilesSent > 100 && (!cfg.Grayscale || (Math.Abs(c.R - c.G) < 4 && Math.Abs(c.G - c.B) < 4)), s.Width + "x" + s.Height + ", " + packet.Length / 1024 + " KB");
            }

            // A link that carries little at a time: first everything at once in low quality, then sharp.
            cfg.ApplyPreset(BandwidthProfile.Turbo_Broadband);
            enc.Next(cfg, 0, null);
            enc.ForceFullKeyFrame();
            byte[] first = enc.Next(cfg, 0, 20000);
            int q = enc.LastQuality;
            bool wanted = enc.WantsToRefine;
            Stopwatch sw = Stopwatch.StartNew();
            int steps = 0, largest = 0;
            // Something on this screen may never rest (a clock, an animated icon): those few tiles do not count.
            while (enc.TilesToRefine > 25 && sw.ElapsedMilliseconds < 8000)
            {
                byte[] more = enc.Next(cfg, 30, 20000);
                if (more != null) { steps++; largest = Math.Max(largest, more.Length); s.Apply(more); }
            }
            TestKit.Check("with a small budget the whole screen comes first, in lower quality", q < 60 && wanted && first != null, "quality " + q + ", " + first.Length / 1024 + " KB");
            TestKit.Check("...and is then sharpened piece by piece", enc.TilesToRefine <= 25 && steps > 1, steps + " steps in " + sw.ElapsedMilliseconds + " ms, largest " + largest / 1024 + " KB");
            Thread.Sleep(100);
            while (enc.Next(cfg, 30, 20000) != null && sw.ElapsedMilliseconds < 12000) { }
        }

        // Two viewers watch the same monitor, then one leaves.
        using (FrameEncoder b = new FrameEncoder())
        {
            FrameEncoder a = new FrameEncoder();
            byte[] pa = a.Next(cfg, 0, null), pb = b.Next(cfg, 0, null);
            bool both = pa != null && pb != null && a.TilesSent == b.TilesSent;
            a.Dispose();
            b.ForceFullKeyFrame();
            TestKit.Check("two viewers of one monitor both get the whole picture, and one may leave", both && b.Next(cfg, 0, null) != null, null);
        }
    }

    // ------------------------------------------------------------------ pacing, in simulated time

    /// <summary>Runs the Host's sending rule over a link; returns the time from sending to drawing of each picture.</summary>
    static List<double> Simulate(double bytesPerMs, double roundTripMs, double seconds, Func<double, double> speedAt, out double carried, out double perSecond)
    {
        FramePacer pacer = new FramePacer();
        Queue<KeyValuePair<double, double>> pings = new Queue<KeyValuePair<double, double>>();
        Queue<KeyValuePair<double, double>> arriving = new Queue<KeyValuePair<double, double>>(); // ack time, sent time
        List<double> delays = new List<double>();
        double free = 0, total = 0, possible = 0;
        uint acked = 0;
        int pictures = 0;
        double lastSent = -100;
        for (double now = 0; now < seconds * 1000; now += 1)
        {
            double speed = speedAt == null ? bytesPerMs : speedAt(now);
            possible += speed;
            while (arriving.Count > 0 && arriving.Peek().Key <= now)
            {
                KeyValuePair<double, double> a = arriving.Dequeue();
                pacer.OnAck(++acked, now);
                delays.Add(a.Key - roundTripMs / 2 - a.Value);
            }
            if (now % 2000 == 0) pings.Enqueue(new KeyValuePair<double, double>(Math.Max(free, now) + roundTripMs, now));
            while (pings.Count > 0 && pings.Peek().Key <= now) { KeyValuePair<double, double> p = pings.Dequeue(); pacer.OnRoundTrip(p.Key - p.Value, now); }
            if (now - lastSent < 16 || !pacer.MaySend(now)) continue;
            // The screen changes all the time; a picture takes what the budget allows, up to 250 KB.
            int size = (int)Math.Min(250000, Math.Max(12000, pacer.PictureBudget(now > 300)));
            pacer.OnSent(size, now);
            lastSent = now;
            free = Math.Max(free, now) + size / speed;
            total += size;
            pictures++;
            arriving.Enqueue(new KeyValuePair<double, double>(free + roundTripMs, now));
        }
        carried = total / possible;
        perSecond = pictures / seconds;
        return delays;
    }

    static double Percentile(List<double> l, double p) { List<double> s = l.OrderBy(x => x).ToList(); return s[(int)((s.Count - 1) * p)]; }

    static void Pacing()
    {
        double carried, fps;
        double[,] links = { { 125000, 1 }, { 6000, 8 }, { 2500, 40 }, { 625, 80 }, { 250, 150 } }; // LAN, 50, 20, 5 and 2 Mbit/s
        string[] names = { "LAN", "50 Mbit/s, 8 ms", "20 Mbit/s, 40 ms", "5 Mbit/s, 80 ms", "2 Mbit/s, 150 ms" };
        for (int i = 0; i < names.Length; i++)
        {
            List<double> d = Simulate(links[i, 0], links[i, 1], 20, null, out carried, out fps);
            double limit = links[i, 1] / 2 + 110;
            TestKit.Check(names[i] + ": a picture is seen within " + limit.ToString("F0") + " ms although the screen never rests", Percentile(d, 0.95) < limit && fps > 18,
                string.Format("median {0:F0} ms, p95 {1:F0} ms, {2:F0} pictures/s, {3:P0} of the link used", Percentile(d, 0.5), Percentile(d, 0.95), fps, Math.Min(1, carried)));
        }
        // The link gets ten times slower after 10 s (Wi-Fi to the garden), then recovers.
        List<double> all = Simulate(0, 40, 30, t => t < 10000 || t > 20000 ? 3000 : 300, out carried, out fps);
        TestKit.Check("a link that suddenly gets ten times slower: no picture is older than 2 s, and it catches up", all.Max() < 2000 && Percentile(all.Skip(all.Count - 100).ToList(), 0.9) < 200,
            string.Format("worst {0:F0} ms, at the end p90 {1:F0} ms, {2:F0} pictures/s", all.Max(), Percentile(all.Skip(all.Count - 100).ToList(), 0.9), fps));
    }

    static void RealHost()
    {
        int port = TestKit.FreePort();
        Process host = TestKit.StartApp("--host --port " + port + " --pin 2580");
        try
        {
            FakeViewer v = null;
            TestKit.WaitUntil(() => { try { v = FakeViewer.Connect("127.0.0.1", port, "2580"); return true; } catch { return false; } }, 20000, 300);
            RemoteScreen s = new RemoteScreen();
            v.OnPicture = p => s.Apply(p);
            v.SendSettings(4, true);
            TestKit.Check("the Host program sends the screen to a viewer of this version", TestKit.WaitUntil(() => s.HasPicture, 5000, 20), s.Width + "x" + s.Height);
            v.Send(PacketType.ForceFullFrame, new byte[0]);
            int before = v.Pictures;
            TestKit.Check("'Refresh' sends it again", TestKit.WaitUntil(() => v.Pictures > before, 3000, 20), null);
            v.Dispose();

            FakeViewer old = FakeViewer.Connect("127.0.0.1", port, "2580");
            old.SendSettings(4, false); // an older viewer: never acknowledges
            for (int i = 0; i < 6; i++) { old.Send(PacketType.ForceFullFrame, new byte[0]); Thread.Sleep(250); }
            TestKit.Check("an older viewer, which does not acknowledge, keeps getting pictures", old.Pictures >= 5, old.Pictures + " pictures");
            old.Dispose();

            FakeViewer stuck = FakeViewer.Connect("127.0.0.1", port, "2580");
            stuck.SendSettings(4, true);
            TestKit.WaitUntil(() => stuck.Pictures > 0, 5000, 20);
            Thread.Sleep(1500);
            stuck.GoSilent(); // stops acknowledging in mid-session
            int seen = stuck.Pictures;
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 3000) Thread.Sleep(100);
            TestKit.Check("a viewer that stops answering is not flooded", stuck.Pictures - seen <= 6, stuck.Pictures - seen + " more pictures in 3 s");
            stuck.Dispose();
            s.Dispose();
        }
        finally
        {
            TestKit.Kill(host);
        }
    }

    // ------------------------------------------------------------------ encryption

    /// <summary>The packet format as TurboRemote has always had it, written with .NET's own classes only.</summary>
    sealed class Reference
    {
        readonly byte[] _enc = new byte[32], _mac = new byte[32];
        public Reference(string pin, byte[] salt, byte[] challenge)
        {
            using (Rfc2898DeriveBytes k = new Rfc2898DeriveBytes(pin.Trim(), salt.Concat(challenge).ToArray(), 15000, HashAlgorithmName.SHA256)) { _enc = k.GetBytes(32); _mac = k.GetBytes(32); }
        }
        byte[] Sign(byte type, byte[] seqAndIv, byte[] cipher) { using (HMACSHA256 h = new HMACSHA256(_mac)) return h.ComputeHash(new[] { type }.Concat(seqAndIv).Concat(cipher).ToArray()); }
        public byte[] Seal(byte type, long seq, byte[] plain)
        {
            using (Aes a = Aes.Create())
            {
                a.Key = _enc; a.GenerateIV();
                byte[] cipher = a.CreateEncryptor().TransformFinalBlock(plain, 0, plain.Length), head = BitConverter.GetBytes(seq).Concat(a.IV).ToArray();
                return head.Concat(Sign(type, head, cipher)).Concat(cipher).ToArray();
            }
        }
        public byte[] Open(byte type, byte[] packet)
        {
            byte[] head = packet.Take(24).ToArray(), cipher = packet.Skip(56).ToArray();
            if (!Sign(type, head, cipher).SequenceEqual(packet.Skip(24).Take(32))) return null;
            using (Aes a = Aes.Create()) { a.Key = _enc; a.IV = head.Skip(8).ToArray(); return a.CreateDecryptor().TransformFinalBlock(cipher, 0, cipher.Length); }
        }
    }

    static void Crypto()
    {
        Random r = new Random(5);
        byte[] salt = new byte[16], challenge = new byte[16];
        r.NextBytes(salt);
        r.NextBytes(challenge);
        Reference reference = new Reference("K9X4-M7P2", salt, challenge);
        bool ours = true, theirs = true;
        using (SecurityContext sec = new SecurityContext(" K9X4-M7P2 ", salt, challenge))
        {
            long seq = 0;
            foreach (int n in Enumerable.Range(0, 70).Concat(new[] { 1000, 65536, 300001 }))
            {
                byte[] d = new byte[n];
                r.NextBytes(d);
                ours &= (reference.Open(3, sec.EncryptAndAuthenticate(PacketType.ScreenFrame, d)) ?? new byte[1]).SequenceEqual(d);
                theirs &= sec.VerifyAndDecrypt(PacketType.ScreenFrame, reference.Seal(3, ++seq, d)).SequenceEqual(d);
            }
            TestKit.Check("packets are byte for byte what older versions expect and send", ours && theirs, "ours readable: " + ours + ", theirs readable: " + theirs);

            Func<PacketType, byte[], bool> refused = (t, p) => { try { sec.VerifyAndDecrypt(t, p); return false; } catch (CryptographicException) { return true; } };
            byte[] good = reference.Seal(3, 1000, new byte[100]);
            bool tamper = true;
            for (int i = 0; i < good.Length; i++) { byte[] p = (byte[])good.Clone(); p[i] ^= 1; tamper &= refused(PacketType.ScreenFrame, p); }
            TestKit.Check("a packet with any single bit changed is refused", tamper, null);
            TestKit.Check("...and one passed off as another type, cut short or empty", refused(PacketType.KeyInput, good) && refused(PacketType.ScreenFrame, good.Take(60).ToArray()) && refused(PacketType.ScreenFrame, new byte[0]) && refused(PacketType.ScreenFrame, null), null);
            bool first = !refused(PacketType.ScreenFrame, (byte[])good.Clone());
            TestKit.Check("a repeated packet is refused", first && refused(PacketType.ScreenFrame, good) && refused(PacketType.ScreenFrame, reference.Seal(3, 999, new byte[5])), null);
        }

        // A session that ends while packets are in the works.
        int strange = 0;
        for (int round = 0; round < 40; round++)
        {
            SecurityContext c = new SecurityContext("x", salt, challenge);
            Task[] busy = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
            {
                try { while (true) c.EncryptAndAuthenticate(PacketType.ScreenFrame, new byte[50000]); }
                catch (ObjectDisposedException) { }
                catch (CryptographicException) { }
                catch { Interlocked.Increment(ref strange); }
            })).ToArray();
            Thread.Sleep(5);
            c.Dispose();
            if (!Task.WaitAll(busy, 5000)) strange++;
        }
        TestKit.Check("closing a session in the middle of a packet is harmless", strange == 0, strange + " unexpected");

        string key = TurboProtocol.GenerateStrongAccessKey();
        TestKit.Check("new access keys have 12 characters in groups of four", System.Text.RegularExpressions.Regex.IsMatch(key, "^[A-Z2-9]{4}-[A-Z2-9]{4}-[A-Z2-9]{4}$") && AccessKeyStore.WhyTooWeakForInternet(key) == null, key.Length + " characters");
        TestKit.Check("...and the shorter ones already in use still count as strong enough", AccessKeyStore.WhyTooWeakForInternet("K9X4-M7P2") == null, null);
    }

    static int Main(string[] args)
    {
        TestKit.Init(args);
        Format();
        Viewer();
        Screen();
        Pacing();
        Crypto();
        RealHost();
        return TestKit.Summary();
    }
}
