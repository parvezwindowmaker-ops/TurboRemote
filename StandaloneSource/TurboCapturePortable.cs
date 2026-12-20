using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace TurboCore
{
    /// <summary>The monitors of this PC.</summary>
    public static class Displays
    {
        [DllImport("gdi32.dll")] private static extern int GetDeviceCaps(IntPtr hdc, int index);
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hdc);
        private const int DESKTOPHORZRES = 118, DESKTOPVERTRES = 117;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DEVMODE
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
            public short SpecVersion, DriverVersion, Size, DriverExtra;
            public int Fields, X, Y, Orientation, FixedOutput;
            public short Color, Duplex, YResolution, TTOption, Collate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string FormName;
            public short LogPixels;
            public int BitsPerPixel, Width, Height, Flags, Frequency;
            public int IcmMethod, IcmIntent, MediaType, DitherType, Reserved1, Reserved2, PanningWidth, PanningHeight;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool EnumDisplaySettings(string device, int mode, ref DEVMODE settings);

        /// <summary>The monitor with this number, or the nearest one that exists; null without any.</summary>
        public static Screen At(int index)
        {
            Screen[] all = Screen.AllScreens;
            return all.Length == 0 ? null : all[Existing(index)];
        }

        /// <summary>The number itself, or the nearest monitor that exists (one may have been unplugged).</summary>
        public static int Existing(int index) { return Math.Max(0, Math.Min(Screen.AllScreens.Length - 1, index)); }

        /// <summary>
        /// Monitor bounds in the coordinates Windows shows this program - the space SetCursorPos works in. They can
        /// differ from the pixels on a monitor whose scaling is not that of the primary one.
        /// </summary>
        public static Rectangle LogicalBounds(int index)
        {
            Screen s = At(index);
            return s == null ? new Rectangle(0, 0, 1920, 1080) : s.Bounds;
        }

        /// <summary>Monitor bounds in physical pixels - the space BitBlt works in.</summary>
        public static Rectangle PhysicalBounds(int index)
        {
            // The graphics mode itself, which Windows does not adjust for programs that ignore scaling. Guessing from the
            // primary monitor's scaling (below) was wrong for a second monitor with another one.
            Screen screen = At(index);
            DEVMODE mode = new DEVMODE { Size = (short)Marshal.SizeOf(typeof(DEVMODE)) };
            if (screen != null && EnumDisplaySettings(screen.DeviceName, -1, ref mode) && mode.Width > 0 && mode.Height > 0)
                return new Rectangle(mode.X, mode.Y, mode.Width, mode.Height);

            Rectangle logical = LogicalBounds(index);
            IntPtr hdc = GetDC(IntPtr.Zero);
            if (hdc == IntPtr.Zero) return logical;
            try
            {
                // These describe the PRIMARY monitor, so compare them with the primary screen.
                Rectangle primary = Screen.PrimaryScreen.Bounds;
                float sx = GetDeviceCaps(hdc, DESKTOPHORZRES) / (float)primary.Width, sy = GetDeviceCaps(hdc, DESKTOPVERTRES) / (float)primary.Height;
                if (sx <= 1.01f && sy <= 1.01f) return logical;
                return new Rectangle((int)Math.Round(logical.X * sx), (int)Math.Round(logical.Y * sy), (int)Math.Round(logical.Width * sx), (int)Math.Round(logical.Height * sy));
            }
            finally { ReleaseDC(IntPtr.Zero, hdc); }
        }
    }

    internal static class MemoryDc
    {
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hdc);

        /// <summary>
        /// A drawing context that outlives the thread that makes it. One made "compatible with nothing" belongs to its
        /// thread and is gone with it, and ours are made on pool and session threads.
        /// </summary>
        public static IntPtr Create()
        {
            IntPtr screen = GetDC(IntPtr.Zero);
            try { return CreateCompatibleDC(screen); }
            finally { if (screen != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screen); }
        }
    }

    /// <summary>
    /// Desktop Duplication (Windows 8 and later): the graphics card hands over each new picture of a monitor together
    /// with the list of areas that changed. Takes 1-3 ms where copying the screen through GDI takes 30 and more, and
    /// waits without any work while nothing changes.
    /// </summary>
    internal sealed unsafe class DesktopDuplication : IDisposable
    {
        public enum Outcome { Nothing, Changed, Lost }

        private const int WaitTimeout = unchecked((int)0x887A0027);
        private const int MapRead = 1, UsageStaging = 3, CpuRead = 0x20000, FormatBgra = 87;

        [DllImport("dxgi.dll")] private static extern int CreateDXGIFactory1(ref Guid iid, out IntPtr factory);
        [DllImport("d3d11.dll")]
        private static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, uint flags, IntPtr levels, uint levelCount, uint sdk, out IntPtr device, IntPtr level, out IntPtr context);

        // Functions of COM objects by their place in the table; only the ones needed are declared.
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int QueryInterfaceFn(IntPtr self, ref Guid iid, out IntPtr result);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint ReleaseFn(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int EnumFn(IntPtr self, uint index, out IntPtr result);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetDescFn(IntPtr self, byte* desc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void GetDescVoidFn(IntPtr self, byte* desc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int DuplicateFn(IntPtr self, IntPtr device, out IntPtr result);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int AcquireFn(IntPtr self, uint timeoutMs, byte* info, out IntPtr resource);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetRectsFn(IntPtr self, uint size, byte* rects, out uint required);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int PlainFn(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateTextureFn(IntPtr self, uint* desc, IntPtr data, out IntPtr texture);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int MapFn(IntPtr self, IntPtr resource, uint sub, int kind, uint flags, byte* mapped);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void UnmapFn(IntPtr self, IntPtr resource, uint sub);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void CopyRegionFn(IntPtr self, IntPtr target, uint sub, uint x, uint y, uint z, IntPtr source, uint sourceSub, uint* box);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void CopyAllFn(IntPtr self, IntPtr target, IntPtr source);

        private static Guid IidFactory1 = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
        private static Guid IidOutput1 = new Guid("00cddea8-939b-4b83-a340-a685226666cc");
        private static Guid IidTexture2D = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

        private IntPtr _device, _context, _duplication, _staging;
        private AcquireFn _acquire;
        private PlainFn _releaseFrame;
        private GetRectsFn _dirtyRects, _moveRects;
        private MapFn _map;
        private UnmapFn _unmap;
        private CopyRegionFn _copyRegion;
        private CopyAllFn _copyAll;
        private bool _first = true;
        private byte[] _rects = new byte[4096];

        public int Width { get; private set; }
        public int Height { get; private set; }
        /// <summary>False until the first picture came: on a resting screen that takes until something changes.</summary>
        public bool HasPicture { get { return !_first; } }

        private static T Fn<T>(IntPtr obj, int slot) where T : class
        {
            IntPtr table = Marshal.ReadIntPtr(obj);
            return (T)(object)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(table, slot * IntPtr.Size), typeof(T));
        }

        private static void Free(ref IntPtr obj)
        {
            if (obj == IntPtr.Zero) return;
            Fn<ReleaseFn>(obj, 2)(obj);
            obj = IntPtr.Zero;
        }

        /// <summary>Null when this monitor cannot be duplicated (remote session, rotated, no driver, too many programs).</summary>
        public static DesktopDuplication Open(string deviceName)
        {
            IntPtr factory = IntPtr.Zero;
            try
            {
                if (CreateDXGIFactory1(ref IidFactory1, out factory) != 0) return null;
                EnumFn adapters = Fn<EnumFn>(factory, 12);
                for (uint a = 0; a < 16; a++)
                {
                    IntPtr adapter;
                    if (adapters(factory, a, out adapter) != 0) break;
                    try
                    {
                        EnumFn outputs = Fn<EnumFn>(adapter, 7);
                        for (uint o = 0; o < 16; o++)
                        {
                            IntPtr output;
                            if (outputs(adapter, o, out output) != 0) break;
                            try
                            {
                                byte* desc = stackalloc byte[128];
                                if (Fn<GetDescFn>(output, 7)(output, desc) != 0) continue;
                                if (!new string((char*)desc).Equals(deviceName, StringComparison.OrdinalIgnoreCase)) continue;
                                int rotation = *(int*)(desc + 84);
                                if (rotation > 1) return null; // turned pictures would need turning back: GDI does it
                                DesktopDuplication d = new DesktopDuplication();
                                if (d.Start(adapter, output)) return d;
                                d.Dispose();
                                return null;
                            }
                            finally { Free(ref output); }
                        }
                    }
                    finally { Free(ref adapter); }
                }
                return null;
            }
            catch (DllNotFoundException) { return null; }
            catch (EntryPointNotFoundException) { return null; }
            finally { Free(ref factory); }
        }

        private bool Start(IntPtr adapter, IntPtr output)
        {
            if (D3D11CreateDevice(adapter, 0, IntPtr.Zero, 0x20 /* BGRA */, IntPtr.Zero, 0, 7, out _device, IntPtr.Zero, out _context) != 0) return false;
            IntPtr output1;
            if (Fn<QueryInterfaceFn>(output, 0)(output, ref IidOutput1, out output1) != 0) return false;
            try { if (Fn<DuplicateFn>(output1, 22)(output1, _device, out _duplication) != 0) return false; }
            finally { Free(ref output1); }

            byte* desc = stackalloc byte[64];
            Fn<GetDescVoidFn>(_duplication, 7)(_duplication, desc);
            Width = *(int*)desc;
            Height = *(int*)(desc + 4);
            if (Width < 1 || Height < 1 || Width > 16384 || Height > 16384) return false;

            uint* t = stackalloc uint[11];
            t[0] = (uint)Width; t[1] = (uint)Height; t[2] = 1; t[3] = 1; t[4] = FormatBgra; t[5] = 1; t[6] = 0;
            t[7] = UsageStaging; t[8] = 0; t[9] = CpuRead; t[10] = 0;
            if (Fn<CreateTextureFn>(_device, 5)(_device, t, IntPtr.Zero, out _staging) != 0) return false;

            _acquire = Fn<AcquireFn>(_duplication, 8);
            _dirtyRects = Fn<GetRectsFn>(_duplication, 9);
            _moveRects = Fn<GetRectsFn>(_duplication, 10);
            _releaseFrame = Fn<PlainFn>(_duplication, 14);
            _map = Fn<MapFn>(_context, 14);
            _unmap = Fn<UnmapFn>(_context, 15);
            _copyRegion = Fn<CopyRegionFn>(_context, 46);
            _copyAll = Fn<CopyAllFn>(_context, 47);
            return true;
        }

        /// <summary>
        /// Waits up to <paramref name="timeoutMs"/> for a new picture and passes the areas that may have changed, with
        /// their pixels, to <paramref name="update"/>.
        /// </summary>
        public Outcome Grab(int timeoutMs, Action<IntPtr, int, List<Rectangle>> update)
        {
            byte* info = stackalloc byte[64];
            IntPtr resource;
            int hr = _acquire(_duplication, (uint)Math.Max(0, timeoutMs), info, out resource);
            if (hr == WaitTimeout) return Outcome.Nothing;
            if (hr != 0) return Outcome.Lost;

            IntPtr texture = IntPtr.Zero;
            try
            {
                long presented = *(long*)info;
                // Only the pointer moved. Right after opening it can also mean that there is no picture yet: the
                // texture is black then.
                if (presented == 0) return Outcome.Nothing;
                List<Rectangle> areas = _first ? null : ReadAreas(*(uint*)(info + 40));
                if (areas != null && areas.Count == 0) return Outcome.Nothing;

                if (Fn<QueryInterfaceFn>(resource, 0)(resource, ref IidTexture2D, out texture) != 0) return Outcome.Lost;
                Rectangle all = new Rectangle(0, 0, Width, Height);
                long touched = areas == null ? long.MaxValue : areas.Sum(r => (long)r.Width * r.Height);
                if (touched > (long)Width * Height / 2 || areas.Count > 64)
                {
                    _copyAll(_context, _staging, texture);
                    if (areas == null || areas.Count > 64) areas = new List<Rectangle> { all };
                }
                else
                {
                    uint* box = stackalloc uint[6];
                    foreach (Rectangle r in areas)
                    {
                        box[0] = (uint)r.Left; box[1] = (uint)r.Top; box[2] = 0; box[3] = (uint)r.Right; box[4] = (uint)r.Bottom; box[5] = 1;
                        _copyRegion(_context, _staging, 0, (uint)r.Left, (uint)r.Top, 0, texture, 0, box);
                    }
                }

                byte* mapped = stackalloc byte[24]; // data pointer, then row and depth pitch
                if (_map(_context, _staging, 0, MapRead, 0, mapped) != 0) return Outcome.Lost;
                try { update(*(IntPtr*)mapped, *(int*)(mapped + IntPtr.Size), areas); }
                finally { _unmap(_context, _staging, 0); }
                _first = false;
                return Outcome.Changed;
            }
            finally
            {
                Free(ref texture);
                Free(ref resource);
                _releaseFrame(_duplication);
            }
        }

        private List<Rectangle> ReadAreas(uint metadataBytes)
        {
            List<Rectangle> areas = new List<Rectangle>();
            if (metadataBytes == 0) { areas.Add(new Rectangle(0, 0, Width, Height)); return areas; }
            if (_rects.Length < metadataBytes) _rects = new byte[metadataBytes * 2];
            Rectangle all = new Rectangle(0, 0, Width, Height);
            fixed (byte* b = _rects)
            {
                uint used;
                if (_moveRects(_duplication, (uint)_rects.Length, b, out used) != 0) return new List<Rectangle> { all };
                for (int* m = (int*)b; (byte*)m < b + used; m += 6) areas.Add(Rectangle.Intersect(all, Rectangle.FromLTRB(m[2], m[3], m[4], m[5])));
                if (_dirtyRects(_duplication, (uint)_rects.Length, b, out used) != 0) return new List<Rectangle> { all };
                for (int* d = (int*)b; (byte*)d < b + used; d += 4) areas.Add(Rectangle.Intersect(all, Rectangle.FromLTRB(d[0], d[1], d[2], d[3])));
            }
            areas.RemoveAll(r => r.Width <= 0 || r.Height <= 0);
            return areas;
        }

        public void Dispose()
        {
            Free(ref _staging);
            Free(ref _duplication);
            Free(ref _context);
            Free(ref _device);
        }
    }

    /// <summary>
    /// The current picture of one monitor, shared by all viewers that watch it (Windows lets a program duplicate a
    /// monitor only once). It is divided into tiles with a version number each, so every viewer's session knows what
    /// it has not sent yet. Nothing is captured unless a session asks.
    /// </summary>
    public sealed unsafe class ScreenSource
    {
        public const int Tile = 64;

        private static readonly Dictionary<int, ScreenSource> _open = new Dictionary<int, ScreenSource>();

        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr target, int x, int y, int w, int h, IntPtr source, int sx, int sy, int operation);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr hdc, int[] header, uint usage, out IntPtr bits, IntPtr section, uint offset);
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hdc);

        private readonly object _sync = new object();
        private readonly int _monitor;
        private int _users;
        private DesktopDuplication _duplication;
        private long _tryDuplicationAtMs;
        private int _duplicationFailures;
        private bool _seeded;
        private static readonly Stopwatch Clock = Stopwatch.StartNew();

        private IntPtr _pixels;
        private int _width, _height, _stride, _cols, _rows;
        private long[] _tileVersion = new long[0];
        private long _version;
        private IntPtr _gdiDc, _gdiBitmap, _gdiBits, _gdiOld;

        private ScreenSource(int monitor) { _monitor = monitor; }

        public static ScreenSource Open(int monitor)
        {
            lock (_open)
            {
                ScreenSource s;
                if (!_open.TryGetValue(monitor, out s)) _open[monitor] = s = new ScreenSource(monitor);
                s._users++;
                return s;
            }
        }

        public void Close()
        {
            lock (_open)
            {
                if (--_users > 0) return;
                _open.Remove(_monitor);
            }
            lock (_sync)
            {
                if (_duplication != null) { _duplication.Dispose(); _duplication = null; }
                FreeGdi();
                if (_pixels != IntPtr.Zero) { Marshal.FreeHGlobal(_pixels); _pixels = IntPtr.Zero; }
                _width = _height = 0;
            }
        }

        /// <summary>True while the graphics card delivers the pictures; false for the slower GDI way.</summary>
        public bool UsesGraphicsCard { get { lock (_sync) return _duplication != null; } }

        /// <summary>
        /// Brings the picture up to date. Waits up to <paramref name="waitMs"/> when nothing is newer than
        /// <paramref name="seen"/>. Throws when the screen cannot be read (lock screen, UAC prompt).
        /// </summary>
        public long Refresh(long seen, int waitMs)
        {
            lock (_sync)
            {
                if (_version > seen && _width > 0) waitMs = 0; // another session already fetched something: only add what is new
                long now = Clock.ElapsedMilliseconds;
                if (_duplication == null && now >= _tryDuplicationAtMs)
                {
                    Screen s = Displays.At(_monitor);
                    if (s == null) throw new InvalidOperationException("no monitor");
                    _duplication = DesktopDuplication.Open(s.DeviceName);
                    if (_duplication == null)
                    {
                        // Right after a resolution change or the lock screen it works again within moments; on a PC
                        // where it never works, do not try all the time.
                        _duplicationFailures++;
                        _tryDuplicationAtMs = now + (_duplicationFailures < 10 ? 300 : 10000);
                    }
                    else
                    {
                        _duplicationFailures = 0;
                        _seeded = false;
                        Resize(_duplication.Width, _duplication.Height);
                    }
                }
                if (_duplication != null)
                {
                    bool opening = !_seeded;
                    _seeded = true;
                    DesktopDuplication.Outcome outcome = _duplication.Grab(opening ? Math.Max(waitMs, 30) : waitMs, Take);
                    // Nothing has changed since it was opened, so it has no picture to give: take this one through GDI.
                    if (opening && outcome == DesktopDuplication.Outcome.Nothing && !_duplication.HasPicture && Displays.PhysicalBounds(_monitor).Size == new Size(_width, _height)) GrabWithGdi();
                    if (outcome != DesktopDuplication.Outcome.Lost) return _version;
                    _duplication.Dispose(); // another resolution, a full-screen game, the lock screen...
                    _duplication = null;
                    _tryDuplicationAtMs = 0;
                    if (waitMs > 0) Monitor.Wait(_sync, 5);
                }
                GrabWithGdi();
                return _version;
            }
        }

        private void Resize(int width, int height)
        {
            if (width == _width && height == _height && _pixels != IntPtr.Zero) return;
            if (_pixels != IntPtr.Zero) Marshal.FreeHGlobal(_pixels);
            _width = width;
            _height = height;
            _stride = width * 4;
            _pixels = Marshal.AllocHGlobal(_stride * height);
            for (long* p = (long*)_pixels, end = (long*)(_pixels + _stride * height / 8 * 8); p < end; p++) *p = 0;
            _cols = (width + Tile - 1) / Tile;
            _rows = (height + Tile - 1) / Tile;
            _version++;
            _tileVersion = new long[_cols * _rows];
            for (int i = 0; i < _tileVersion.Length; i++) _tileVersion[i] = _version;
        }

        /// <summary>Compares the given areas with the last picture, keeps what differs and marks its tiles.</summary>
        private void Take(IntPtr source, int sourceStride, List<Rectangle> areas)
        {
            long version = _version + 1;
            bool any = false;
            foreach (Rectangle area in areas)
            {
                int c1 = Math.Min(_cols - 1, (area.Right - 1) / Tile), r1 = Math.Min(_rows - 1, (area.Bottom - 1) / Tile);
                for (int r = Math.Max(0, area.Top / Tile); r <= r1; r++)
                {
                    for (int c = Math.Max(0, area.Left / Tile); c <= c1; c++)
                    {
                        // The staging copy holds only the areas themselves, so look at the part inside this one.
                        Rectangle part = Rectangle.Intersect(area, new Rectangle(c * Tile, r * Tile, Tile, Tile));
                        part.Intersect(new Rectangle(0, 0, _width, _height));
                        if (part.Width <= 0 || part.Height <= 0) continue;
                        if (TakePart((byte*)source, sourceStride, part)) { _tileVersion[r * _cols + c] = version; any = true; }
                    }
                }
            }
            if (any) _version = version;
        }

        private bool TakePart(byte* source, int sourceStride, Rectangle part)
        {
            bool changed = false;
            int longs = part.Width / 2;
            bool odd = (part.Width & 1) != 0;
            for (int y = part.Top; y < part.Bottom; y++)
            {
                long* from = (long*)(source + (long)y * sourceStride + part.Left * 4);
                long* to = (long*)((byte*)_pixels + (long)y * _stride + part.Left * 4);
                int i = 0;
                while (i < longs && from[i] == to[i]) i++;
                for (; i < longs; i++) { to[i] = from[i]; changed = true; }
                if (odd && *(int*)(from + longs) != *(int*)(to + longs)) { *(int*)(to + longs) = *(int*)(from + longs); changed = true; }
            }
            return changed;
        }

        private void GrabWithGdi()
        {
            Rectangle b = Displays.PhysicalBounds(_monitor);
            if (b.Width != _width || b.Height != _height || _gdiDc == IntPtr.Zero)
            {
                FreeGdi();
                Resize(b.Width, b.Height);
                _gdiDc = MemoryDc.Create();
                int[] header = new int[11];
                header[0] = 40; header[1] = b.Width; header[2] = -b.Height; header[3] = 1 | (32 << 16);
                _gdiBitmap = CreateDIBSection(IntPtr.Zero, header, 0, out _gdiBits, IntPtr.Zero, 0);
                if (_gdiBitmap == IntPtr.Zero) { FreeGdi(); throw new OutOfMemoryException(); }
                _gdiOld = SelectObject(_gdiDc, _gdiBitmap);
            }
            IntPtr screen = GetDC(IntPtr.Zero);
            try
            {
                if (screen == IntPtr.Zero || !BitBlt(_gdiDc, 0, 0, b.Width, b.Height, screen, b.X, b.Y, 0x00CC0020))
                {
                    FreeGdi(); // whatever went wrong, the next try starts afresh
                    throw new InvalidOperationException("the screen cannot be read right now");
                }
            }
            finally { if (screen != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screen); }
            Take(_gdiBits, b.Width * 4, new List<Rectangle> { new Rectangle(0, 0, b.Width, b.Height) });
        }

        private void FreeGdi()
        {
            if (_gdiDc != IntPtr.Zero)
            {
                if (_gdiOld != IntPtr.Zero) SelectObject(_gdiDc, _gdiOld);
                DeleteDC(_gdiDc);
            }
            if (_gdiBitmap != IntPtr.Zero) DeleteObject(_gdiBitmap);
            _gdiDc = _gdiBitmap = _gdiBits = _gdiOld = IntPtr.Zero;
        }

        /// <summary>A session's own copy of what it sends, so capturing goes on while it encodes.</summary>
        internal sealed class Snapshot : IDisposable
        {
            public int Width, Height, Stride, Cols, Rows;
            public IntPtr Pixels;
            public long[] SentVersion = new long[0];

            public void Dispose()
            {
                if (Pixels != IntPtr.Zero) { Marshal.FreeHGlobal(Pixels); Pixels = IntPtr.Zero; }
                Width = Height = 0;
            }
        }

        /// <summary>
        /// Copies every tile newer than the snapshot's into it and marks it in <paramref name="changed"/> (sized to
        /// fit). True when the monitor's size is new: then every tile is marked.
        /// </summary>
        internal bool CopyChanges(Snapshot s, ref bool[] changed, out int count)
        {
            lock (_sync)
            {
                bool resized = s.Width != _width || s.Height != _height || s.Pixels == IntPtr.Zero;
                if (resized)
                {
                    s.Dispose();
                    s.Width = _width; s.Height = _height; s.Stride = _stride; s.Cols = _cols; s.Rows = _rows;
                    s.Pixels = Marshal.AllocHGlobal(Math.Max(16, _stride * _height));
                    s.SentVersion = new long[_tileVersion.Length];
                }
                if (changed == null || changed.Length != _tileVersion.Length) changed = new bool[_tileVersion.Length];
                count = 0;
                for (int i = 0; i < _tileVersion.Length; i++)
                {
                    changed[i] = _tileVersion[i] > s.SentVersion[i];
                    if (!changed[i]) continue;
                    count++;
                    s.SentVersion[i] = _tileVersion[i];
                    int x = i % _cols * Tile, y = i / _cols * Tile;
                    int bytes = Math.Min(Tile, _width - x) * 4, rows = Math.Min(Tile, _height - y);
                    for (int r = 0; r < rows; r++)
                    {
                        long at = (long)(y + r) * _stride + x * 4;
                        Buffer.MemoryCopy((byte*)_pixels + at, (byte*)s.Pixels + at, bytes, bytes);
                    }
                }
                return resized;
            }
        }
    }

    /// <summary>
    /// Deflate's "stored" form: the packet format asks for a deflate stream, but JPEG pictures do not get smaller
    /// and compressing them again took longer than making them. Any deflate reader (older viewers) accepts it.
    /// </summary>
    public static class StoredDeflate
    {
        public static byte[] Wrap(byte[] data, int length)
        {
            int blocks = Math.Max(1, (length + 65534) / 65535);
            byte[] o = new byte[length + blocks * 5];
            int at = 0, from = 0;
            for (int b = 0; b < blocks; b++)
            {
                int n = Math.Min(65535, length - from);
                o[at] = (byte)(b == blocks - 1 ? 1 : 0);
                o[at + 1] = (byte)n; o[at + 2] = (byte)(n >> 8); o[at + 3] = (byte)~n; o[at + 4] = (byte)(~n >> 8);
                Buffer.BlockCopy(data, from, o, at + 5, n);
                at += 5 + n;
                from += n;
            }
            return o;
        }

        /// <summary>The plain bytes when <paramref name="data"/> is wholly "stored"; null when it needs a real inflate.</summary>
        public static byte[] Unwrap(byte[] data)
        {
            int total = 0;
            for (int at = 0; ; )
            {
                if (at + 5 > data.Length || (data[at] & 0xFE) != 0) return null;
                int n = data[at + 1] | (data[at + 2] << 8);
                if ((n ^ (data[at + 3] | (data[at + 4] << 8))) != 0xFFFF || at + 5 + n > data.Length) return null;
                total += n;
                bool last = data[at] == 1;
                at += 5 + n;
                if (last) break;
            }
            byte[] o = new byte[total];
            for (int at = 0, to = 0; ; )
            {
                int n = data[at + 1] | (data[at + 2] << 8);
                Buffer.BlockCopy(data, at + 5, o, to, n);
                to += n;
                if (data[at] == 1) return o;
                at += 5 + n;
            }
        }
    }

    /// <summary>What one session sends next, at which size and quality.</summary>
    public sealed class FrameEncoder : IDisposable
    {
        /// <summary>Quality a resting picture ends up with: text has no visible artefacts any more.</summary>
        public const int FinalQuality = 85;
        private static readonly int[] Ladder = { 80, 68, 56, 46, 37, 30 };
        private const int RefineAfterMs = 220;

        private static readonly ImageCodecInfo Jpeg = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
        private static readonly Stopwatch Clock = Stopwatch.StartNew();

        private struct Piece { public Rectangle Tiles; public int Quality; }

        private ScreenSource _source;
        private int _monitor = -1;
        private readonly ScreenSource.Snapshot _own = new ScreenSource.Snapshot();
        private bool[] _changed;
        private int[] _sentQuality = new int[0];
        private long[] _changedAtMs = new long[0];
        private long _seen;
        private Bitmap _scaled;
        private Graphics _scaledGfx;
        private float _scale;
        private bool _gray, _posterize;
        private volatile bool _sendAll = true;
        private double _bytesPerPixel = 0.12; // at quality 75, learned from what was encoded

        /// <summary>The lowest quality used for large changes before the picture is made smaller instead.</summary>
        public static int LowestQuality { get { return Ladder[Ladder.Length - 1]; } }

        /// <summary>After <see cref="Next"/>: the monitor's real size, how much was sent, and at which quality.</summary>
        public int NativeWidth { get; private set; }
        public int NativeHeight { get; private set; }
        public int TilesSent { get; private set; }
        /// <summary>How many tiles had changed on the screen; sharpening a resting picture does not count.</summary>
        public int TilesChanged { get; private set; }
        public int LastQuality { get; private set; }
        public bool UsesGraphicsCard { get { return _source != null && _source.UsesGraphicsCard; } }
        /// <summary>Parts of the picture were sent in lower quality and are waiting to be sharpened.</summary>
        public bool WantsToRefine { get { return _sentQuality.Any(q => q < FinalQuality); } }
        /// <summary>How many tiles that is.</summary>
        public int TilesToRefine { get { return _sentQuality.Count(q => q < FinalQuality); } }

        public void ForceFullKeyFrame() { _sendAll = true; }

        /// <summary>How JPEG size grows with quality, relative to quality 75.</summary>
        public static double SizeFactor(int quality)
        {
            if (quality <= 50) return 0.22 + quality * 0.0086;
            if (quality <= 75) return 0.65 + (quality - 50) * 0.014;
            return 1.0 + (quality - 75) * 0.045;
        }

        /// <summary>
        /// Waits up to <paramref name="waitMs"/> for a change and returns the packet that shows it, or null when
        /// there is nothing to send. <paramref name="budgetBytes"/> is what the link carries in an acceptable time
        /// for one picture: large changes are sent in lower quality first so that they appear at once, and are
        /// sharpened as soon as they rest. Null for a fixed quality.
        /// </summary>
        public byte[] Next(StreamConfig config, int waitMs, long? budgetBytes)
        {
            TilesSent = 0;
            TilesChanged = 0;
            int monitor = Displays.Existing(config.MonitorIndex);
            if (_monitor != monitor)
            {
                ScreenSource next = ScreenSource.Open(monitor);
                if (_source != null) _source.Close();
                _source = next;
                _monitor = monitor;
                _own.Dispose();
                _seen = 0;
                _sendAll = true;
            }

            _seen = _source.Refresh(_seen, _sendAll ? 0 : waitMs);
            int count;
            bool all = _source.CopyChanges(_own, ref _changed, out count);
            TilesChanged = count;
            NativeWidth = _own.Width;
            NativeHeight = _own.Height;
            if (_own.Width == 0) return null;
            all |= SetScale(config);
            if (_sendAll) { _sendAll = false; all = true; }
            if (_sentQuality.Length != _changed.Length)
            {
                _sentQuality = new int[_changed.Length];
                _changedAtMs = new long[_changed.Length];
                all = true;
            }
            long now = Clock.ElapsedMilliseconds;
            if (all) { for (int i = 0; i < _changed.Length; i++) _changed[i] = true; count = _changed.Length; }

            double tilePixels = ScreenSource.Tile * ScreenSource.Tile * _scale * _scale;
            int quality = (int)config.JpegQuality;
            if (budgetBytes != null && count > 0)
            {
                quality = Ladder[Ladder.Length - 1];
                foreach (int q in Ladder)
                {
                    if (count * tilePixels * _bytesPerPixel * SizeFactor(q) <= budgetBytes.Value) { quality = q; break; }
                }
            }

            List<Piece> pieces = new List<Piece>();
            if (count > 0)
            {
                for (int i = 0; i < _changed.Length; i++) if (_changed[i]) { _changedAtMs[i] = now; _sentQuality[i] = quality; }
                pieces.AddRange(Merge(_changed, count).Select(r => new Piece { Tiles = r, Quality = quality }));
            }
            if (budgetBytes != null) AddRefinements(pieces, now, budgetBytes.Value - (long)(count * tilePixels * _bytesPerPixel * SizeFactor(quality)), tilePixels);
            if (pieces.Count == 0) return null;

            byte[] packet = Encode(pieces, all);
            TilesSent = pieces.Sum(p => p.Tiles.Width * p.Tiles.Height);
            LastQuality = quality;
            return packet;
        }

        /// <summary>Uses what is left of the budget to sharpen tiles that were sent in lower quality and now rest.</summary>
        private void AddRefinements(List<Piece> pieces, long now, long room, double tilePixels)
        {
            double each = tilePixels * _bytesPerPixel * SizeFactor(FinalQuality);
            int tiles = (int)Math.Min(int.MaxValue / 2, room / Math.Max(1, each));
            if (tiles < 1) { if (pieces.Count > 0) return; tiles = 1; }
            bool[] chosen = null;
            int n = 0;
            for (int i = 0; i < _sentQuality.Length && n < tiles; i++)
            {
                if (_sentQuality[i] >= FinalQuality || now - _changedAtMs[i] < RefineAfterMs) continue;
                if (chosen == null) chosen = new bool[_sentQuality.Length];
                chosen[i] = true;
                _sentQuality[i] = FinalQuality;
                n++;
            }
            if (n > 0) pieces.AddRange(Merge(chosen, n).Select(r => new Piece { Tiles = r, Quality = FinalQuality }));
        }

        /// <summary>True when the size or colours changed, so everything has to be sent again.</summary>
        private bool SetScale(StreamConfig config)
        {
            float scale = config.Scale > 0.99f ? 1f : Math.Max(0.2f, config.Scale);
            int w = scale == 1f ? _own.Width : Math.Max(320, (int)(_own.Width * scale) & ~7);
            int h = scale == 1f ? _own.Height : Math.Max(240, (int)(_own.Height * scale) & ~7);
            bool plain = scale == 1f && !config.Grayscale && !config.LowBitPosterize;
            bool same = _scale == scale && _gray == config.Grayscale && _posterize == config.LowBitPosterize &&
                        (plain ? _scaled == null : _scaled != null && _scaled.Width == w && _scaled.Height == h);
            if (same) return false;
            _scale = scale;
            _gray = config.Grayscale;
            _posterize = config.LowBitPosterize;
            FreeScaled();
            if (!plain)
            {
                _scaled = new Bitmap(w, h, PixelFormat.Format32bppRgb);
                _scaledGfx = Graphics.FromImage(_scaled);
                _scaledGfx.CompositingMode = CompositingMode.SourceCopy;
                _scaledGfx.PixelOffsetMode = PixelOffsetMode.Half;
                // Plain bilinear skips pixels when shrinking a lot, which broke up small text.
                _scaledGfx.InterpolationMode = scale < 0.7f ? InterpolationMode.HighQualityBilinear : InterpolationMode.Bilinear;
            }
            return true;
        }

        private void FreeScaled()
        {
            if (_scaledGfx != null) _scaledGfx.Dispose();
            if (_scaled != null) _scaled.Dispose();
            _scaledGfx = null;
            _scaled = null;
        }

        /// <summary>
        /// Joins neighbouring tiles into a few rectangles: every JPEG has 600 bytes of its own, and larger ones
        /// compress better. Large areas are split again so that all processor cores take part.
        /// </summary>
        private List<Rectangle> Merge(bool[] marked, int count)
        {
            return Merge(marked, _own.Cols, _own.Rows, Math.Max(48, count / Math.Max(2, Environment.ProcessorCount) + 1));
        }

        public static List<Rectangle> Merge(bool[] marked, int cols, int rows, int maxTiles)
        {
            List<Rectangle> result = new List<Rectangle>();
            bool[] left = (bool[])marked.Clone();
            for (int y = 0; y < rows; y++)
            {
                for (int x = 0; x < cols; x++)
                {
                    if (!left[y * cols + x]) continue;
                    int w = 1;
                    while (x + w < cols && left[y * cols + x + w]) w++;
                    int h = 1;
                    while (y + h < rows && (h + 1) * w <= maxTiles)
                    {
                        bool full = true;
                        for (int i = 0; i < w && full; i++) full = left[(y + h) * cols + x + i];
                        if (!full) break;
                        h++;
                    }
                    for (int j = 0; j < h; j++) for (int i = 0; i < w; i++) left[(y + j) * cols + x + i] = false;
                    result.Add(new Rectangle(x, y, w, h));
                    x += w - 1;
                }
            }
            return result;
        }

        private unsafe byte[] Encode(List<Piece> pieces, bool all)
        {
            int outW = _scaled != null ? _scaled.Width : _own.Width, outH = _scaled != null ? _scaled.Height : _own.Height;
            float sx = outW / (float)_own.Width, sy = outH / (float)_own.Height;
            Rectangle[] places = new Rectangle[pieces.Count];
            byte[][] jpegs = new byte[pieces.Count][];
            for (int i = 0; i < pieces.Count; i++)
            {
                Rectangle t = pieces[i].Tiles;
                Rectangle r = Rectangle.FromLTRB(t.Left * ScreenSource.Tile, t.Top * ScreenSource.Tile, Math.Min(_own.Width, t.Right * ScreenSource.Tile), Math.Min(_own.Height, t.Bottom * ScreenSource.Tile));
                places[i] = _scaled == null ? r : Rectangle.FromLTRB((int)Math.Floor(r.Left * sx), (int)Math.Floor(r.Top * sy),
                    Math.Min(outW, (int)Math.Ceiling(r.Right * sx)), Math.Min(outH, (int)Math.Ceiling(r.Bottom * sy)));
            }

            IntPtr bits = _own.Pixels;
            int stride = _own.Stride;
            BitmapData locked = null;
            if (_scaled != null)
            {
                using (Bitmap whole = new Bitmap(_own.Width, _own.Height, _own.Stride, PixelFormat.Format32bppRgb, _own.Pixels))
                {
                    foreach (Rectangle p in places)
                    {
                        // From the target back to the source, so every piece lies on the same grid and no seams show.
                        _scaledGfx.DrawImage(whole, p, p.Left / sx, p.Top / sy, p.Width / sx, p.Height / sy, GraphicsUnit.Pixel);
                    }
                }
                locked = _scaled.LockBits(new Rectangle(0, 0, outW, outH), ImageLockMode.ReadWrite, PixelFormat.Format32bppRgb);
                bits = locked.Scan0;
                stride = locked.Stride;
                if (_gray || _posterize) foreach (Rectangle p in places) ReduceColours((byte*)bits, stride, p);
            }
            try
            {
                Action<int> one = i =>
                {
                    Rectangle p = places[i];
                    using (Bitmap area = new Bitmap(p.Width, p.Height, stride, PixelFormat.Format32bppRgb, bits + p.Top * stride + p.Left * 4))
                    using (EncoderParameters parameters = new EncoderParameters(1))
                    using (MemoryStream ms = new MemoryStream(16384))
                    {
                        parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)Math.Max(10, Math.Min(95, pieces[i].Quality)));
                        area.Save(ms, Jpeg, parameters);
                        jpegs[i] = ms.ToArray();
                    }
                };
                if (pieces.Count == 1) one(0); else Parallel.For(0, pieces.Count, one);
            }
            finally { if (locked != null) _scaled.UnlockBits(locked); }

            Learn(pieces, places, jpegs);

            using (MemoryStream ms = new MemoryStream(jpegs.Sum(j => j.Length) + 11 + 12 * pieces.Count))
            using (BinaryWriter bw = new BinaryWriter(ms))
            {
                bw.Write((ushort)_own.Width);
                bw.Write((ushort)_own.Height);
                bw.Write((ushort)outW);
                bw.Write((ushort)outH);
                bw.Write((byte)(all ? 1 : 0));
                bw.Write((ushort)pieces.Count);
                for (int i = 0; i < pieces.Count; i++)
                {
                    bw.Write((ushort)places[i].X);
                    bw.Write((ushort)places[i].Y);
                    bw.Write((ushort)places[i].Width);
                    bw.Write((ushort)places[i].Height);
                    bw.Write(jpegs[i].Length);
                    bw.Write(jpegs[i]);
                }
                bw.Flush();
                return StoredDeflate.Wrap(ms.GetBuffer(), (int)ms.Length);
            }
        }

        private void Learn(List<Piece> pieces, Rectangle[] places, byte[][] jpegs)
        {
            double pixels = 0, weighted = 0, bytes = 0;
            for (int i = 0; i < pieces.Count; i++)
            {
                double area = (double)places[i].Width * places[i].Height;
                pixels += area;
                weighted += area * SizeFactor(pieces[i].Quality);
                bytes += jpegs[i].Length;
            }
            if (pixels < 30000) return;
            double seen = bytes / weighted;
            // Follow quickly when pictures turn out larger than thought (they block the link), slowly when smaller.
            _bytesPerPixel += (seen - _bytesPerPixel) * (seen > _bytesPerPixel ? 0.6 : 0.2);
        }

        private unsafe void ReduceColours(byte* bits, int stride, Rectangle p)
        {
            byte mask = _posterize ? (byte)0xE0 : (byte)0xF8;
            for (int y = p.Top; y < p.Bottom; y++)
            {
                byte* px = bits + y * stride + p.Left * 4;
                for (int x = 0; x < p.Width; x++, px += 4)
                {
                    if (_gray) px[0] = px[1] = px[2] = (byte)(((px[2] * 77 + px[1] * 150 + px[0] * 29) >> 8) & mask);
                    else { px[0] &= mask; px[1] &= mask; px[2] &= mask; }
                }
            }
        }

        public void Dispose()
        {
            if (_source != null) { _source.Close(); _source = null; }
            _own.Dispose();
            FreeScaled();
        }
    }

    /// <summary>
    /// Decides when the next picture may go out and how large it may be, from the viewer's acknowledgements. The
    /// old way wrote pictures as fast as Windows took them: on a slow link up to 256 KB then waited inside this PC
    /// and every click showed its effect seconds later. Now at most a few hundredths of a second of pictures are on
    /// the way, and while the link is busy newer changes simply join the next picture.
    /// </summary>
    public sealed class FramePacer
    {
        /// <summary>How much may wait in front of the link, in time.</summary>
        private const double QueueMs = 40;
        /// <summary>How long one picture may take to cross: a single change may be a little sharper, a moving screen
        /// (video, scrolling) had better be fluent. It is sharpened as soon as it rests.</summary>
        private const double PictureMs = 65, MovingPictureMs = 36;
        private const double StartBytesPerMs = 1500; // 12 Mbit/s until measured

        private struct Sent { public int Bytes; public double AtMs; }

        private readonly object _sync = new object();
        private readonly Queue<Sent> _onTheWay = new Queue<Sent>();
        private readonly double[] _rates = new double[8], _sorted = new double[8];
        private int _rateCount;
        private long _bytesOnTheWay;
        private uint _sentCount, _ackedCount;
        private int _lastBytes;
        private double _linkFreeMs;      // when the last picture will have left the link, by the measured speed
        private double _lastAckMs = -1;
        private double _roundTripNow = double.MaxValue, _roundTripBefore = double.MaxValue, _roundTripSinceMs;

        /// <summary>The viewer acknowledges pictures (builds from v2026.12.20 on).</summary>
        public bool Active { get { lock (_sync) return _ackedCount > 0; } }
        public int PicturesOnTheWay { get { lock (_sync) return _onTheWay.Count; } }

        /// <summary>Measured speed of the whole way, including the viewer's drawing.</summary>
        public double BytesPerMs
        {
            get
            {
                lock (_sync) return Rate();
            }
        }

        private double Rate()
        {
            int n = Math.Min(_rateCount, _rates.Length);
            if (n == 0) return StartBytesPerMs;
            // The upper middle of the last measurements: some are too low (the app sent little), a few too high (one
            // answer came late and the next right behind it).
            Array.Copy(_rates, _sorted, n);
            Array.Sort(_sorted, 0, n);
            return _sorted[(n - 1) * 3 / 4];
        }

        public double RoundTripMs { get { lock (_sync) return RoundTrip(); } }

        private double RoundTrip()
        {
            double m = Math.Min(_roundTripNow, _roundTripBefore);
            return m == double.MaxValue ? 60 : m;
        }

        /// <summary>Bytes one picture may have so that it appears quickly.</summary>
        public long PictureBudget(bool moving)
        {
            lock (_sync) return (long)Math.Max(6 * 1024, Rate() * (moving ? MovingPictureMs : PictureMs));
        }

        public bool MaySend(double nowMs)
        {
            lock (_sync)
            {
                if (_onTheWay.Count == 0) return true;
                if (_ackedCount == 0) return false; // nothing is known about this link yet: one picture, then look
                if (_onTheWay.Count > 3 + RoundTrip() / 16) return false;
                double fits = Rate() * (RoundTrip() + QueueMs);
                // The second rule is for pictures that fill a slow link alone: the next one may start when the last
                // has nearly left, without waiting a whole round trip for the answer.
                return _bytesOnTheWay < fits || (_linkFreeMs - nowMs < 15 && _bytesOnTheWay < fits + _lastBytes);
            }
        }

        public void OnSent(int bytes, double nowMs)
        {
            lock (_sync)
            {
                _sentCount++;
                _onTheWay.Enqueue(new Sent { Bytes = bytes, AtMs = nowMs });
                _bytesOnTheWay += bytes;
                _lastBytes = bytes;
                _linkFreeMs = Math.Max(_linkFreeMs, nowMs) + bytes / Rate();
            }
        }

        /// <summary>
        /// A ping came back. Pictures cannot tell the bare round trip apart from their own crossing time; taking the
        /// quickest picture for it made slow links look several times faster than they are.
        /// </summary>
        public void OnRoundTrip(double ms, double nowMs)
        {
            lock (_sync)
            {
                if (nowMs - _roundTripSinceMs > 10000) { _roundTripBefore = _roundTripNow; _roundTripNow = double.MaxValue; _roundTripSinceMs = nowMs; }
                if (ms < _roundTripNow) _roundTripNow = Math.Max(0.5, ms);
            }
        }

        /// <param name="count">How many pictures the viewer has drawn since the session began.</param>
        public void OnAck(uint count, double nowMs)
        {
            lock (_sync)
            {
                if (count > _sentCount) return; // nonsense
                while (_ackedCount < count && _onTheWay.Count > 0)
                {
                    Sent s = _onTheWay.Dequeue();
                    _ackedCount++;
                    _bytesOnTheWay -= s.Bytes;
                    double took = nowMs - s.AtMs;
                    if (s.Bytes >= 6 * 1024)
                    {
                        // Sent while the one before was still on its way: the time between the two answers is what this
                        // one took. Otherwise it is the time beyond the bare round trip.
                        double crossing = _lastAckMs > s.AtMs ? nowMs - _lastAckMs : took - Math.Min(took, Math.Min(_roundTripNow, _roundTripBefore) == double.MaxValue ? 0 : RoundTrip());
                        double rate = s.Bytes / Math.Max(crossing, Math.Max(1, took * 0.05));
                        _rates[_rateCount++ % _rates.Length] = Math.Min(rate, 125000); // 1 Gbit/s: more changes nothing
                    }
                    _lastAckMs = nowMs;
                }
            }
        }
    }

    /// <summary>
    /// The viewer's copy of the remote screen, and the same at the size of the window. Pictures are decoded and scaled
    /// as they arrive, only where they changed and on all processor cores; showing them is then a plain copy. Windows'
    /// own scaling took 15 ms on the window's thread for every change, even a blinking cursor.
    /// </summary>
    public sealed unsafe class RemoteScreen : IDisposable
    {
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr hdc, int[] header, uint usage, out IntPtr bits, IntPtr section, uint offset);
        [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr target, int x, int y, int w, int h, IntPtr source, int sx, int sy, int operation);
        [DllImport("gdi32.dll")] private static extern bool GdiFlush();

        /// <summary>A picture in memory that Windows can copy to the screen.</summary>
        private sealed class Canvas : IDisposable
        {
            public readonly int Width, Height;
            public readonly IntPtr Dc, Bits;
            private readonly IntPtr _bitmap, _old;

            public Canvas(int w, int h)
            {
                int[] header = new int[11];
                header[0] = 40; header[1] = w; header[2] = -h; header[3] = 1 | (32 << 16);
                _bitmap = CreateDIBSection(IntPtr.Zero, header, 0, out Bits, IntPtr.Zero, 0);
                if (_bitmap == IntPtr.Zero) throw new OutOfMemoryException();
                Dc = MemoryDc.Create();
                _old = SelectObject(Dc, _bitmap);
                Width = w;
                Height = h;
            }

            public void Dispose()
            {
                SelectObject(Dc, _old);
                DeleteDC(Dc);
                DeleteObject(_bitmap);
            }
        }

        private readonly object _sync = new object();     // the picture; taken before _viewSync
        private readonly object _viewSync = new object(); // what the window shows
        private Canvas _picture, _view;                   // _view is null while the window has the picture's size
        private int _viewW, _viewH;
        private int[] _fromX = new int[0], _shareX = new int[0];

        public int Width { get { Canvas p = _picture; return p == null ? 0 : p.Width; } }
        public int Height { get { Canvas p = _picture; return p == null ? 0 : p.Height; } }
        public int NativeWidth { get; private set; }
        public int NativeHeight { get; private set; }
        public bool HasPicture { get { return _picture != null; } }

        private struct Part { public Rectangle Place; public int Start, Length; }

        /// <summary>
        /// Takes one ScreenFrame packet; returns the area of the window to repaint (of the picture itself before
        /// <see cref="SetView"/>).
        /// </summary>
        public Rectangle Apply(byte[] payload)
        {
            byte[] raw = StoredDeflate.Unwrap(payload) ?? TurboProtocol.DecompressFast(payload);
            if (raw.Length < 11) throw new InvalidDataException("Picture packet too short.");
            int nativeW = BitConverter.ToUInt16(raw, 0), nativeH = BitConverter.ToUInt16(raw, 2);
            int w = BitConverter.ToUInt16(raw, 4), h = BitConverter.ToUInt16(raw, 6);
            int count = BitConverter.ToUInt16(raw, 9);
            if (w < 1 || h < 1 || (long)w * h > 64L * 1024 * 1024) throw new InvalidDataException("Picture with an impossible size.");
            Part[] parts = new Part[count];
            Rectangle all = new Rectangle(0, 0, w, h), changed = Rectangle.Empty;
            int at = 11;
            for (int i = 0; i < count; i++)
            {
                if (at + 12 > raw.Length) throw new InvalidDataException("Picture packet cut off.");
                Part p = new Part
                {
                    Place = new Rectangle(BitConverter.ToUInt16(raw, at), BitConverter.ToUInt16(raw, at + 2), BitConverter.ToUInt16(raw, at + 4), BitConverter.ToUInt16(raw, at + 6)),
                    Length = BitConverter.ToInt32(raw, at + 8),
                    Start = at + 12
                };
                if (p.Length < 0 || p.Start + (long)p.Length > raw.Length || !all.Contains(p.Place)) throw new InvalidDataException("Picture part outside the picture.");
                parts[i] = p;
                at = p.Start + p.Length;
                changed = i == 0 ? p.Place : Rectangle.Union(changed, p.Place);
            }

            lock (_sync)
            {
                if (w != Width || h != Height)
                {
                    lock (_viewSync)
                    {
                        Canvas old = _picture;
                        _picture = new Canvas(w, h);
                        if (old != null) old.Dispose();
                        PrepareView();
                    }
                    changed = all;
                }
                NativeWidth = nativeW;
                NativeHeight = nativeH;
                GdiFlush(); // a copy from this picture may still be queued
                if (count == 1) Decode(raw, parts[0]);
                else Parallel.For(0, count, i => Decode(raw, parts[i]));
                if (count == 0) return Rectangle.Empty;
                lock (_viewSync)
                {
                    if (_view == null) return changed;
                    // Far apart changes (a clock and a cursor) are scaled one by one, not with everything in between.
                    Rectangle shown = ToView(changed);
                    GdiFlush();
                    if (count <= 12 && parts.Sum(p => (long)p.Place.Width * p.Place.Height) * 2 < (long)changed.Width * changed.Height) foreach (Part p in parts) Scale(ToView(p.Place));
                    else Scale(shown);
                    return shown;
                }
            }
        }

        private void Decode(byte[] raw, Part p)
        {
            using (MemoryStream ms = new MemoryStream(raw, p.Start, p.Length, false))
            using (Bitmap jpeg = new Bitmap(ms))
            {
                if (jpeg.Width != p.Place.Width || jpeg.Height != p.Place.Height) return;
                BitmapData target = new BitmapData
                {
                    Scan0 = _picture.Bits + p.Place.Top * _picture.Width * 4 + p.Place.Left * 4,
                    Stride = _picture.Width * 4,
                    Width = p.Place.Width,
                    Height = p.Place.Height,
                    PixelFormat = PixelFormat.Format32bppRgb
                };
                jpeg.LockBits(new Rectangle(0, 0, jpeg.Width, jpeg.Height), ImageLockMode.ReadOnly | ImageLockMode.UserInputBuffer, PixelFormat.Format32bppRgb, target);
                jpeg.UnlockBits(target);
            }
        }

        /// <summary>The size of the window that shows this picture.</summary>
        public void SetView(int w, int h)
        {
            if (w == _viewW && h == _viewH) return;
            lock (_sync)
            lock (_viewSync)
            {
                _viewW = w;
                _viewH = h;
                PrepareView();
                if (_view != null) Scale(new Rectangle(0, 0, w, h));
            }
        }

        /// <summary>Caller holds both locks.</summary>
        private void PrepareView()
        {
            Canvas old = _view;
            _view = null;
            if (_picture != null && _viewW > 0 && _viewH > 0 && (_viewW != _picture.Width || _viewH != _picture.Height))
            {
                _view = new Canvas(_viewW, _viewH);
                _fromX = new int[_viewW];
                _shareX = new int[_viewW];
                for (int x = 0; x < _viewW; x++) SamplePoint(x, _viewW, _picture.Width, out _fromX[x], out _shareX[x]);
            }
            if (old != null) old.Dispose();
        }

        /// <summary>Which two source pixels a target pixel lies between, and how much of the second (0 to 256) it gets.</summary>
        private static void SamplePoint(int target, int targetSize, int sourceSize, out int first, out int share)
        {
            double at = (target + 0.5) * sourceSize / targetSize - 0.5;
            if (at < 0) at = 0;
            first = Math.Min((int)at, Math.Max(0, sourceSize - 2));
            share = sourceSize < 2 ? 0 : (int)Math.Round(Math.Min(1.0, at - first) * 256);
        }

        private Rectangle ToView(Rectangle r)
        {
            Rectangle v = Rectangle.FromLTRB((int)((long)r.Left * _viewW / _picture.Width) - 1, (int)((long)r.Top * _viewH / _picture.Height) - 1,
                                             (int)((long)r.Right * _viewW / _picture.Width) + 2, (int)((long)r.Bottom * _viewH / _picture.Height) + 2);
            return Rectangle.Intersect(v, new Rectangle(0, 0, _viewW, _viewH));
        }

        private void Scale(Rectangle r)
        {
            if (r.Width <= 0 || r.Height <= 0) return;
            if (r.Width * r.Height < 40000) { ScaleRows(r, r.Top, r.Bottom); return; }
            int strips = Math.Min(r.Height, Environment.ProcessorCount * 2);
            Parallel.For(0, strips, i => ScaleRows(r, r.Top + r.Height * i / strips, r.Top + r.Height * (i + 1) / strips));
        }

        private void ScaleRows(Rectangle r, int y0, int y1)
        {
            int sw = _picture.Width, sh = _picture.Height, below = sh > 1 ? sw : 0, right = sw > 1 ? 1 : 0;
            uint* source = (uint*)_picture.Bits;
            fixed (int* fromX = _fromX, shareX = _shareX)
            {
                for (int y = y0; y < y1; y++)
                {
                    int fy, wy;
                    SamplePoint(y, _viewH, sh, out fy, out wy);
                    uint* row = source + (long)fy * sw;
                    uint* to = (uint*)_view.Bits + (long)y * _viewW;
                    for (int x = r.Left; x < r.Right; x++)
                    {
                        uint* p = row + fromX[x];
                        uint a = p[0], b = p[right], c = p[below], d = p[below + right];
                        if (a == b && a == c && a == d) { to[x] = a; continue; } // plain areas: most of a desktop
                        // Four neighbours by their share, red and blue in one multiplication.
                        uint wx = (uint)shareX[x], wd = wx * (uint)wy >> 8, wb = wx - wd, wc = (uint)wy - wd, wa = 256 - wx - wc;
                        uint rb = (a & 0xFF00FF) * wa + (b & 0xFF00FF) * wb + (c & 0xFF00FF) * wc + (d & 0xFF00FF) * wd;
                        uint g = ((a >> 8) & 0xFF) * wa + ((b >> 8) & 0xFF) * wb + ((c >> 8) & 0xFF) * wc + ((d >> 8) & 0xFF) * wd;
                        to[x] = ((rb >> 8) & 0xFF00FF) | (g & 0xFF00);
                    }
                }
            }
        }

        /// <summary>Copies the part <paramref name="clip"/> of the picture, at the window's size, to the window.</summary>
        public bool Paint(Graphics g, Rectangle clip)
        {
            lock (_viewSync)
            {
                Canvas from = _view ?? _picture;
                if (from == null) return false;
                clip.Intersect(new Rectangle(0, 0, from.Width, from.Height));
                if (clip.Width < 1 || clip.Height < 1) return true;
                IntPtr hdc = g.GetHdc();
                try { BitBlt(hdc, clip.X, clip.Y, clip.Width, clip.Height, from.Dc, clip.X, clip.Y, 0x00CC0020); }
                finally { g.ReleaseHdc(hdc); }
                return true;
            }
        }

        /// <summary>The colour at a point of the picture (for tests).</summary>
        public Color PixelAt(int x, int y)
        {
            lock (_sync) return Color.FromArgb(*(int*)(_picture.Bits + y * _picture.Width * 4 + x * 4) | unchecked((int)0xFF000000));
        }

        /// <summary>The colour at a point of what the window shows (for tests).</summary>
        public Color ViewPixelAt(int x, int y)
        {
            lock (_sync) lock (_viewSync) return _view == null ? PixelAt(x, y) : Color.FromArgb(*(int*)(_view.Bits + y * _viewW * 4 + x * 4) | unchecked((int)0xFF000000));
        }

        public void Dispose()
        {
            lock (_sync)
            lock (_viewSync)
            {
                if (_view != null) _view.Dispose();
                if (_picture != null) _picture.Dispose();
                _view = _picture = null;
            }
        }
    }
}
