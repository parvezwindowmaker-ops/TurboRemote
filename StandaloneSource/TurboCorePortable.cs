using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TurboCore
{
    public enum PacketType : byte
    {
        AuthChallenge = 1,
        AuthResponse = 2,
        AuthResult = 21,
        ScreenFrame = 3,
        MouseInput = 4,
        KeyInput = 5,
        ConfigUpdate = 6,
        ShellExec = 7,
        ShellOutput = 8,
        FileUploadStart = 9,
        FileUploadChunk = 10,
        FileUploadEnd = 11,
        FileDownloadRequest = 12,
        FileListRequest = 13,
        FileListResponse = 14,
        ClipboardSync = 15,
        SystemAction = 16,
        Ping = 17,
        Pong = 18,
        ForceFullFrame = 19,
        FrameAck = 20           // viewer -> Host: a picture has been drawn (see FramePacer)
        // 21 is AuthResult
    }

    public enum BandwidthProfile : byte
    {
        UltraLow_2G = 0,     // 42% scale, Grayscale + 16-Level Posterized, JPEG Q=20, 22 FPS (~10-24 KB/s)
        Low_3G = 1,          // 55% scale, Color JPEG Q=35, 32 FPS
        Balanced_4G = 2,     // 75% scale, Color JPEG Q=52, 45 FPS
        Turbo_Broadband = 3, // 100% scale, Color JPEG Q=78, 60 FPS
        AutoAdaptive = 4     // Automatically shifts up to 60 FPS on fast/LAN links and scales down on slow WAN
    }

    public enum MouseActionType : byte
    {
        Move = 0,
        LeftDown = 1,
        LeftUp = 2,
        RightDown = 3,
        RightUp = 4,
        MiddleDown = 5,
        MiddleUp = 6,
        Wheel = 7
    }

    public class StreamConfig
    {
        public BandwidthProfile Profile = BandwidthProfile.AutoAdaptive;
        public float Scale = 0.65f;
        public long JpegQuality = 45;
        public bool Grayscale = false;
        public bool LowBitPosterize = false;
        public int TargetFps = 20;
        public int MonitorIndex = 0;

        public void ApplyPreset(BandwidthProfile profile)
        {
            Profile = profile;
            switch (profile)
            {
                case BandwidthProfile.UltraLow_2G:
                    Scale = 0.42f;
                    JpegQuality = 20;
                    Grayscale = true;
                    LowBitPosterize = true;
                    TargetFps = 22;
                    break;
                case BandwidthProfile.Low_3G:
                    Scale = 0.55f;
                    JpegQuality = 35;
                    Grayscale = false;
                    LowBitPosterize = false;
                    TargetFps = 32;
                    break;
                case BandwidthProfile.Balanced_4G:
                    Scale = 0.75f;
                    JpegQuality = 52;
                    Grayscale = false;
                    LowBitPosterize = false;
                    TargetFps = 45;
                    break;
                case BandwidthProfile.Turbo_Broadband:
                    Scale = 1.0f;
                    JpegQuality = 78;
                    Grayscale = false;
                    LowBitPosterize = false;
                    TargetFps = 60;
                    break;
            }
        }
    }

    /// <summary>
    /// Per-IP lockout (5 wrong keys, then 5 minutes) for peers whose address identifies them: LAN, Tailscale
    /// and direct WAN. Loopback peers all share one address and go through <see cref="SharedAddressThrottle"/>.
    /// </summary>
    public static class BruteForceProtector
    {
        private class AttemptRecord
        {
            public int Failures;
            public DateTime LockoutUntilUtc;
            public DateTime LastFailureUtc;
        }

        /// <summary>An attacker with many addresses must not fill the memory: old records go once there are many.</summary>
        private const int ManyRecords = 2000;

        private static readonly ConcurrentDictionary<string, AttemptRecord> _records = new ConcurrentDictionary<string, AttemptRecord>();

        public static bool IsIpLockedOut(string ip, out int remainingSeconds)
        {
            remainingSeconds = 0;
            AttemptRecord rec;
            if (_records.TryGetValue(ip, out rec))
            {
                lock (rec)
                {
                    if (DateTime.UtcNow < rec.LockoutUntilUtc)
                    {
                        remainingSeconds = Math.Max(1, (int)(rec.LockoutUntilUtc - DateTime.UtcNow).TotalSeconds);
                        return true;
                    }
                }
            }
            return false;
        }

        public static int RecordFailedAttempt(string ip)
        {
            if (_records.Count > ManyRecords)
            {
                DateTime old = DateTime.UtcNow.AddMinutes(-10);
                AttemptRecord removed;
                foreach (KeyValuePair<string, AttemptRecord> r in _records) if (r.Value.LastFailureUtc < old) _records.TryRemove(r.Key, out removed);
            }
            AttemptRecord rec = _records.GetOrAdd(ip, _ => new AttemptRecord { LastFailureUtc = DateTime.UtcNow });
            lock (rec)
            {
                rec.LastFailureUtc = DateTime.UtcNow;
                // A previous 5-minute lockout has expired: start a fresh window of 5 attempts instead of
                // re-locking the IP on its very next mistake ("Attempt 6/5").
                if (rec.Failures >= 5 && DateTime.UtcNow >= rec.LockoutUntilUtc)
                {
                    rec.Failures = 0;
                }
                rec.Failures++;
                if (rec.Failures >= 5)
                {
                    rec.LockoutUntilUtc = DateTime.UtcNow.AddMinutes(5);
                }
                return rec.Failures;
            }
        }

        public static void ResetAttempts(string ip)
        {
            AttemptRecord removed;
            _records.TryRemove(ip, out removed);
        }
    }

    /// <summary>
    /// Checks one key at a time and, while wrong keys keep coming, spaces the checks out (1, 2, 4, 8, 16, then 30 s).
    /// It never locks anyone out: a right key is still accepted at its turn and clears the slowdown, and 10 minutes
    /// without a wrong key clear it too.
    /// </summary>
    public sealed class GuessThrottle
    {
        public const int MaxDelaySeconds = 30;
        /// <summary>Connections waiting for a key check at once; more are turned away as "busy".</summary>
        public const int MaxWaiting = 16;
        private static readonly TimeSpan QuietReset = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan MaxTurnWait = TimeSpan.FromSeconds(60);

        private readonly int _freeFailures;
        private readonly SemaphoreSlim _turnGate = new SemaphoreSlim(1, 1);
        private readonly object _sync = new object();
        private int _waiting;
        private int _failureStreak;
        private DateTime _lastFailureUtc = DateTime.MinValue;
        private DateTime _nextCheckUtc = DateTime.MinValue;

        /// <param name="freeFailures">Wrong keys in a row that slow nothing down (people mistype).</param>
        public GuessThrottle(int freeFailures) { _freeFailures = freeFailures; }

        /// <summary>One connection's turn to have its key checked. Dispose it as soon as the check is done.</summary>
        public sealed class Turn : IDisposable
        {
            private readonly GuessThrottle _owner;
            private bool? _keyWasRight;
            private int _disposed;

            private readonly bool _holdsGate;

            internal Turn(GuessThrottle owner, bool holdsGate) { _owner = owner; _holdsGate = holdsGate; }

            public void RecordResult(bool keyWasRight)
            {
                _keyWasRight = keyWasRight;
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0) _owner.EndTurn(_keyWasRight, _holdsGate);
            }
        }

        /// <summary>Pause before the next key check after this many wrong keys in a row.</summary>
        public TimeSpan DelayAfterFailures(int failures)
        {
            if (failures <= _freeFailures) return TimeSpan.Zero;
            int doublings = failures - _freeFailures - 1;
            if (doublings >= 5) return TimeSpan.FromSeconds(MaxDelaySeconds);
            return TimeSpan.FromSeconds(Math.Min(MaxDelaySeconds, 1 << doublings));
        }

        public int FailureStreak
        {
            get { lock (_sync) { ForgetIfQuiet(); return _failureStreak; } }
        }

        /// <summary>
        /// Waits until this connection may have its key checked. Returns null, without checking anything, when
        /// the Host is busy: more than <see cref="MaxWaiting"/> connections are waiting, or no turn came in 60 s.
        /// </summary>
        public async Task<Turn> WaitForTurnAsync(CancellationToken ct)
        {
            if (Interlocked.Increment(ref _waiting) > MaxWaiting)
            {
                Interlocked.Decrement(ref _waiting);
                return null;
            }

            bool entered = false;
            try
            {
                entered = await _turnGate.WaitAsync(MaxTurnWait, ct);
                if (!entered) return null;

                TimeSpan pause;
                lock (_sync)
                {
                    ForgetIfQuiet();
                    pause = _nextCheckUtc - DateTime.UtcNow;
                }
                // Never longer than the longest pause: the PC's clock may have been set back meanwhile.
                if (pause > TimeSpan.FromSeconds(MaxDelaySeconds)) pause = TimeSpan.FromSeconds(MaxDelaySeconds);
                if (pause > TimeSpan.Zero) await Task.Delay(pause, ct);
                return new Turn(this, true);
            }
            catch
            {
                if (entered) _turnGate.Release();
                throw;
            }
            finally
            {
                // From here on the turn is held, not waited for; EndTurn releases it.
                Interlocked.Decrement(ref _waiting);
            }
        }

        /// <summary>While there is no slowdown nobody has to queue, but the result still counts.</summary>
        public Turn CountOnly() { return new Turn(this, false); }

        private void EndTurn(bool? keyWasRight, bool holdsGate)
        {
            lock (_sync)
            {
                if (keyWasRight == true)
                {
                    _failureStreak = 0;
                    _nextCheckUtc = DateTime.MinValue;
                }
                else if (keyWasRight == false)
                {
                    ForgetIfQuiet();
                    _failureStreak++;
                    _lastFailureUtc = DateTime.UtcNow;
                    _nextCheckUtc = _lastFailureUtc + DelayAfterFailures(_failureStreak);
                }
            }
            if (holdsGate) _turnGate.Release();
        }

        private void ForgetIfQuiet()
        {
            if (_failureStreak > 0 && DateTime.UtcNow - _lastFailureUtc > QuietReset)
            {
                _failureStreak = 0;
                _nextCheckUtc = DateTime.MinValue;
            }
        }
    }

    /// <summary>
    /// Sign-in throttle for peers that connect from a loopback address. Every tunnel client arrives through a program
    /// on this PC that forwards to 127.0.0.1, so they all share that address. The per-IP lockout let anyone on the
    /// Internet lock every Internet user out with 5 wrong keys, and did nothing against a single attacker. This way
    /// everyone on the tunnels together gets at most one guess per 30 s.
    /// </summary>
    public static class SharedAddressThrottle
    {
        public const int FreeFailures = 2;
        private static readonly GuessThrottle _tunnels = new GuessThrottle(FreeFailures);

        public static bool IsSharedAddress(IPAddress address)
        {
            return address != null && IPAddress.IsLoopback(address);
        }

        public static TimeSpan DelayAfterFailures(int failures) { return _tunnels.DelayAfterFailures(failures); }
        public static int FailureStreak { get { return _tunnels.FailureStreak; } }
        public static Task<GuessThrottle.Turn> WaitForTurnAsync(CancellationToken ct) { return _tunnels.WaitForTurnAsync(ct); }
    }

    /// <summary>
    /// The same for direct connections from public addresses, on top of the per-address lockout: one customer can have
    /// thousands of IPv6 networks, and a botnet thousands of addresses, each with its own 5 guesses.
    /// </summary>
    public static class PublicAddressThrottle
    {
        public const int FreeFailures = 10;
        public static readonly GuessThrottle Guesses = new GuessThrottle(FreeFailures);
    }

    /// <summary>
    /// The Host's access key. The old fixed default PIN 2580 faced the whole Internet once the tunnel worked,
    /// so each Windows user now gets a random key on first run, kept for later runs.
    /// </summary>
    /// <summary>
    /// Where TurboRemote keeps its files, and the outside tools and services it uses. Each can be moved with an
    /// environment variable, for portable installs and for the tests (which must never touch the user's own files,
    /// ntfy.sh or pinggy).
    /// </summary>
    public static class TurboPaths
    {
        /// <summary>%LOCALAPPDATA%\TurboRemote, or TURBOREMOTE_DATA_DIR: settings, saved access key, tunnel key.</summary>
        public static string DataDir
        {
            get
            {
                string custom = Environment.GetEnvironmentVariable("TURBOREMOTE_DATA_DIR");
                if (!string.IsNullOrWhiteSpace(custom)) return custom.Trim();
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TurboRemote");
            }
        }

        /// <summary>TURBOREMOTE_OPENSSH_DIR: a folder with ssh.exe and ssh-keygen.exe to use instead of Windows' own; null if unset.</summary>
        public static string OpenSshDir
        {
            get
            {
                string custom = Environment.GetEnvironmentVariable("TURBOREMOTE_OPENSSH_DIR");
                return string.IsNullOrWhiteSpace(custom) ? null : custom.Trim();
            }
        }

        /// <summary>The cloud directory (ntfy.sh), or TURBOREMOTE_DIRECTORY_URL; always ends with "/".</summary>
        public static string CloudDirectoryUrl
        {
            get
            {
                string custom = Environment.GetEnvironmentVariable("TURBOREMOTE_DIRECTORY_URL");
                if (string.IsNullOrWhiteSpace(custom)) return "https://ntfy.sh/";
                custom = custom.Trim();
                return custom.EndsWith("/") ? custom : custom + "/";
            }
        }
    }

    public static class AccessKeyStore
    {
        public const string LegacyDefaultPin = "2580";
        public const int MinInternetKeyLength = 8;

        public static string KeyFilePath
        {
            get { return Path.Combine(TurboPaths.DataDir, "access_key.txt"); }
        }

        /// <summary>
        /// Returns the saved key, or makes and saves a new one. <paramref name="note"/> is null when a saved key
        /// was loaded, otherwise a log line saying what happened.
        /// </summary>
        public static string LoadOrCreate(out string note)
        {
            note = null;
            try
            {
                if (File.Exists(KeyFilePath))
                {
                    string saved = File.ReadAllText(KeyFilePath).Trim();
                    if (saved.Length > 0) return saved;
                }
            }
            catch { }

            string key = TurboProtocol.GenerateStrongAccessKey();
            note = Save(key)
                ? "[Security] First run: generated this PC's random access key " + key + " and saved it in " + KeyFilePath + "."
                : "[Security] Generated random access key " + key + " for this run, but could not save it in " + KeyFilePath + ".";
            return key;
        }

        public static bool Save(string key)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(KeyFilePath));
                File.WriteAllText(KeyFilePath, (key ?? "").Trim());
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Null when the key may face the Internet; otherwise why it may not.</summary>
        public static string WhyTooWeakForInternet(string key)
        {
            string k = (key ?? "").Trim();
            if (k.Length == 0) return "it is empty";
            if (k == LegacyDefaultPin) return "it is the old default PIN " + LegacyDefaultPin + ", which anyone can guess";
            string core = new string(k.Where(c => c != '-' && !char.IsWhiteSpace(c)).ToArray());
            if (core.Length < MinInternetKeyLength) return "it has fewer than " + MinInternetKeyLength + " characters";
            if (core.Distinct().Count() < 4) return "it uses fewer than 4 different characters";
            return null;
        }
    }

    public static class TurboProtocol
    {
        /// <summary>
        /// Shown in both windows and sent by the Host after sign-in, so a viewer can tell when the other PC runs an
        /// older TurboRemote. Builds before this one did not report a version. Bump it with every release.
        /// </summary>
        public const string AppVersion = "2026.12.20";

        private static readonly byte[] MagicHeader = new byte[] { 0x54, 0x52, 0x42, 0x4F }; // 'TRBO'

        /// <summary>
        /// "K9X4-M7P2-QW3E": 60 random bits. With direct connections a stranger on the way can record a sign-in, and the
        /// earlier 8 characters could be found from such a recording by trying them all on a few graphics cards.
        /// </summary>
        public static string GenerateStrongAccessKey()
        {
            const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // 32 of them: every byte value is equally likely
            byte[] rand = new byte[12];
            using (RandomNumberGenerator rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(rand);
            }
            StringBuilder key = new StringBuilder();
            for (int i = 0; i < rand.Length; i++)
            {
                if (i > 0 && i % 4 == 0) key.Append('-');
                key.Append(chars[rand[i] % chars.Length]);
            }
            return key.ToString();
        }

        public static bool ConstantTimeEquals(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++)
            {
                diff |= (a[i] ^ b[i]);
            }
            return diff == 0;
        }

        public static byte[] CompressFast(byte[] data)
        {
            if (data == null || data.Length == 0) return new byte[0];
            using (MemoryStream ms = new MemoryStream())
            {
                using (DeflateStream ds = new DeflateStream(ms, CompressionLevel.Fastest, true))
                {
                    ds.Write(data, 0, data.Length);
                }
                return ms.ToArray();
            }
        }

        public static byte[] DecompressFast(byte[] compressed)
        {
            if (compressed == null || compressed.Length == 0) return new byte[0];
            using (MemoryStream input = new MemoryStream(compressed))
            using (DeflateStream ds = new DeflateStream(input, CompressionMode.Decompress))
            using (MemoryStream output = new MemoryStream())
            {
                ds.CopyTo(output);
                return output.ToArray();
            }
        }

        public static async Task SendPacketAsync(Stream stream, SemaphoreSlim writeLock, PacketType type, byte[] payload, CancellationToken ct, SecurityContext sec = null)
        {
            if (payload == null) payload = new byte[0];

            await writeLock.WaitAsync(ct);
            try
            {
                // Encrypt while holding the write lock. EncryptAndAuthenticate assigns the anti-replay
                // sequence number, and the receiver rejects any packet whose number is not higher than the
                // last one. Encrypting before taking the lock let concurrent senders (screen frames, pongs,
                // shell output, key/mouse input) reach the wire out of order, and the receiver then dropped
                // the whole session as a "replay attack".
                // Header and payload in one write, so a small input packet is one TCP segment, not two.
                byte[] frame;
                if (sec != null) frame = sec.EncryptPacket(type, payload, 9);
                else
                {
                    frame = new byte[9 + payload.Length];
                    Buffer.BlockCopy(payload, 0, frame, 9, payload.Length);
                }
                Buffer.BlockCopy(MagicHeader, 0, frame, 0, 4);
                frame[4] = (byte)type;
                Buffer.BlockCopy(BitConverter.GetBytes(frame.Length - 9), 0, frame, 5, 4);

                await stream.WriteAsync(frame, 0, frame.Length, ct);
                await stream.FlushAsync(ct);
            }
            finally
            {
                writeLock.Release();
            }
        }

        /// <summary>
        /// The largest packet taken from a peer that has not signed in. The memory for a packet is set aside as soon as
        /// its header claims a size: strangers could otherwise make this PC reserve 64 MB per connection with 9 bytes.
        /// </summary>
        public const int MaxSignInPacket = 4096;

        public static async Task<KeyValuePair<PacketType, byte[]>?> ReadPacketAsync(Stream stream, CancellationToken ct, SecurityContext sec = null, int maxLength = 64 * 1024 * 1024)
        {
            byte[] header = new byte[9];
            int read = await ReadExactAsync(stream, header, 0, 9, ct);
            if (read < 9) return null;

            if (header[0] != MagicHeader[0] || header[1] != MagicHeader[1] ||
                header[2] != MagicHeader[2] || header[3] != MagicHeader[3])
            {
                throw new InvalidDataException("Invalid TurboRemote packet header.");
            }

            PacketType type = (PacketType)header[4];
            int length = BitConverter.ToInt32(header, 5);
            if (length < 0 || length > maxLength)
            {
                throw new InvalidDataException("Invalid packet length: " + length);
            }

            byte[] wirePayload = new byte[length];
            if (length > 0)
            {
                int payloadRead = await ReadExactAsync(stream, wirePayload, 0, length, ct);
                if (payloadRead < length) return null;
            }

            byte[] plainPayload = (sec != null) ? sec.VerifyAndDecrypt(type, wirePayload) : wirePayload;
            return new KeyValuePair<PacketType, byte[]>(type, plainPayload);
        }

        private static async Task<int> ReadExactAsync(Stream stream, byte[] buffer, int offset, int count, CancellationToken ct)
        {
            int total = 0;
            while (total < count)
            {
                int n = await stream.ReadAsync(buffer, offset + total, count - total, ct).ConfigureAwait(false);
                if (n <= 0) break;
                total += n;
            }
            return total;
        }
    }

    public static class NativeInputInjector
    {
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetCursorPos(int X, int Y);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern void mouse_event(uint dwFlags, int dx, int dy, int dwData, UIntPtr dwExtraInfo);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

        [DllImport("user32.dll")]
        private static extern uint MapVirtualKey(uint uCode, uint uMapType);

        [DllImport("user32.dll")]
        private static extern short GetKeyState(int nVirtKey);

        /// <summary>
        /// Stamped on every key the Host injects. A viewer running on the same PC (e.g. "Launch Both") ignores
        /// keys carrying it; otherwise each injected key was captured and sent back to the Host again, forever.
        /// </summary>
        public static readonly UIntPtr InjectedInputMarker = (UIntPtr)0x54524D54u;

        public static bool IsInjectedByTurboRemote(IntPtr extraInfo)
        {
            return unchecked((ulong)extraInfo.ToInt64()) == InjectedInputMarker.ToUInt64();
        }

        // Private on purpose: only call it through the input thread (see PostToInputThread).
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool BlockInput(bool fBlockIt);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint SetThreadExecutionState(uint esFlags);

        public const uint ES_CONTINUOUS = 0x80000000;
        public const uint ES_SYSTEM_REQUIRED = 0x00000001;
        public const uint ES_DISPLAY_REQUIRED = 0x00000002;

        private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
        private const uint MOUSEEVENTF_LEFTUP = 0x0004;
        private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
        private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
        private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
        private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
        private const uint MOUSEEVENTF_WHEEL = 0x0800;

        private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
        private const uint KEYEVENTF_KEYUP = 0x0002;

        // Every BlockInput call and every injected mouse/key event runs on ONE dedicated thread, in order.
        // Windows only lets the thread that called BlockInput(true) unblock input again, but session packets
        // are handled on arbitrary thread-pool threads, so "Unlock Input" (and the unlock when a viewer
        // disconnects) could silently fail and leave the host's physical keyboard and mouse locked.
        private static volatile BlockingCollection<Action> _inputQueue;
        private static readonly object _inputQueueInitLock = new object();

        private static void PostToInputThread(Action action)
        {
            BlockingCollection<Action> queue = _inputQueue;
            if (queue == null)
            {
                lock (_inputQueueInitLock)
                {
                    queue = _inputQueue;
                    if (queue == null)
                    {
                        BlockingCollection<Action> newQueue = new BlockingCollection<Action>();
                        Thread worker = new Thread(() =>
                        {
                            foreach (Action work in newQueue.GetConsumingEnumerable())
                            {
                                try { work(); } catch { }
                            }
                        });
                        worker.IsBackground = true;
                        worker.Name = "TurboRemote Input Injector";
                        worker.Start();
                        _inputQueue = newQueue;
                        queue = newQueue;
                    }
                }
            }
            queue.Add(action);
        }

        public static void PreventSystemSleep()
        {
            try
            {
                SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED | ES_DISPLAY_REQUIRED);
            }
            catch { }
        }

        public static bool IsRunningAsAdmin()
        {
            try
            {
                using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                {
                    WindowsPrincipal principal = new WindowsPrincipal(identity);
                    return principal.IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch
            {
                return false;
            }
        }

        private const string UacPolicyKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
        private const string SecureDesktopValueName = "PromptOnSecureDesktop";

        /// <summary>
        /// True when Windows draws UAC (admin) prompts on the SECURE DESKTOP - the Windows default. The secure
        /// desktop is a separate Winlogon-owned desktop that dims the screen. GDI screen capture
        /// (<see cref="FrameEncoder"/> uses CopyFromScreen/BitBlt) only sees the desktop its thread is on,
        /// and injected mouse/keyboard only reach that same interactive desktop - NEITHER can touch the secure
        /// desktop. So when a UAC prompt appears there, a remote viewer just sees a frozen/dimmed screen with no
        /// dialog and clicking does nothing. Turning this off makes UAC prompts appear on the normal interactive
        /// desktop instead, which IS captured and (from an elevated Host) IS controllable by the viewer.
        /// Any user can read this; writing it needs admin.
        /// </summary>
        public static bool IsUacPromptOnSecureDesktop()
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(UacPolicyKeyPath, false))
                {
                    if (key == null) return true;
                    object v = key.GetValue(SecureDesktopValueName);
                    return v == null || Convert.ToInt32(v) != 0; // value absent => Windows default is ON
                }
            }
            catch { return true; }
        }

        /// <summary>
        /// Moves UAC prompts between the secure desktop (<paramref name="onSecureDesktop"/> true) and the normal,
        /// remote-visible desktop (false). Writing this HKLM policy needs administrator rights, so only call it
        /// from an elevated Host. On success returns true and sets <paramref name="previousValue"/> to what was
        /// there before (1 = secure desktop, 0 = normal desktop, null = the value was absent) so the caller can
        /// restore it on exit. On failure (not admin, no access) returns false and changes nothing.
        /// </summary>
        public static bool TrySetUacPromptOnSecureDesktop(bool onSecureDesktop, out int? previousValue)
        {
            previousValue = null;
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(UacPolicyKeyPath, true))
                {
                    if (key == null) return false;
                    object prev = key.GetValue(SecureDesktopValueName);
                    previousValue = prev == null ? (int?)null : Convert.ToInt32(prev);
                    key.SetValue(SecureDesktopValueName, onSecureDesktop ? 1 : 0, RegistryValueKind.DWord);
                    return true;
                }
            }
            catch { return false; }
        }

        public static bool RestartAsAdmin(string arguments)
        {
            try
            {
                string exePath = Process.GetCurrentProcess().MainModule.FileName;
                ProcessStartInfo psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = arguments,
                    UseShellExecute = true,
                    Verb = "runas"
                };
                Process.Start(psi);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static bool InstallUnattendedAdminStartupTask(string port, string pin)
        {
            try
            {
                string exePath = Process.GetCurrentProcess().MainModule.FileName;
                string args = string.Format("/Create /F /RL HIGHEST /SC ONLOGON /TN \"TurboRemote_Unattended_Host\" /TR \"\\\"{0}\\\" --port {1} --pin {2}\"", exePath, port, pin);
                ProcessStartInfo psi = new ProcessStartInfo
                {
                    FileName = "schtasks.exe",
                    Arguments = args,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using (Process p = Process.Start(psi))
                {
                    p.WaitForExit(4000);
                    return p.ExitCode == 0;
                }
            }
            catch
            {
                return false;
            }
        }

        private const string UnattendedTaskName = "TurboRemote_Unattended_Host";

        /// <summary>Whether the sign-in task exists (any user can query; takes a moment, so call it off the UI thread).</summary>
        public static bool IsUnattendedStartupTaskInstalled()
        {
            return RunSchtasks("/Query /TN \"" + UnattendedTaskName + "\"") == 0;
        }

        /// <summary>Removes the sign-in task. Needs admin rights, like creating it.</summary>
        public static bool RemoveUnattendedStartupTask()
        {
            return RunSchtasks("/Delete /F /TN \"" + UnattendedTaskName + "\"") == 0;
        }

        private static int RunSchtasks(string arguments)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("schtasks.exe", arguments)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (Process p = Process.Start(psi))
                {
                    Task<string> o = p.StandardOutput.ReadToEndAsync();
                    Task<string> e = p.StandardError.ReadToEndAsync();
                    if (!p.WaitForExit(5000))
                    {
                        try { p.Kill(); } catch { }
                        return -1;
                    }
                    return p.ExitCode;
                }
            }
            catch
            {
                return -1;
            }
        }

        /// <summary>Queues a mouse event; <paramref name="onInjected"/> runs right after it was injected.</summary>
        public static void InjectMouse(MouseActionType action, float normX, float normY, int wheelDelta, int monitorIndex, Action onInjected = null)
        {
            PostToInputThread(() =>
            {
                InjectMouseNow(action, normX, normY, wheelDelta, monitorIndex);
                if (onInjected != null) onInjected();
            });
        }

        private static void InjectMouseNow(MouseActionType action, float normX, float normY, int wheelDelta, int monitorIndex)
        {
            try
            {
                // TurboRemote runs DPI-unaware, so SetCursorPos takes LOGICAL (DPI-virtualized) coordinates even
                // though frames are captured in physical pixels. Using the physical bounds here put every click
                // 1.25x / 1.5x too far right and down on a scaled display (and pinned it to the screen edge).
                Rectangle bounds = Displays.LogicalBounds(monitorIndex);

                if (float.IsNaN(normX) || normX < 0f) normX = 0f;
                if (normX > 1f) normX = 1f;
                if (float.IsNaN(normY) || normY < 0f) normY = 0f;
                if (normY > 1f) normY = 1f;

                // Clamp to the last pixel so x = 1.0 cannot land on the first column of the next monitor.
                int targetX = bounds.X + Math.Min(bounds.Width - 1, (int)Math.Round(normX * bounds.Width));
                int targetY = bounds.Y + Math.Min(bounds.Height - 1, (int)Math.Round(normY * bounds.Height));

                SetCursorPos(targetX, targetY);

                switch (action)
                {
                    case MouseActionType.LeftDown:
                        mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
                        break;
                    case MouseActionType.LeftUp:
                        mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
                        break;
                    case MouseActionType.RightDown:
                        mouse_event(MOUSEEVENTF_RIGHTDOWN, 0, 0, 0, UIntPtr.Zero);
                        break;
                    case MouseActionType.RightUp:
                        mouse_event(MOUSEEVENTF_RIGHTUP, 0, 0, 0, UIntPtr.Zero);
                        break;
                    case MouseActionType.MiddleDown:
                        mouse_event(MOUSEEVENTF_MIDDLEDOWN, 0, 0, 0, UIntPtr.Zero);
                        break;
                    case MouseActionType.MiddleUp:
                        mouse_event(MOUSEEVENTF_MIDDLEUP, 0, 0, 0, UIntPtr.Zero);
                        break;
                    case MouseActionType.Wheel:
                        mouse_event(MOUSEEVENTF_WHEEL, 0, 0, wheelDelta, UIntPtr.Zero);
                        break;
                }
            }
            catch { }
        }

        /// <summary>
        /// Queues a key event; <paramref name="onInjected"/> runs right after it was injected.
        /// <paramref name="scanCode"/> 0 and <paramref name="extended"/> null mean "not sent by the viewer"
        /// (older viewers send only the virtual key); both are then derived from the virtual key.
        /// </summary>
        public static void InjectKey(ushort virtualKeyCode, bool isKeyDown, byte scanCode, bool? extended, Action onInjected = null)
        {
            PostToInputThread(() =>
            {
                InjectKeyNow(virtualKeyCode, isKeyDown, scanCode, extended);
                if (onInjected != null) onInjected();
            });
        }

        private const byte VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12;
        private const byte VK_LSHIFT = 0xA0, VK_RSHIFT = 0xA1, VK_LCONTROL = 0xA2, VK_RCONTROL = 0xA3, VK_LMENU = 0xA4, VK_RMENU = 0xA5;
        private const byte VK_CAPITAL = 0x14, VK_NUMLOCK = 0x90, VK_SCROLL = 0x91;

        private static void InjectKeyNow(ushort virtualKeyCode, bool isKeyDown, byte scanCode = 0, bool? extended = null)
        {
            try
            {
                byte vk = (byte)(virtualKeyCode & 0xFF);
                bool isExtended = extended ?? IsExtendedKey(vk);

                // A viewer's window messages only say "Shift/Ctrl/Alt"; press the side it was pressed on, so
                // Right Alt stays AltGr and Right Ctrl stays Right Ctrl on the remote PC.
                switch (vk)
                {
                    case VK_SHIFT: vk = scanCode == 0x36 ? VK_RSHIFT : VK_LSHIFT; break;
                    case VK_CONTROL: vk = isExtended ? VK_RCONTROL : VK_LCONTROL; break;
                    case VK_MENU: vk = isExtended ? VK_RMENU : VK_LMENU; break;
                }

                // Scan code 0 left programs that read scan codes (games, terminals, some Java/Electron apps)
                // with no key at all.
                if (scanCode == 0) scanCode = (byte)MapVirtualKey(vk, 0 /* MAPVK_VK_TO_VSC */);

                uint flags = isKeyDown ? 0u : KEYEVENTF_KEYUP;
                if (isExtended) flags |= KEYEVENTF_EXTENDEDKEY;
                keybd_event(vk, scanCode, flags, InjectedInputMarker);
            }
            catch { }
        }

        private static bool IsExtendedKey(byte vk)
        {
            return vk == 0x21 || vk == 0x22 || vk == 0x23 || vk == 0x24 ||   // PgUp PgDn End Home
                   vk == 0x25 || vk == 0x26 || vk == 0x27 || vk == 0x28 ||   // arrows
                   vk == 0x2D || vk == 0x2E || vk == 0x5B || vk == 0x5C ||   // Ins Del LWin RWin
                   vk == 0x03 || vk == 0x2C || vk == 0x5D || vk == 0x6F ||   // Break PrtSc Apps Num/
                   vk == VK_NUMLOCK || vk == VK_RCONTROL || vk == VK_RMENU ||
                   (vk >= 0xA6 && vk <= 0xB7);                                // browser, media and launch keys
        }

        /// <summary>Makes Caps/Num/Scroll Lock on this PC match the viewer's, toggling only what differs.</summary>
        public static void SyncLockKeys(bool capsOn, bool numOn, bool scrollOn)
        {
            PostToInputThread(() =>
            {
                SyncOneLockKey(VK_CAPITAL, capsOn);
                SyncOneLockKey(VK_NUMLOCK, numOn);
                SyncOneLockKey(VK_SCROLL, scrollOn);
            });
        }

        private static void SyncOneLockKey(byte vk, bool wantOn)
        {
            bool isOn = (GetKeyState(vk) & 1) != 0;
            if (isOn == wantOn) return;
            InjectKeyNow(vk, true);
            InjectKeyNow(vk, false);
        }

        public static void SendSpecialCombo(string comboName)
        {
            PostToInputThread(() => SendSpecialComboNow(comboName));
        }

        private static void SendSpecialComboNow(string comboName)
        {
            switch (comboName)
            {
                case "WIN_D":
                    InjectKeyNow(0x5B, true);
                    InjectKeyNow(0x44, true);
                    InjectKeyNow(0x44, false);
                    InjectKeyNow(0x5B, false);
                    break;
                case "ALT_TAB":
                    InjectKeyNow(0x12, true);
                    InjectKeyNow(0x09, true);
                    InjectKeyNow(0x09, false);
                    InjectKeyNow(0x12, false);
                    break;
                case "TASK_MGR":
                    InjectKeyNow(0x11, true);
                    InjectKeyNow(0x10, true);
                    InjectKeyNow(0x1B, true);
                    InjectKeyNow(0x1B, false);
                    InjectKeyNow(0x10, false);
                    InjectKeyNow(0x11, false);
                    break;
                case "ALT_F4":
                    InjectKeyNow(0x12, true);
                    InjectKeyNow(0x73, true);
                    InjectKeyNow(0x73, false);
                    InjectKeyNow(0x12, false);
                    break;
                case "WIN_R":
                    InjectKeyNow(0x5B, true);
                    InjectKeyNow(0x52, true);
                    InjectKeyNow(0x52, false);
                    InjectKeyNow(0x5B, false);
                    break;
                case "LOCK_INPUT_ON":
                    BlockInput(true);
                    break;
                case "LOCK_INPUT_OFF":
                    BlockInput(false);
                    break;
            }
        }
    }

    /// <summary>Ways to reach the Host, best first. The race prefers an earlier one when several answer.</summary>
    public enum RouteKind { Lan, Direct, Peer, Tailscale, Relay }

    /// <summary>The viewer's "Route" list.</summary>
    public enum RoutePreference { Auto, Direct, Tailscale, Relay }

    public class EndpointCandidate
    {
        /// <summary>Name, address, or a whole "wss://..." address.</summary>
        public string Host;
        public int Port;
        public string RouteLabel;
        public RouteKind Kind;
        /// <summary>Opens this route; null means a TCP connection to Host:Port.</summary>
        public Func<CancellationToken, Task<TurboLink>> Dialer;
        /// <summary>Time allowed for this attempt; 0 for the usual.</summary>
        public int WindowMs;
    }

    public static class SmartRouteEngine
    {
        public const int DiscoveryUdpPort = 9878;
        private const int CloudLookupTimeoutMs = 8000;

        private const int CloudKdfIterations = 100000;
        private const string TicketPrefix = "TRBO_TICKET_V2:";

        /// <summary>
        /// Derives the ntfy topic URL and the ticket encryption secret from Host ID + access key. V1 used one
        /// plain SHA-256 for the topic, so whoever saw the topic name (ntfy.sh itself, a log) could test billions
        /// of keys a second offline. PBKDF2 salted with the Host ID makes every guess cost 100,000 rounds.
        /// </summary>
        public static void DeriveCloudDirectory(string roomCode, string pin, out string topicUrl, out string ticketSecret)
        {
            string id = roomCode.Trim().ToUpperInvariant();
            string cacheKey = id + "\n" + pin.Trim();
            byte[] block;
            lock (_derivedDirectories)
            {
                _derivedDirectories.TryGetValue(cacheKey, out block);
            }
            if (block == null)
            {
                // A third of a second each time: a reconnect loop needs the same answer every few seconds.
                byte[] salt = Encoding.UTF8.GetBytes("TURBOREMOTE_CLOUD_DIRECTORY_V2::" + id);
                block = NativeCrypto.Pbkdf2Sha256(pin.Trim(), salt, CloudKdfIterations, 32);
                lock (_derivedDirectories)
                {
                    if (_derivedDirectories.Count >= 64) _derivedDirectories.Clear();
                    _derivedDirectories[cacheKey] = block;
                }
            }
            // The topic is public to ntfy.sh; the other half never leaves this PC.
            topicUrl = TurboPaths.CloudDirectoryUrl + "trbo2_" + ToHex(block, 0, 16);
            ticketSecret = ToHex(block, 16, 16);
        }

        private static readonly Dictionary<string, byte[]> _derivedDirectories = new Dictionary<string, byte[]>();

        // What each topic's last lookup found (or null), and when. Reconnect attempts reuse it for a moment: ntfy.sh
        // limits the requests of each public IP, and an office's Hosts and viewers may share one.
        private sealed class RecentLookup { public string Ticket; public long AtMs; }
        private static readonly Dictionary<string, RecentLookup> _recentLookups = new Dictionary<string, RecentLookup>();
        private static readonly Stopwatch _lookupClock = Stopwatch.StartNew();
        private const int LookupReuseMs = 12000;

        private static string ToHex(byte[] bytes, int offset, int count)
        {
            StringBuilder hex = new StringBuilder(count * 2);
            for (int i = offset; i < offset + count; i++) hex.Append(bytes[i].ToString("x2"));
            return hex.ToString();
        }

        // The note keys depend only on the secret, so they are derived once and not for every line of the directory.
        private static readonly Dictionary<string, byte[]> _noteKeys = new Dictionary<string, byte[]>();

        private static SecurityContext NoteContext(string ticketSecret)
        {
            byte[] keys;
            lock (_noteKeys) _noteKeys.TryGetValue(ticketSecret, out keys);
            if (keys == null)
            {
                keys = SecurityContext.DeriveKeys(ticketSecret, Encoding.UTF8.GetBytes("TRBO_CLOUD_SALT!"), Encoding.UTF8.GetBytes("TRBO_CLOUD_CHAL!"));
                lock (_noteKeys)
                {
                    if (_noteKeys.Count >= 64) _noteKeys.Clear();
                    _noteKeys[ticketSecret] = keys;
                }
            }
            return new SecurityContext(keys, true);
        }

        /// <summary>A note for the cloud directory. <paramref name="kind"/> keeps one sort of note from passing as another.</summary>
        internal static string SealForCloud(PacketType kind, string plain, string ticketSecret)
        {
            using (SecurityContext sec = NoteContext(ticketSecret)) return Convert.ToBase64String(sec.EncryptAndAuthenticate(kind, Encoding.UTF8.GetBytes(plain)));
        }

        /// <summary>Throws when the note was not sealed with this secret.</summary>
        internal static string OpenFromCloud(PacketType kind, string sealedNote, string ticketSecret)
        {
            using (SecurityContext sec = NoteContext(ticketSecret)) return Encoding.UTF8.GetString(sec.VerifyAndDecrypt(kind, Convert.FromBase64String(sealedNote)));
        }

        public static string EncryptTicketForCloud(string plainTicket, string ticketSecret)
        {
            return TicketPrefix + SealForCloud(PacketType.AuthChallenge, plainTicket, ticketSecret);
        }

        public static string DecryptTicketFromCloud(string line, string ticketSecret)
        {
            int idx = line.IndexOf(TicketPrefix);
            if (idx < 0) return null;
            string b64 = line.Substring(idx + TicketPrefix.Length).Trim();
            int quoteIdx = b64.IndexOf('"');
            if (quoteIdx > 0) b64 = b64.Substring(0, quoteIdx);
            return OpenFromCloud(PacketType.AuthChallenge, b64, ticketSecret);
        }

        /// <summary>Returns null on success, otherwise why the publish failed. Never takes longer than its time limits.</summary>
        public static Task<string> PublishHostTicketToCloudAsync(string roomCode, string pin, string ticket)
        {
            return Task.Run(() =>
            {
                try
                {
                    // Callers already refuse weak keys; this is the last line before the endpoints leave the PC.
                    string weakness = AccessKeyStore.WhyTooWeakForInternet(pin);
                    if (weakness != null) return "the access key is too weak to publish (" + weakness + ")";

                    string url, ticketSecret;
                    DeriveCloudDirectory(roomCode, pin, out url, out ticketSecret);
                    // The blocking calls on purpose: .NET Framework's asynchronous ones ignore the time limits, and a
                    // network that drops in the middle of the request would leave it waiting for ever.
                    Http.Send("POST", url, EncryptTicketForCloud(ticket, ticketSecret), null, null, 10000);
                    return null;
                }
                catch (WebException wex)
                {
                    HttpWebResponse httpResp = wex.Response as HttpWebResponse;
                    if (httpResp != null && (int)httpResp.StatusCode == 429)
                        return "ntfy.sh daily message limit reached for this public IP (HTTP 429)";
                    return Http.Explain(wex);
                }
                catch (Exception ex)
                {
                    return ex.Message;
                }
            });
        }

        /// <summary>
        /// The Host's latest ticket from the cloud directory, or null. With <paramref name="reuseRecent"/> (reconnect
        /// attempts) a lookup of the same Host from the last 12 s is reused instead of polling again.
        /// </summary>
        public static Task<string> ResolveHostTicketFromCloudAsync(string roomCode, string pin, bool reuseRecent = false)
        {
            return Task.Run(() =>
            {
                // A Host never publishes under a weak key, so there is nothing to find.
                if (AccessKeyStore.WhyTooWeakForInternet(pin) != null) return (string)null;

                string topicUrl, ticketSecret;
                DeriveCloudDirectory(roomCode, pin, out topicUrl, out ticketSecret);
                if (reuseRecent)
                {
                    lock (_recentLookups)
                    {
                        RecentLookup recent;
                        if (_recentLookups.TryGetValue(topicUrl, out recent) && _lookupClock.ElapsedMilliseconds - recent.AtMs < LookupReuseMs)
                            return recent.Ticket;
                    }
                }

                string ticket = PollTicket(topicUrl, ticketSecret);
                lock (_recentLookups)
                {
                    if (_recentLookups.Count >= 64) _recentLookups.Clear();
                    _recentLookups[topicUrl] = new RecentLookup { Ticket = ticket, AtMs = _lookupClock.ElapsedMilliseconds };
                }
                return ticket;
            });
        }

        /// <summary>
        /// For a Connect click. ntfy.sh shows a new note only after a second or two, so a Host that has just started (or
        /// has just moved to another network) is looked for a second time.
        /// </summary>
        private static async Task<string> LookUpPatientlyAsync(string id, string pin)
        {
            string ticket = await ResolveHostTicketFromCloudAsync(id, pin).ConfigureAwait(false);
            if (ticket != null || AccessKeyStore.WhyTooWeakForInternet(pin) != null) return ticket;
            await Task.Delay(1800).ConfigureAwait(false);
            return await ResolveHostTicketFromCloudAsync(id, pin).ConfigureAwait(false);
        }

        private static string PollTicket(string topicUrl, string ticketSecret)
        {
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                string url = topicUrl + "/raw?poll=1&since=12h";

                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "GET";
                // DNS + TCP + TLS + the poll took ~0.7 s even on a fast link; 2 s was too tight for slow ones.
                req.Timeout = CloudLookupTimeoutMs;
                req.ReadWriteTimeout = CloudLookupTimeoutMs;
                using (WebResponse resp = req.GetResponse())
                using (StreamReader sr = new StreamReader(resp.GetResponseStream()))
                {
                    string all = sr.ReadToEnd();
                    string[] lines = all.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    for (int i = lines.Length - 1; i >= 0; i--)
                    {
                        try
                        {
                            string decrypted = DecryptTicketFromCloud(lines[i], ticketSecret);
                            if (!string.IsNullOrWhiteSpace(decrypted))
                            {
                                return decrypted;
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }
            return null;
        }

        public static List<string> GetRawHostIps()
        {
            List<string> rawIps = new List<string>();
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                    IPInterfaceProperties props = ni.GetIPProperties();
                    foreach (UnicastIPAddressInformation addr in props.UnicastAddresses)
                    {
                        if (addr.Address.AddressFamily == AddressFamily.InterNetwork)
                        {
                            rawIps.Add(addr.Address.ToString());
                        }
                    }
                }
            }
            catch { }
            return rawIps;
        }

        /// <summary>
        /// Everything a viewer can try, best first: this PC's own addresses, then <paramref name="more"/> (an opened
        /// router port, "p2p://..." addresses), then tunnels. Older viewers skip what they do not understand.
        /// </summary>
        public static string BuildSmartConnectTicket(int tcpPort, string publicTunnelHostPort = "", IEnumerable<string> more = null)
        {
            List<string> endpoints = new List<string>();
            foreach (string ip in GetRawHostIps())
            {
                if (!ip.StartsWith("169.254.")) endpoints.Add(ip + ":" + tcpPort);
            }
            foreach (IPAddress v6 in LocalAddresses.PublicIPv6()) endpoints.Add("[" + v6 + "]:" + tcpPort);
            if (more != null) endpoints.AddRange(more.Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => m.Trim()));
            if (!string.IsNullOrWhiteSpace(publicTunnelHostPort))
            {
                endpoints.Add(publicTunnelHostPort.Trim());
            }
            if (endpoints.Count == 0)
            {
                endpoints.Add("127.0.0.1:" + tcpPort);
            }
            return string.Join(",", endpoints.Distinct());
        }

        private const int SIO_UDP_CONNRESET = unchecked((int)0x9800000C);

        public static void StartLanBeaconResponder(Func<int> getTcpPort, CancellationToken ct)
        {
            Task.Run(async () =>
            {
                try
                {
                    using (UdpClient udp = new UdpClient(DiscoveryUdpPort))
                    // ReceiveAsync ignores the token, so close the socket on cancel. Otherwise a stopped server
                    // kept answering discovery probes (with its old port) and held UDP 9878, so the beacon of
                    // the next "Start Host Server" could not bind and LAN AUTO discovery stopped working.
                    using (ct.Register(() => { try { udp.Close(); } catch { } }))
                    {
                        // Windows reports an ICMP "port unreachable" (from a viewer that already stopped
                        // listening) as an error on the NEXT receive, which used to kill the responder for good.
                        try { udp.Client.IOControl(SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null); } catch { }

                        while (!ct.IsCancellationRequested)
                        {
                            UdpReceiveResult res;
                            try
                            {
                                res = await udp.ReceiveAsync();
                            }
                            catch (SocketException)
                            {
                                res = default(UdpReceiveResult); // transient per-datagram error
                            }
                            if (res.Buffer == null)
                            {
                                await Task.Delay(50, ct); // back off; throws (and exits) once cancelled
                                continue;
                            }

                            string msg = Encoding.UTF8.GetString(res.Buffer);
                            if (msg == "TRBO_DISCOVER")
                            {
                                string reply = "TRBO_HOST|" + Environment.MachineName + "|" + getTcpPort();
                                byte[] replyBytes = Encoding.UTF8.GetBytes(reply);
                                try
                                {
                                    await udp.SendAsync(replyBytes, replyBytes.Length, res.RemoteEndPoint);
                                }
                                catch (SocketException) { }
                            }
                        }
                    }
                }
                catch { } // port 9878 already in use, or socket closed because the server stopped
            }, ct);
        }

        /// <summary>
        /// Asks every network this PC is on (not only Windows' first choice, which with a VPN is often the VPN).
        /// <paramref name="onFound"/> gets each Host the moment it answers, usually within a few milliseconds.
        /// </summary>
        public static async Task<List<EndpointCandidate>> DiscoverLanHostsAsync(int timeoutMs = 450, Action<EndpointCandidate> onFound = null)
        {
            List<EndpointCandidate> found = new List<EndpointCandidate>();
            List<UdpClient> sockets = new List<UdpClient>();
            try
            {
                byte[] probe = Encoding.UTF8.GetBytes("TRBO_DISCOVER");
                List<Task> readers = new List<Task>();
                List<IPAddress> from = LocalAddresses.PrivateIPv4();
                from.Add(IPAddress.Any);
                foreach (IPAddress local in from)
                {
                    UdpClient udp = null;
                    try
                    {
                        udp = new UdpClient(new IPEndPoint(local, 0)) { EnableBroadcast = true };
                        sockets.Add(udp);
                        udp.Client.IOControl(SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null);
                        // A Host on this very PC, also without any network.
                        if (local.Equals(IPAddress.Any)) udp.Send(probe, probe.Length, new IPEndPoint(IPAddress.Loopback, DiscoveryUdpPort));
                        udp.Send(probe, probe.Length, new IPEndPoint(IPAddress.Broadcast, DiscoveryUdpPort));
                    }
                    catch (SocketException) { }
                    if (udp != null) readers.Add(ReadBeaconsAsync(udp, found, onFound));
                }
                await Task.WhenAny(Task.WhenAll(readers), Task.Delay(timeoutMs)).ConfigureAwait(false);
            }
            catch { }
            finally
            {
                foreach (UdpClient u in sockets) { try { u.Close(); } catch { } }
            }
            lock (found) return new List<EndpointCandidate>(found);
        }

        private static async Task ReadBeaconsAsync(UdpClient udp, List<EndpointCandidate> found, Action<EndpointCandidate> onFound)
        {
            try
            {
                while (true)
                {
                    UdpReceiveResult answer = await udp.ReceiveAsync().ConfigureAwait(false);
                    string text = Encoding.UTF8.GetString(answer.Buffer);
                    if (!text.StartsWith("TRBO_HOST|")) continue;
                    string[] parts = text.Split('|');
                    int port;
                    // One malformed reply must not abort discovery of the other hosts.
                    if (parts.Length < 3 || !int.TryParse(parts[2], out port) || port < 1 || port > 65535) port = 9876;
                    EndpointCandidate c = new EndpointCandidate
                    {
                        Host = answer.RemoteEndPoint.Address.ToString(),
                        Port = port,
                        Kind = RouteKind.Lan,
                        RouteLabel = "Auto-Discovered Local LAN (" + parts[1] + ")"
                    };
                    lock (found)
                    {
                        if (found.Any(f => f.Host == c.Host && f.Port == c.Port)) continue;
                        found.Add(c);
                    }
                    if (onFound != null) onFound(c);
                }
            }
            catch { } // closed when the time is up
        }

        public static List<EndpointCandidate> ParseCandidates(string hostInput, int defaultPort)
        {
            List<EndpointCandidate> list = new List<EndpointCandidate>();
            if (string.IsNullOrWhiteSpace(hostInput)) return list;

            string[] tokens = hostInput.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string rawToken in tokens)
            {
                string clean = rawToken.Trim();
                if (clean.Equals("AUTO", StringComparison.OrdinalIgnoreCase)) continue;
                if (clean.StartsWith(PeerDialer.Scheme, StringComparison.OrdinalIgnoreCase)) continue; // see ParsePeerEndPoints

                string web = WebSocketAddress(clean);
                if (web != null)
                {
                    list.Add(WebCandidate(web));
                    continue;
                }
                clean = clean.Replace("tcp://", "").Replace("http://", "").TrimEnd('/');

                string host = clean;
                int port = defaultPort;
                int colonIdx = clean.LastIndexOf(':');
                IPAddress literal;
                if (clean.Count(c => c == ':') > 1 && !clean.StartsWith("[") && IPAddress.TryParse(clean, out literal))
                {
                    host = literal.ToString(); // an IPv6 address typed without brackets has no port
                }
                else if (colonIdx > 0 && colonIdx < clean.Length - 1)
                {
                    int parsedPort;
                    if (int.TryParse(clean.Substring(colonIdx + 1), out parsedPort) && parsedPort > 0 && parsedPort < 65536)
                    {
                        host = clean.Substring(0, colonIdx);
                        port = parsedPort;
                    }
                }
                if (host.StartsWith("[") && host.EndsWith("]")) host = host.Substring(1, host.Length - 2);
                if (host.Length == 0) continue;

                list.Add(new EndpointCandidate { Host = host, Port = port, RouteLabel = ClassifyRoute(host), Kind = KindOf(host) });
            }
            return list;
        }

        /// <summary>The "p2p://address:port" entries of a Host's ticket.</summary>
        public static List<IPEndPoint> ParsePeerEndPoints(string ticket)
        {
            List<IPEndPoint> list = new List<IPEndPoint>();
            foreach (string token in (ticket ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!token.StartsWith(PeerDialer.Scheme, StringComparison.OrdinalIgnoreCase)) continue;
                IPEndPoint ep = NetAddress.ParseEndPoint(token.Substring(PeerDialer.Scheme.Length));
                if (ep != null && !list.Contains(ep) && list.Count < 8) list.Add(ep);
            }
            return list;
        }

        /// <summary>"wss://..." for addresses that are reached as a web socket; null for all others.</summary>
        private static string WebSocketAddress(string token)
        {
            string t = token.ToLowerInvariant();
            if (t.StartsWith("wss://") || t.StartsWith("ws://")) return token;
            if (t.StartsWith("https://")) return "wss://" + token.Substring(8);
            string bare = t.StartsWith("http://") ? t.Substring(7) : t;
            return bare.TrimEnd('/').EndsWith(".trycloudflare.com") ? "wss://" + bare : null;
        }

        private static EndpointCandidate WebCandidate(string address)
        {
            return new EndpointCandidate
            {
                Host = address.TrimEnd('/'),
                Port = address.StartsWith("ws://", StringComparison.OrdinalIgnoreCase) ? 80 : 443,
                Kind = RouteKind.Relay,
                RouteLabel = "Web tunnel (domain)",
                Dialer = ct => WebSocketClientLink.ConnectAsync(address, ct),
                WindowMs = 10000
            };
        }

        public static string ClassifyRoute(string host)
        {
            switch (KindOf(host))
            {
                case RouteKind.Relay: return "Public tunnel";
                case RouteKind.Tailscale: return "Tailscale (permanent)";
                case RouteKind.Lan:
                    IPAddress ip;
                    bool loopback = host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || (IPAddress.TryParse(host, out ip) && IPAddress.IsLoopback(ip));
                    return loopback ? "Localhost Loopback" : "Direct Local LAN";
                default: return "Direct Internet";
            }
        }

        /// <summary>The route an address stands for. A bare name counts as LAN until it is connected (see DialAsync).</summary>
        public static RouteKind KindOf(string host)
        {
            if (string.IsNullOrEmpty(host)) return RouteKind.Lan;
            if (IsPublicTunnelHost(host) || (host.StartsWith("ws", StringComparison.OrdinalIgnoreCase) && host.Contains("://"))) return RouteKind.Relay;
            if (host.EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase)) return RouteKind.Tailscale;
            IPAddress ip;
            if (!IPAddress.TryParse(host, out ip)) return host.IndexOf('.') > 0 ? RouteKind.Direct : RouteKind.Lan;
            ip = NetAddress.Normalize(ip);
            if (IPAddress.IsLoopback(ip) || NetAddress.IsPrivate(ip))
            {
                // Tailscale's own IPv6 range, fd7a:115c:a1e0::/48, lies within the private one.
                byte[] b = ip.GetAddressBytes();
                return b.Length == 16 && b[0] == 0xFD && b[1] == 0x7A && b[2] == 0x11 && b[3] == 0x5C && b[4] == 0xA1 && b[5] == 0xE0 ? RouteKind.Tailscale : RouteKind.Lan;
            }
            return NetAddress.IsSharedRange(ip) ? RouteKind.Tailscale : RouteKind.Direct;
        }

        /// <summary>The free pinggy tunnel: reachable from anywhere, but cut and given a new address every hour.</summary>
        public static bool IsPublicTunnelHost(string host)
        {
            if (string.IsNullOrEmpty(host)) return false;
            string h = host.ToLowerInvariant();
            return h.EndsWith(".pinggy.link") || h.EndsWith(".pinggy-free.link") || h.EndsWith(".pinggy.io");
        }

        public static bool IsAllowed(RouteKind kind, RoutePreference preference)
        {
            switch (preference)
            {
                case RoutePreference.Direct: return kind == RouteKind.Lan || kind == RouteKind.Direct || kind == RouteKind.Peer;
                case RoutePreference.Tailscale: return kind == RouteKind.Tailscale;
                case RoutePreference.Relay: return kind == RouteKind.Relay;
                default: return true;
            }
        }

        private static async Task<TurboLink> DialAsync(EndpointCandidate c, RoutePreference preference, CancellationToken token)
        {
            if (c.Dialer != null) return await c.Dialer(token).ConfigureAwait(false);
            IPAddress literal;
            TcpTurboLink link = new TcpTurboLink(await DialTcpAsync(c.Host, c.Port, preference, token).ConfigureAwait(false));
            IPAddress reached = link.RemoteEndPoint != null ? link.RemoteEndPoint.Address : null;
            if (reached != null && !IPAddress.TryParse(c.Host, out literal) && !IsPublicTunnelHost(c.Host))
            {
                // A name (Host ID, MagicDNS name, domain) says nothing about the route: go by the address it reached.
                c.Kind = KindOf(reached.ToString());
                c.RouteLabel = ClassifyRoute(reached.ToString());
            }
            return link;
        }

        /// <summary>
        /// Connects to whichever address of <paramref name="host"/> answers first. A domain can have an IPv6 and an
        /// IPv4 address of which only one works from here; the next one starts 150 ms after the last, not after its
        /// time limit.
        /// </summary>
        private static async Task<TcpClient> DialTcpAsync(string host, int port, RoutePreference preference, CancellationToken token)
        {
            List<IPAddress> addresses = new List<IPAddress>();
            IPAddress literal;
            if (IPAddress.TryParse(host, out literal)) addresses.Add(literal);
            else
            {
                Task<IPAddress[]> dns = Dns.GetHostAddressesAsync(host);
                if (await Task.WhenAny(dns, Task.Delay(Timeout.Infinite, token)).ConfigureAwait(false) != dns)
                {
                    Task ignored = dns.ContinueWith(t => { Exception seen = t.Exception; }, TaskScheduler.Default);
                    throw new OperationCanceledException(token);
                }
                IPAddress[] all = await dns.ConfigureAwait(false); // a SocketException here means: no such name
                // A Host ID often has a LAN and a Tailscale address: keep to the route the user chose.
                IPAddress[] usable = all.Where(a => IPAddress.IsLoopback(a) || IsAllowed(KindOf(a.ToString()), preference)).ToArray();
                if (usable.Length == 0 && all.Length > 0)
                    throw new IOException(host + " can only be reached over this route: " + ClassifyRoute(all[0].ToString()) + ". Set 'Route' to Auto to use it.");
                all = usable;
                // Alternating, IPv6 first: never two dead ones of a kind in front of a working one.
                Queue<IPAddress> v6 = new Queue<IPAddress>(all.Where(a => a.AddressFamily == AddressFamily.InterNetworkV6 && Socket.OSSupportsIPv6));
                Queue<IPAddress> v4 = new Queue<IPAddress>(all.Where(a => a.AddressFamily == AddressFamily.InterNetwork));
                while ((v6.Count > 0 || v4.Count > 0) && addresses.Count < 6)
                {
                    if (v6.Count > 0) addresses.Add(v6.Dequeue());
                    if (v4.Count > 0) addresses.Add(v4.Dequeue());
                }
            }
            if (addresses.Count == 0) throw new SocketException((int)SocketError.HostNotFound);

            using (CancellationTokenSource others = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                List<Task<TcpClient>> dials = new List<Task<TcpClient>>();
                Exception error = null;
                int next = 0;
                try
                {
                    while (next < addresses.Count || dials.Count > 0)
                    {
                        if (next < addresses.Count) dials.Add(DialOneAsync(addresses[next++], port, others.Token));
                        while (dials.Count > 0)
                        {
                            Task stagger = Task.Delay(next < addresses.Count ? 150 : Timeout.Infinite, others.Token);
                            Task done = await Task.WhenAny(dials.Cast<Task>().Concat(new[] { stagger })).ConfigureAwait(false);
                            token.ThrowIfCancellationRequested();
                            if (done == stagger) break; // start the next address beside the ones still trying
                            Task<TcpClient> dial = (Task<TcpClient>)done;
                            dials.Remove(dial);
                            if (dial.Status == TaskStatus.RanToCompletion) return dial.Result;
                            error = dial.Exception != null ? dial.Exception.InnerException : new OperationCanceledException(token);
                            if (next < addresses.Count) break;
                        }
                    }
                }
                finally
                {
                    others.Cancel();
                    foreach (Task<TcpClient> late in dials)
                    {
                        Task ignored = late.ContinueWith(t => { if (t.Status == TaskStatus.RanToCompletion) t.Result.Close(); else { Exception seen = t.Exception; } }, TaskScheduler.Default);
                    }
                }
                throw error ?? new SocketException((int)SocketError.HostUnreachable);
            }
        }

        private static async Task<TcpClient> DialOneAsync(IPAddress address, int port, CancellationToken token)
        {
            TcpClient tcp = new TcpClient(address.AddressFamily);
            tcp.NoDelay = true;
            try
            {
                using (token.Register(() => { try { tcp.Close(); } catch { } }))
                {
                    await tcp.ConnectAsync(address, port).ConfigureAwait(false);
                }
                if (token.IsCancellationRequested || !tcp.Connected) throw new OperationCanceledException(token);
                return tcp;
            }
            catch
            {
                try { tcp.Close(); } catch { }
                throw;
            }
        }

        /// <summary>A Host ID (machine name) rather than an IP, address, "AUTO" or list.</summary>
        public static bool LooksLikeHostId(string token)
        {
            return !string.IsNullOrEmpty(token) && !token.Equals("AUTO", StringComparison.OrdinalIgnoreCase) &&
                   !token.Contains(".") && !token.Contains(":");
        }

        /// <summary>
        /// Names under which a Host may have published its addresses: a Host ID, or the Host's own domain. Tailscale
        /// and tunnel names are complete addresses by themselves.
        /// </summary>
        public static string DirectoryName(string token)
        {
            string t = (token ?? "").Trim().TrimStart('@');
            if (LooksLikeHostId(t)) return t;
            string domain = DomainUpdater.CleanDomain(t);
            if (domain == null || domain.EndsWith(".ts.net") || domain.EndsWith(".trycloudflare.com") || IsPublicTunnelHost(domain)) return null;
            return domain;
        }

        /// <summary>
        /// Connects to the Host by whatever the user typed (Host ID, domain, IP, address, or a comma-separated list).
        /// All direct ways start together: LAN, opened router port, IPv6, peer-to-peer and Tailscale. The best of
        /// those that answer wins, not simply the first. Tunnels through other companies' servers only join after
        /// 2.5 s without a direct connection.
        /// </summary>
        public static async Task<KeyValuePair<TurboLink, EndpointCandidate>> RaceFastestConnectionAsync(string hostInput, int defaultPort, string pin, CancellationToken ct,
            bool reuseRecentLookup = false, RoutePreference preference = RoutePreference.Auto)
        {
            string rawInput = hostInput != null ? hostInput.Trim() : "";
            bool isAuto = string.IsNullOrEmpty(rawInput) || rawInput.Equals("AUTO", StringComparison.OrdinalIgnoreCase);
            ConnectionRace race = new ConnectionRace((c, token) => DialAsync(c, preference, token), preference == RoutePreference.Relay ? 0 : 2500);
            race.WaitForBetter = true;
            race.Accepts = c => IsAllowed(c.Kind, preference) || (c.Dialer == null && c.Kind == RouteKind.Lan); // a bare name may lead anywhere

            // 1. Whatever the user typed.
            List<string> hostIds = isAuto ? new List<string>() : AddTypedCandidates(race, rawInput, defaultPort);

            // 2. LAN broadcast discovery. With Host IDs typed, only a LAN Host of that name is taken: any other
            //    TurboRemote PC on the LAN could otherwise answer first.
            Task lanTask = DiscoverLanHostsAsync(400, lan =>
            {
                bool wanted = isAuto || hostIds.Any(id => lan.RouteLabel.IndexOf("(" + id + ")", StringComparison.OrdinalIgnoreCase) >= 0);
                if (wanted) race.AddDirect(lan);
            });

            // 3. Cloud directory lookup for each Host ID or domain: its addresses race at once, its tunnels are held
            //    back, and its peer-to-peer address is dialled by "knocking" through the directory.
            List<Task> lookups = new List<Task> { lanTask };
            bool strongKey = AccessKeyStore.WhyTooWeakForInternet(pin) == null;
            foreach (string name in hostIds)
            {
                string id = name;
                Task<string> lookup = reuseRecentLookup ? ResolveHostTicketFromCloudAsync(id, pin, true) : LookUpPatientlyAsync(id, pin);
                lookups.Add(lookup.ContinueWith(t =>
                {
                    if (t.Status != TaskStatus.RanToCompletion || string.IsNullOrWhiteSpace(t.Result)) return;
                    foreach (EndpointCandidate cc in ParseCandidates(t.Result, defaultPort))
                    {
                        if (cc.Kind == RouteKind.Relay) race.AddTunnel(cc);
                        else race.AddDirect(cc);
                    }
                }, TaskScheduler.Default));
                if (!strongKey) continue; // such a Host publishes nothing and takes no knocks
                Task<List<IPEndPoint>> peerEndPoints = lookup.ContinueWith(
                    t => t.Status == TaskStatus.RanToCompletion ? ParsePeerEndPoints(t.Result) : null, TaskScheduler.Default);
                race.AddDirect(new EndpointCandidate
                {
                    Host = PeerDialer.Scheme + id,
                    Port = 0,
                    Kind = RouteKind.Peer,
                    RouteLabel = "Direct peer-to-peer",
                    WindowMs = 14000,
                    Dialer = async token =>
                    {
                        await Task.Delay(120, token).ConfigureAwait(false); // on the same LAN the race is over by now
                        return await PeerDialer.ConnectAsync(id, pin, peerEndPoints, 7000, token).ConfigureAwait(false);
                    }
                });
            }

            Task lookupsDone = Task.WhenAll(lookups).ContinueWith(t =>
            {
                if (race.CandidateCount == 0 && isAuto)
                {
                    race.AddDirect(new EndpointCandidate { Host = "127.0.0.1", Port = defaultPort, RouteLabel = "Localhost" });
                }
                race.NoMoreCandidates();
            }, TaskScheduler.Default);

            try
            {
                return await race.RunAsync(ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw new TimeoutException("Timed out connecting to " + rawInput + ":" + defaultPort + ". Make sure TurboRemote Host is running.");
            }
        }

        /// <summary>
        /// Adds what the user typed (Host ID, IP, address, or a list) to <paramref name="race"/> and returns the
        /// Host IDs among it, for the cloud directory lookup. A tunnel address typed alone was chosen on purpose and
        /// is dialled at once; in a list (a pasted ticket, or a reconnect's "typed,machineName") it is held back like
        /// any tunnel route, or it could beat Tailscale and put the session on the route that dies every hour.
        /// </summary>
        public static List<string> AddTypedCandidates(ConnectionRace race, string rawInput, int defaultPort)
        {
            List<string> hostIds = new List<string>();
            string[] tokens = (rawInput ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string token in tokens)
            {
                string clean = token.Trim().TrimStart('@');
                string name = DirectoryName(clean);
                if (name != null && !hostIds.Contains(name, StringComparer.OrdinalIgnoreCase)) hostIds.Add(name);
                foreach (EndpointCandidate c in ParseCandidates(clean, defaultPort))
                {
                    if (tokens.Length > 1 && c.Kind == RouteKind.Relay) race.AddTunnel(c);
                    else race.AddDirect(c);
                }
                // A domain can also be a web tunnel to the Host (Cloudflare Tunnel, a reverse proxy).
                if (name != null && name.IndexOf('.') > 0 && clean.IndexOf("://", StringComparison.Ordinal) < 0) race.AddTunnel(WebCandidate("wss://" + name));
            }
            return hostIds;
        }

    }

    /// <summary>
    /// Races connection attempts: direct candidates (LAN, router port, peer-to-peer, Tailscale, what the user typed)
    /// start at once; public tunnel candidates start only after <c>tunnelHoldBackMs</c> without a winner. Every
    /// attempt gets its own window, so a held-back tunnel is not starved on slow links. Candidates may be added while
    /// it runs. With <see cref="WaitForBetter"/>, a connection is kept for a moment while a better kind of route may
    /// still answer: a VPN often answers before the LAN has been found, and the session would stay on it for hours.
    /// </summary>
    public sealed class ConnectionRace
    {
        private const int BetterUntilMs = 450;       // since the start: LAN discovery has answered by then
        private const int BetterThanRelayMs = 1500;  // more for a relay, while a direct way is being opened

        private readonly Func<EndpointCandidate, CancellationToken, Task<TurboLink>> _dial;
        private readonly int _holdBackMs, _windowMs, _overallMs;
        private readonly object _lock = new object();
        private readonly HashSet<string> _seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly List<EndpointCandidate> _pendingDirect = new List<EndpointCandidate>();
        private readonly List<EndpointCandidate> _heldTunnels = new List<EndpointCandidate>();
        private readonly List<EndpointCandidate> _dialling = new List<EndpointCandidate>();
        private readonly TaskCompletionSource<KeyValuePair<TurboLink, EndpointCandidate>> _result =
            new TaskCompletionSource<KeyValuePair<TurboLink, EndpointCandidate>>(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Stopwatch _clock = new Stopwatch();
        private CancellationTokenSource _raceCts;
        private bool _running, _holdBackOver, _noMore, _done;
        private Exception _lastError;
        private TurboLink _best;                  // connected, waiting whether something better answers
        private EndpointCandidate _bestRoute;
        private long _bestUntilMs;

        public bool WaitForBetter;
        /// <summary>Candidates this refuses are left out (the viewer's choice of route).</summary>
        public Func<EndpointCandidate, bool> Accepts;

        public ConnectionRace(Func<EndpointCandidate, CancellationToken, Task<TurboLink>> dial,
                              int tunnelHoldBackMs = 2500, int candidateWindowMs = 6000, int overallTimeoutMs = 15000)
        {
            _dial = dial;
            _holdBackMs = tunnelHoldBackMs;
            _windowMs = candidateWindowMs;
            _overallMs = overallTimeoutMs;
        }

        public int CandidateCount { get { lock (_lock) { return _seen.Count; } } }

        public void AddDirect(EndpointCandidate c)
        {
            lock (_lock)
            {
                if (!IsNew(c)) return;
                if (_running) StartDial(c);
                else _pendingDirect.Add(c);
            }
        }

        public void AddTunnel(EndpointCandidate c)
        {
            lock (_lock)
            {
                if (!IsNew(c)) return;
                if (_running && _holdBackOver) StartDial(c);
                else _heldTunnels.Add(c);
            }
        }

        /// <summary>From now on the race fails as soon as every attempt has failed, instead of at the overall timeout.</summary>
        public void NoMoreCandidates()
        {
            lock (_lock) _noMore = true;
            Settle();
        }

        public async Task<KeyValuePair<TurboLink, EndpointCandidate>> RunAsync(CancellationToken ct)
        {
            CancellationToken raceToken;
            lock (_lock)
            {
                _raceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                raceToken = _raceCts.Token;
                _running = true;
                _clock.Start();
                foreach (EndpointCandidate c in _pendingDirect) StartDial(c);
                _pendingDirect.Clear();
            }
            Settle();

            Task holdBack = Task.Delay(_holdBackMs, raceToken).ContinueWith(t =>
            {
                if (t.IsCanceled) return;
                lock (_lock)
                {
                    _holdBackOver = true;
                    if (!_done)
                    {
                        foreach (EndpointCandidate c in _heldTunnels) StartDial(c);
                    }
                    _heldTunnels.Clear();
                }
                Settle();
            }, TaskScheduler.Default);

            Task overall = Task.Delay(_overallMs, raceToken).ContinueWith(t =>
            {
                if (t.IsCanceled) return;
                TurboLink link;
                EndpointCandidate route;
                lock (_lock)
                {
                    if (_done) return;
                    _done = true;
                    link = _best;
                    route = _bestRoute;
                    _best = null;
                }
                if (link != null) Finish(link, route);
                else _result.TrySetException(new TimeoutException("No route to the Host answered within " + (_overallMs / 1000) + " s."));
            }, TaskScheduler.Default);

            // Marked done inside the cancel itself: a route answering at that moment is then closed, not handed out.
            using (ct.Register(() =>
            {
                lock (_lock) { _done = true; }
                _result.TrySetCanceled();
            }))
            {
                try
                {
                    return await _result.Task.ConfigureAwait(false);
                }
                finally
                {
                    TurboLink spare;
                    lock (_lock) { _done = true; spare = _best; _best = null; }
                    if (spare != null) spare.Close();
                    _raceCts.Cancel(); // stops the timers and every attempt still running
                    // Unhooks the race from the caller's token: a reconnect loop runs one race per attempt on the
                    // same token, for as long as an outage lasts.
                    _raceCts.Dispose();
                }
            }
        }

        private bool IsNew(EndpointCandidate c)
        {
            if (c == null || _done || (Accepts != null && !Accepts(c))) return false;
            return _seen.Add(c.Host + ":" + c.Port);
        }

        /// <summary>Caller holds the lock.</summary>
        private void StartDial(EndpointCandidate c)
        {
            _dialling.Add(c);
            CancellationTokenSource dialCts = CancellationTokenSource.CreateLinkedTokenSource(_raceCts.Token);
            int window = c.WindowMs > 0 ? c.WindowMs : _windowMs;
            dialCts.CancelAfter(window);
            Task.Run(async () =>
            {
                TurboLink link = null;
                Exception error = null;
                try
                {
                    link = await _dial(c, dialCts.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    error = ex;
                }

                TurboLink unwanted = null;
                lock (_lock)
                {
                    _dialling.Remove(c);
                    if (link != null)
                    {
                        if (_done || (_best != null && _bestRoute.Kind <= c.Kind)) unwanted = link;
                        else
                        {
                            unwanted = _best;
                            _best = link;
                            _bestRoute = c;
                            long now = _clock.ElapsedMilliseconds;
                            _bestUntilMs = !WaitForBetter || c.Kind == RouteKind.Lan ? now
                                         : c.Kind == RouteKind.Relay ? now + BetterThanRelayMs : Math.Max(now, BetterUntilMs);
                        }
                    }
                    else
                    {
                        bool windowExpired = dialCts.IsCancellationRequested && !_done;
                        Exception failure = windowExpired
                            ? new TimeoutException(c.Host + ":" + c.Port + " did not answer within " + (window / 1000) + " s.")
                            : error;
                        // A failed peer-to-peer attempt says less than what an address the user typed had to say.
                        if (_lastError == null || c.Kind != RouteKind.Peer) _lastError = failure;
                    }
                }
                if (unwanted != null) unwanted.Close();
                Settle();
                dialCts.Dispose();
            });
        }

        /// <summary>Ends the race when its outcome is clear: a winner nothing can still beat, or nothing left to try.</summary>
        private void Settle()
        {
            TurboLink winner = null;
            EndpointCandidate route = null;
            Exception fail = null;
            long again = -1;
            lock (_lock)
            {
                if (_done || !_running) return;
                if (_best != null)
                {
                    long now = _clock.ElapsedMilliseconds;
                    bool betterPossible = (!_noMore && _bestRoute.Kind != RouteKind.Relay) || _dialling.Any(d => d.Kind < _bestRoute.Kind);
                    if (now < _bestUntilMs && betterPossible) again = _bestUntilMs - now;
                    else
                    {
                        _done = true;
                        winner = _best;
                        route = _bestRoute;
                        _best = null;
                    }
                }
                else
                {
                    if (!_noMore || _dialling.Count > 0 || _pendingDirect.Count > 0) return;
                    if (_heldTunnels.Count > 0 && !_holdBackOver) return; // they still get their turn
                    _done = true;
                    fail = _lastError ?? new SocketException((int)SocketError.HostNotFound);
                }
            }
            if (winner != null) Finish(winner, route);
            else if (fail != null) _result.TrySetException(fail);
            else if (again >= 0)
            {
                Task later = Task.Delay((int)again + 1).ContinueWith(t => Settle(), TaskScheduler.Default);
            }
        }

        /// <summary>TrySetResult fails when the race was cancelled meanwhile; nobody else would close this connection.</summary>
        private void Finish(TurboLink link, EndpointCandidate route)
        {
            if (!_result.TrySetResult(new KeyValuePair<TurboLink, EndpointCandidate>(link, route))) link.Close();
        }
    }

    public static class NetworkHelper
    {
        /// <summary>
        /// TCP keep-alive: the OS probes an idle connection after <paramref name="idleMs"/>, then every
        /// <paramref name="intervalMs"/>, so a dead path fails the socket instead of hanging it forever.
        /// </summary>
        public static void EnableKeepAlive(Socket s, int idleMs = 15000, int intervalMs = 5000)
        {
            try
            {
                s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                byte[] values = new byte[12];
                BitConverter.GetBytes(1u).CopyTo(values, 0);
                BitConverter.GetBytes((uint)idleMs).CopyTo(values, 4);
                BitConverter.GetBytes((uint)intervalMs).CopyTo(values, 8);
                s.IOControl(IOControlCode.KeepAliveValues, values, null);
            }
            catch { }
        }

        public static List<string> GetLocalIpAddresses()
        {
            List<string> ips = new List<string>();
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                    IPInterfaceProperties props = ni.GetIPProperties();
                    foreach (UnicastIPAddressInformation addr in props.UnicastAddresses)
                    {
                        if (addr.Address.AddressFamily == AddressFamily.InterNetwork)
                        {
                            string ip = addr.Address.ToString();
                            string label = (ni.Name.IndexOf("Tailscale", StringComparison.OrdinalIgnoreCase) >= 0 || ip.StartsWith("100."))
                                ? string.Format("{0} (Tailscale / Direct P2P WAN)", ip)
                                : string.Format("{0} ({1})", ip, ni.Name);
                            ips.Add(label);
                        }
                    }
                }
            }
            catch { }

            if (ips.Count == 0)
            {
                ips.Add("127.0.0.1 (Localhost)");
            }
            return ips;
        }

        /// <summary>
        /// Lets connections to <paramref name="port"/> in. Replaces the rule of an earlier start: each start used to
        /// add one more, and the one for UDP was made for TCP.
        /// </summary>
        public static bool EnsureFirewallRule(string ruleName, int port, string protocol)
        {
            RunNetsh("advfirewall firewall delete rule name=\"" + ruleName + "\"");
            return RunNetsh(string.Format("advfirewall firewall add rule name=\"{0}\" dir=in action=allow protocol={1} localport={2}", ruleName, protocol, port));
        }

        private static bool RunNetsh(string arguments)
        {
            try
            {
                using (Process proc = Process.Start(new ProcessStartInfo { FileName = "netsh", Arguments = arguments, UseShellExecute = false, CreateNoWindow = true }))
                {
                    return proc.WaitForExit(5000) && proc.ExitCode == 0;
                }
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// The pinggy.io SSH reverse tunnel that gives the Host a public Internet address.
    /// </summary>
    public static class PublicTunnel
    {
        /// <summary>Prefers the Windows OpenSSH client; falls back to whatever is on PATH. TURBOREMOTE_OPENSSH_DIR wins.</summary>
        public static string FindOpenSshTool(string exeName)
        {
            string custom = TurboPaths.OpenSshDir;
            if (custom != null) return Path.Combine(custom, exeName);
            try
            {
                string inbox = Path.Combine(Path.Combine(Environment.SystemDirectory, "OpenSSH"), exeName);
                if (File.Exists(inbox)) return inbox;
            }
            catch { }
            return exeName;
        }

        /// <summary>
        /// pinggy only offers publickey and password sign-in. Without a key, ssh.exe stopped at a password
        /// prompt that no one could see or answer, so the tunnel never opened. pinggy's free tier accepts
        /// any key, so make one of our own once and reuse it. Returns the private key path, or null.
        /// </summary>
        public static string EnsureTunnelKey(out string error)
        {
            error = null;
            string dir = TurboPaths.DataDir;
            string keyPath = Path.Combine(dir, "tunnel_ed25519");
            try
            {
                if (File.Exists(keyPath) && new FileInfo(keyPath).Length > 0) return keyPath;

                Directory.CreateDirectory(dir);
                // A half-written key from an earlier failed attempt would make ssh-keygen ask "Overwrite (y/n)?".
                try { File.Delete(keyPath); } catch { }
                try { File.Delete(keyPath + ".pub"); } catch { }

                ProcessStartInfo psi = new ProcessStartInfo
                {
                    FileName = FindOpenSshTool("ssh-keygen.exe"),
                    Arguments = string.Format("-q -t ed25519 -N \"\" -C TurboRemote-tunnel -f \"{0}\"", keyPath),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (Process proc = Process.Start(psi))
                {
                    proc.StandardInput.Close();
                    Task<string> stdout = proc.StandardOutput.ReadToEndAsync();
                    Task<string> stderr = proc.StandardError.ReadToEndAsync();
                    if (!proc.WaitForExit(15000))
                    {
                        try { proc.Kill(); } catch { }
                        error = "ssh-keygen.exe did not finish within 15 seconds.";
                        return null;
                    }
                    if (proc.ExitCode != 0 || !File.Exists(keyPath))
                    {
                        error = ("ssh-keygen.exe failed: " + stderr.Result + " " + stdout.Result).Trim();
                        return null;
                    }
                }
                return keyPath;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return null;
            }
        }

        public static string BuildSshArguments(int localPort, string keyPath)
        {
            // -T: no pseudo-terminal. With one, pinggy draws a full-screen UI made of escape codes and no
            //     newlines, so the address never reached the line-based output reader.
            // BatchMode: never wait on a prompt; fail fast and let the watchdog retry.
            // 127.0.0.1: "localhost" resolves to ::1 first, but the Host listens on IPv4 only.
            return string.Format(
                "-T -p 443 -R0:127.0.0.1:{0} -i \"{1}\" -o IdentitiesOnly=yes -o BatchMode=yes " +
                "-o StrictHostKeyChecking=no -o UserKnownHostsFile=NUL -o ConnectTimeout=15 " +
                "-o ServerAliveInterval=20 -o ServerAliveCountMax=3 -o ExitOnForwardFailure=yes tcp@a.pinggy.io",
                localPort, keyPath);
        }

        /// <summary>
        /// Returns "host:port" from a pinggy line such as "tcp://abcd-1-2-3-4.run.pinggy-free.link:35793",
        /// or null when the line holds no tunnel address.
        /// </summary>
        public static string TryParseEndpoint(string line)
        {
            if (string.IsNullOrEmpty(line)) return null;
            int idx = line.IndexOf("tcp://", StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return null;

            string rest = line.Substring(idx + 6);
            int end = 0;
            // Stop at the first character that cannot be part of host:port (space, escape code, box char).
            while (end < rest.Length && (char.IsLetterOrDigit(rest[end]) || rest[end] == '.' || rest[end] == '-' || rest[end] == ':')) end++;
            string endpoint = rest.Substring(0, end);

            int colon = endpoint.LastIndexOf(':');
            int port;
            if (colon <= 0 || !int.TryParse(endpoint.Substring(colon + 1), out port) || port < 1 || port > 65535) return null;
            return endpoint;
        }
    }

    /// <summary>
    /// Read-only pass-through that reports every chunk of bytes as it arrives. On a 2G link one large screen
    /// frame can take longer than the dead-link limit to arrive whole; bytes still arriving mean the link lives.
    /// </summary>
    public sealed class ActivityStream : Stream
    {
        private readonly Stream _inner;
        private readonly Action _onData;

        public ActivityStream(Stream inner, Action onData)
        {
            _inner = inner;
            _onData = onData;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = _inner.Read(buffer, offset, count);
            if (n > 0) _onData();
            return n;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            int n = await _inner.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
            if (n > 0) _onData();
            return n;
        }

        public override bool CanRead { get { return true; } }
        public override bool CanSeek { get { return false; } }
        public override bool CanWrite { get { return false; } }
        public override long Length { get { throw new NotSupportedException(); } }
        public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
        public override void SetLength(long value) { throw new NotSupportedException(); }
        public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
    }

    /// <summary>A different PC answered at the address a reconnect dialled.</summary>
    public sealed class WrongHostException : Exception
    {
        public WrongHostException(string message) : base(message) { }
    }

    /// <summary>The Host refused the sign-in (wrong key, locked out). Retrying would only trip the lockout.</summary>
    public sealed class AuthRefusedException : Exception
    {
        public AuthRefusedException(string message) : base(message) { }
    }

    public enum SessionEndReason { UserDisconnect, Cancelled, HostClosed, NetworkError, DeadLink, AuthRefused }

    /// <summary>When and whether the viewer redials a session that ended without the user asking.</summary>
    public static class ReconnectSchedule
    {
        /// <summary>Viewer side: a session with no packet at all for this long is dead (the Host pongs every second).</summary>
        public const int DeadLinkMs = 20000;

        /// <summary>Wait before attempt <paramref name="attempt"/> (1-based): 1, 2, 3, 5, then 5 s forever.</summary>
        public static int DelayBeforeAttemptMs(int attempt)
        {
            switch (attempt)
            {
                case 1: return 1000;
                case 2: return 2000;
                case 3: return 3000;
                default: return 5000;
            }
        }

        public static bool ShouldReconnect(SessionEndReason reason)
        {
            return reason == SessionEndReason.HostClosed || reason == SessionEndReason.NetworkError || reason == SessionEndReason.DeadLink;
        }
    }

    /// <summary>Per-user settings in settings.txt in <see cref="TurboPaths.DataDir"/>, one "key=value" per line.</summary>
    public static class TurboSettings
    {
        private static readonly object _lock = new object();

        /// <summary>Tests only: use this file instead of the per-user one.</summary>
        public static string FilePathOverride;

        public static string FilePath
        {
            get
            {
                if (!string.IsNullOrEmpty(FilePathOverride)) return FilePathOverride;
                return Path.Combine(TurboPaths.DataDir, "settings.txt");
            }
        }

        public static string Get(string key, string defaultValue)
        {
            lock (_lock)
            {
                string value;
                return ReadAll().TryGetValue(key, out value) ? value : defaultValue;
            }
        }

        public static void Set(string key, string value)
        {
            lock (_lock)
            {
                try
                {
                    Dictionary<string, string> all = ReadAll();
                    all[key] = value;
                    Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                    StringBuilder sb = new StringBuilder();
                    foreach (KeyValuePair<string, string> kv in all) sb.Append(kv.Key).Append('=').Append(kv.Value).Append("\r\n");
                    File.WriteAllText(FilePath, sb.ToString());
                }
                catch { }
            }
        }

        private static Dictionary<string, string> ReadAll()
        {
            Dictionary<string, string> all = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!File.Exists(FilePath)) return all;
                foreach (string line in File.ReadAllLines(FilePath))
                {
                    int eq = line.IndexOf('=');
                    if (eq > 0) all[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
                }
            }
            catch { }
            return all;
        }
    }

    /// <summary>
    /// Decides whether the Host's public pinggy tunnel should be open. "on"/"off" are fixed; "auto" keeps it off
    /// while Tailscale runs (the permanent route), and opens it when Tailscale is missing or has been down for
    /// two checks in a row. Right after sign-in, a Tailscale that is still starting gets 60 s to come up.
    /// </summary>
    public sealed class TunnelAutoSwitch
    {
        private static readonly TimeSpan StartupGrace = TimeSpan.FromSeconds(60);
        private readonly string _setting;
        private bool _decided, _open;
        private int _notRunningChecks;

        public TunnelAutoSwitch(string setting)
        {
            string s = (setting ?? "").Trim().ToLowerInvariant();
            _setting = s == "on" || s == "off" ? s : "auto";
        }

        public bool IsAutomatic { get { return _setting == "auto"; } }

        public bool Update(TailscaleState state, TimeSpan sinceHostStart)
        {
            if (_setting == "on") return true;
            if (_setting == "off") return false;

            if (state == TailscaleState.Running)
            {
                _decided = true;
                _open = false;
                _notRunningChecks = 0;
                return false;
            }

            if (!_decided)
            {
                if (state == TailscaleState.Starting && sinceHostStart < StartupGrace) return false;
                _decided = true;
                _open = true;
                return true;
            }

            _notRunningChecks++;
            if (_notRunningChecks >= 2) _open = true;
            return _open;
        }
    }

    public enum TailscaleState { NotInstalled, Stopped, SignedOut, Starting, Running }

    /// <summary>What Tailscale reports about this PC. Strings are empty when unknown.</summary>
    public sealed class TailscaleStatus
    {
        public TailscaleState State = TailscaleState.Stopped;
        /// <summary>MagicDNS name, e.g. "office-pc.tail1234.ts.net" (no trailing dot).</summary>
        public string DnsName = "";
        public string HostName = "";
        public string IPv4 = "";
        /// <summary>Whether the tailnet resolves names (MagicDNS). Without it, only the address works.</summary>
        public bool MagicDnsEnabled = true;

        public bool IsRunning { get { return State == TailscaleState.Running; } }

        /// <summary>What another PC in the tailnet should type to reach this one.</summary>
        public string ConnectName { get { return !MagicDnsEnabled || string.IsNullOrEmpty(DnsName) ? IPv4 : DnsName; } }
    }

    /// <summary>
    /// Tailscale (free mesh VPN) gives every PC in an account a permanent name and 100.64.0.0/10 address that
    /// works from anywhere, which is TurboRemote's recommended way to connect over the Internet.
    /// </summary>
    public static class TailscaleInfo
    {
        public static string DefaultCliPath
        {
            get { return Path.Combine(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale"), "tailscale.exe"); }
        }

        /// <summary>True only for 100.64.0.0 - 100.127.255.255, the range Tailscale hands out.</summary>
        public static bool IsTailscaleAddress(string ip)
        {
            IPAddress addr;
            if (string.IsNullOrEmpty(ip) || !IPAddress.TryParse(ip, out addr) || addr.AddressFamily != AddressFamily.InterNetwork) return false;
            byte[] b = addr.GetAddressBytes();
            return b[0] == 100 && (b[1] & 0xC0) == 0x40;
        }

        /// <summary>The Host window's Tailscale line while Tailscale runs.</summary>
        public static string HostLine(TailscaleStatus st, string machineName)
        {
            // Without MagicDNS neither the Host ID nor the .ts.net name resolves from outside the office.
            if (!st.MagicDnsEnabled && !string.IsNullOrEmpty(st.IPv4))
                return "Tailscale ON — from anywhere, connect to: " + st.IPv4 + "  (MagicDNS is off in Tailscale, so names do not work)";
            string where = string.IsNullOrEmpty(st.DnsName) ? st.IPv4 : st.DnsName + " · " + st.IPv4;
            string name = string.IsNullOrEmpty(st.HostName) ? machineName : st.HostName;
            return "Tailscale ON — from anywhere, connect to: " + name + "  (" + where + ")";
        }

        /// <summary>Reads the output of "tailscale status --json". Only this PC's own entry ("Self") is used.</summary>
        public static TailscaleStatus Parse(string statusJson)
        {
            TailscaleStatus st = new TailscaleStatus();
            if (string.IsNullOrEmpty(statusJson)) return st;
            try
            {
                switch (ReadString(statusJson, "BackendState", 0, statusJson.Length))
                {
                    case "Running": st.State = TailscaleState.Running; break;
                    case "NeedsLogin":
                    case "NeedsMachineAuth": st.State = TailscaleState.SignedOut; break;
                    case "NoState":
                    case "Starting": st.State = TailscaleState.Starting; break;
                    default: st.State = TailscaleState.Stopped; break;
                }

                int selfStart, selfEnd;
                if (FindObject(statusJson, "Self", out selfStart, out selfEnd))
                {
                    st.DnsName = (ReadString(statusJson, "DNSName", selfStart, selfEnd) ?? "").TrimEnd('.');
                    st.HostName = ReadString(statusJson, "HostName", selfStart, selfEnd) ?? "";
                    st.IPv4 = FirstIPv4(statusJson, "TailscaleIPs", selfStart, selfEnd) ?? "";
                }

                // Older Tailscale versions do not say; they had MagicDNS on unless someone turned it off.
                int netStart, netEnd;
                if (FindObject(statusJson, "CurrentTailnet", out netStart, out netEnd))
                {
                    int v = ValueStart(statusJson, "MagicDNSEnabled", netStart, netEnd);
                    if (v >= 0 && string.CompareOrdinal(statusJson, v, "false", 0, 5) == 0) st.MagicDnsEnabled = false;
                }
            }
            catch
            {
                return new TailscaleStatus();
            }
            return st;
        }

        /// <summary>
        /// Asks the Tailscale CLI (hidden, at most <paramref name="timeoutMs"/>), falling back to the network adapter
        /// when the CLI is missing, hangs or prints something unexpected. Call it off the UI thread.
        /// </summary>
        public static TailscaleStatus Query(string cliPath = null, int timeoutMs = 3000)
        {
            string cli = cliPath ?? DefaultCliPath;
            bool installed = false;
            try { installed = File.Exists(cli); } catch { }
            if (installed)
            {
                string json = RunCli(cli, "status --json", timeoutMs);
                if (json != null && json.IndexOf("\"BackendState\"", StringComparison.Ordinal) >= 0)
                {
                    return Parse(json);
                }
            }
            return FromAdapter(installed);
        }

        private static string RunCli(string cli, string arguments, int timeoutMs)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(cli, arguments)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8
                };
                using (Process p = Process.Start(psi))
                {
                    Task<string> output = p.StandardOutput.ReadToEndAsync();
                    Task<string> errors = p.StandardError.ReadToEndAsync();
                    if (!p.WaitForExit(timeoutMs))
                    {
                        try { p.Kill(); } catch { }
                        return null;
                    }
                    return output.Wait(1000) ? output.Result : null;
                }
            }
            catch
            {
                return null;
            }
        }

        private static TailscaleStatus FromAdapter(bool cliInstalled)
        {
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.Name.IndexOf("Tailscale", StringComparison.OrdinalIgnoreCase) < 0 &&
                        ni.Description.IndexOf("Tailscale", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    foreach (UnicastIPAddressInformation a in ni.GetIPProperties().UnicastAddresses)
                    {
                        string ip = a.Address.ToString();
                        if (!IsTailscaleAddress(ip)) continue;
                        return new TailscaleStatus
                        {
                            State = ni.OperationalStatus == OperationalStatus.Up ? TailscaleState.Running : TailscaleState.Stopped,
                            HostName = Environment.MachineName,
                            IPv4 = ip
                        };
                    }
                    return new TailscaleStatus { State = TailscaleState.Stopped, HostName = Environment.MachineName };
                }
            }
            catch { }
            return new TailscaleStatus { State = cliInstalled ? TailscaleState.Stopped : TailscaleState.NotInstalled };
        }

        // ---- tiny JSON reading for a few known keys ----

        private static int ValueStart(string json, string key, int from, int to)
        {
            string quoted = "\"" + key + "\"";
            int i = from;
            while (true)
            {
                i = json.IndexOf(quoted, i, Math.Max(0, to - i), StringComparison.Ordinal);
                if (i < 0) return -1;
                int j = i + quoted.Length;
                while (j < to && char.IsWhiteSpace(json[j])) j++;
                if (j < to && json[j] == ':')
                {
                    j++;
                    while (j < to && char.IsWhiteSpace(json[j])) j++;
                    return j;
                }
                i = j;
            }
        }

        private static string ReadString(string json, string key, int from, int to)
        {
            int i = ValueStart(json, key, from, to);
            if (i < 0 || i >= to || json[i] != '"') return null;
            return ReadQuoted(json, i, out i);
        }

        private static string ReadQuoted(string json, int quoteIndex, out int after)
        {
            StringBuilder sb = new StringBuilder();
            int i = quoteIndex + 1;
            while (i < json.Length && json[i] != '"')
            {
                if (json[i] == '\\' && i + 1 < json.Length) { i++; }
                sb.Append(json[i]);
                i++;
            }
            after = i + 1;
            return sb.ToString();
        }

        private static bool FindObject(string json, string key, out int start, out int end)
        {
            start = end = -1;
            int i = ValueStart(json, key, 0, json.Length);
            if (i < 0 || i >= json.Length || json[i] != '{') return false;
            int depth = 0;
            for (int j = i; j < json.Length; j++)
            {
                char c = json[j];
                if (c == '"') { ReadQuoted(json, j, out j); j--; continue; }
                if (c == '{') depth++;
                else if (c == '}' && --depth == 0)
                {
                    start = i;
                    end = j;
                    return true;
                }
            }
            return false;
        }

        private static string FirstIPv4(string json, string key, int from, int to)
        {
            int i = ValueStart(json, key, from, to);
            if (i < 0 || i >= to || json[i] != '[') return null;
            for (int j = i + 1; j < to && json[j] != ']'; j++)
            {
                if (json[j] != '"') continue;
                string ip = ReadQuoted(json, j, out j);
                j--;
                IPAddress addr;
                if (IPAddress.TryParse(ip, out addr) && addr.AddressFamily == AddressFamily.InterNetwork) return ip;
            }
            return null;
        }
    }
}
