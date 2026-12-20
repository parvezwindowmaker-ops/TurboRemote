using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using TurboCore;

namespace TurboHost
{
    public class ClientSessionHandler
    {
        private readonly TurboLink _client;
        private readonly Stream _stream;
        private readonly SemaphoreSlim _writeLock;
        private readonly SecurityContext _sec;
        private readonly Action<string> _log;
        private readonly Action<int, double> _reportBytes;
        private readonly Func<string> _getElevatedRestartArgs;

        private readonly StreamConfig _config = new StreamConfig();
        private readonly FrameEncoder _encoder = new FrameEncoder();
        private readonly FramePacer _pacer = new FramePacer();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        // Set when the viewer says it acknowledges pictures (builds from v2026.12.20 on), with its first settings.
        private volatile bool _viewerAcknowledges;
        private readonly ManualResetEventSlim _settingsArrived = new ManualResetEventSlim(false);
        private readonly AutoResetEvent _urgentTrigger = new AutoResetEvent(false);
        private readonly SemaphoreSlim _downloadLock = new SemaphoreSlim(1, 1);

        private FileStream _incomingFileStream;
        private string _incomingFilePath;
        private volatile bool _forceGrayscale;

        // Keys and mouse buttons this viewer is holding down, released when the session ends. A connection
        // that dropped mid-keypress (or mid-drag) used to leave Ctrl/Shift/Alt or the mouse button stuck down
        // on this PC until someone pressed it physically.
        private struct HeldKey { public ushort Vk; public byte Scan; public bool? Extended; }
        private readonly object _heldInputLock = new object();
        private readonly Dictionary<int, HeldKey> _heldKeys = new Dictionary<int, HeldKey>();
        private readonly HashSet<MouseActionType> _heldButtons = new HashSet<MouseActionType>();
        private float _lastMouseX = 0.5f, _lastMouseY = 0.5f;

        // Auto quality towards older viewers: 0 = 2G, 1 = 3G/WAN, 2 = 4G/fast WAN, 3 = LAN. Screen loop only.
        private int _adaptiveLevel = 3;
        private long _adaptiveHoldStartMs;

        public ClientSessionHandler(
            TurboLink client,
            Stream stream,
            SemaphoreSlim writeLock,
            SecurityContext sec,
            Action<string> log,
            Action<int, double> reportBytes,
            Func<string> getElevatedRestartArgs = null)
        {
            _client = client;
            _stream = stream;
            _writeLock = writeLock;
            _sec = sec;
            _log = log;
            _reportBytes = reportBytes;
            _getElevatedRestartArgs = getElevatedRestartArgs;
            _config.ApplyPreset(BandwidthProfile.AutoAdaptive);
        }

        // Every viewer (old builds too) pings once a second. A session that has sent nothing for this long is
        // dead (network gone, viewer frozen); before, it stayed open until TCP gave up, which could take forever.
        public const int ViewerSilenceTimeoutMs = 45000;
        private long _lastReceivedTicks = Stopwatch.GetTimestamp();
        private CancellationTokenSource _sessionCts;

        /// <summary>How long this viewer has sent nothing at all.</summary>
        public long SilentMs
        {
            get { return (Stopwatch.GetTimestamp() - Interlocked.Read(ref _lastReceivedTicks)) * 1000 / Stopwatch.Frequency; }
        }

        /// <summary>Ends the session; its normal teardown then releases any keys and buttons the viewer held.</summary>
        public void Abort()
        {
            CancellationTokenSource cts = _sessionCts;
            try { if (cts != null) cts.Cancel(); } catch (ObjectDisposedException) { }
            try { _client.Close(); } catch { }
        }

        private async Task SilenceWatchdogAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(5000, ct);
                long silentMs = (Stopwatch.GetTimestamp() - Interlocked.Read(ref _lastReceivedTicks)) * 1000 / Stopwatch.Frequency;
                if (silentMs >= ViewerSilenceTimeoutMs)
                {
                    _log("[Session] No data from the viewer for " + (ViewerSilenceTimeoutMs / 1000) + " s; closing the session.");
                    return; // RunAsync then tears the session down (releasing any keys the viewer held)
                }
            }
        }

        public async Task RunAsync(CancellationToken parentCt)
        {
            using (CancellationTokenSource sessionCts = CancellationTokenSource.CreateLinkedTokenSource(parentCt))
            {
                _sessionCts = sessionCts;
                CancellationToken ct = sessionCts.Token;
                // Its own thread: it mostly waits for the graphics card or the viewer.
                Task screenTask = Task.Factory.StartNew(() => ScreenStreamingLoop(ct), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                Task receiveTask = Task.Run(() => CommandReceiveLoopAsync(ct), ct);
                Task watchdogTask = Task.Run(() => SilenceWatchdogAsync(ct), ct);

                await Task.WhenAny(screenTask, receiveTask, watchdogTask);
                sessionCts.Cancel();

                // Close the socket so the other loop's pending read/write fails fast, then wait for BOTH loops
                // before disposing anything. The screen loop works on raw pointers into the encoder's bitmaps;
                // disposing the encoder while it was still mid-frame (whenever the viewer disconnected) could
                // read freed memory and crash the whole host process.
                try { _client.Close(); } catch { }
                try { await Task.WhenAll(screenTask, receiveTask); } catch { }

                ReleaseHeldInput();
                NativeInputInjector.SendSpecialCombo("LOCK_INPUT_OFF");
                if (_incomingFileStream != null) _incomingFileStream.Dispose();
                _urgentTrigger.Dispose();
                _settingsArrived.Dispose();
                _encoder.Dispose();
            }
        }

        private double NowMs { get { return _clock.Elapsed.TotalMilliseconds; } }

        private void ScreenStreamingLoop(CancellationToken ct)
        {
            using (PreciseWait precise = new PreciseWait())
            {
                Stopwatch rateWatch = Stopwatch.StartNew();
                long windowBytes = 0;
                bool captureFailing = false;
                int quiet = 0;
                double lastSent = -1000, lastPing = -10000, movingSince = NowMs, lastChange = 0;

                // The viewer sends its settings right after signing in. Starting without them could push a large
                // picture into a link for which "2G" was chosen.
                try { _settingsArrived.Wait(800, ct); } catch (OperationCanceledException) { return; }

                while (!ct.IsCancellationRequested && _client.Connected)
                {
                    if (rateWatch.ElapsedMilliseconds >= 1000)
                    {
                        _reportBytes((int)windowBytes, (windowBytes / 1024.0) / (rateWatch.ElapsedMilliseconds / 1000.0));
                        windowBytes = 0;
                        rateWatch.Restart();
                    }

                    bool paced = _viewerAcknowledges;
                    if (paced && NowMs - lastPing > 2000)
                    {
                        lastPing = NowMs;
                        TcpTurboLink tcp = _client as TcpTurboLink;
                        if (tcp != null && _pacer.Active) tcp.FitSendBuffer(_pacer.BytesPerMs * (_pacer.RoundTripMs + 60));
                        Task ping = SendQuietlyAsync(PacketType.Ping, BitConverter.GetBytes(Stopwatch.GetTimestamp()), ct);
                    }
                    bool auto = _config.Profile == BandwidthProfile.AutoAdaptive;
                    if (paced && !_pacer.MaySend(NowMs))
                    {
                        _urgentTrigger.WaitOne(20); // set by every acknowledgement
                        continue;
                    }
                    double early = lastSent + 1000.0 / Math.Max(10, _config.TargetFps) - NowMs;
                    if (early > 0.5) precise.Wait(early);

                    // Changes following each other without a rest: video, scrolling, a window being dragged.
                    bool moving = NowMs - movingSince > 300;
                    if (auto) { if (paced) ApplyMeasuredLevel(); else ApplyAdaptiveLevel(); }

                    byte[] payload;
                    try
                    {
                        // Waits inside the graphics driver until something changes: no work and no delay. Shorter while
                        // a picture sent in lower quality waits to be sharpened.
                        int wait = quiet == 0 ? 8 : auto && paced && _encoder.WantsToRefine ? 30 : 50;
                        long? budget = auto && paced ? (long?)_pacer.PictureBudget(moving) : null;
                        payload = _encoder.Next(_config, wait, budget);
                        if (_encoder.TilesChanged > 0) lastChange = NowMs;
                        else if (NowMs - lastChange > 250) { movingSince = NowMs; _heavyPictures = 0; }
                        if (captureFailing)
                        {
                            captureFailing = false;
                            _log("[Stream] Screen capture resumed.");
                        }
                    }
                    catch (Exception ex)
                    {
                        // Capture throws while the host shows the lock screen or a UAC prompt (secure desktop).
                        // This used to end the whole session; keep input, shell and files alive and retry instead.
                        if (!captureFailing)
                        {
                            captureFailing = true;
                            _log("[Stream] Screen capture unavailable (" + ex.Message + "). Retrying...");
                        }
                        _encoder.ForceFullKeyFrame();
                        _urgentTrigger.WaitOne(250);
                        continue;
                    }

                    if (payload == null)
                    {
                        quiet++;
                        // Without the graphics card there is nothing to wait on: look often while things happen (an
                        // input wakes this up at once), rarely on a resting screen.
                        if (!_encoder.UsesGraphicsCard) _urgentTrigger.WaitOne(quiet < 30 ? 12 : 60);
                        continue;
                    }
                    quiet = 0;

                    try
                    {
                        lastSent = NowMs;
                        if (paced)
                        {
                            _pacer.OnSent(payload.Length, lastSent);
                            if (moving && _encoder.LastQuality <= FrameEncoder.LowestQuality && payload.Length / _pacer.BytesPerMs > 75) _heavyPictures++;
                            else if (_heavyPictures < 5) _heavyPictures = 0;
                        }
                        else _unacknowledged++;
                        TurboProtocol.SendPacketAsync(_stream, _writeLock, PacketType.ScreenFrame, payload, ct, _sec).GetAwaiter().GetResult();
                        if (auto && !paced) UpdateAdaptiveLevel((long)(NowMs - lastSent), (long)NowMs);
                        windowBytes += payload.Length + 65;
                    }
                    catch
                    {
                        break; // connection lost or session cancelled
                    }
                }
            }
        }

        private async Task SendQuietlyAsync(PacketType type, byte[] payload, CancellationToken ct)
        {
            try { await TurboProtocol.SendPacketAsync(_stream, _writeLock, type, payload, ct, _sec).ConfigureAwait(false); }
            catch { } // the session is ending; its own loops notice
        }

        // Pictures sent before the viewer said that it acknowledges them; its count includes these.
        private uint _unacknowledged;
        private int _sizeLevel = 2;
        private int _heavyPictures; // in a row, while the screen moves; from 5 on it is sent smaller until it rests
        private double _betterSinceMs = -1;

        /// <summary>
        /// Auto quality from the measured speed. The picture stays at full size, and the encoder picks the JPEG quality
        /// per picture, as long as a whole screen crosses within a second; below that it is sent smaller. A new size
        /// means sending everything again, so it only grows after the link has been clearly faster for 5 s. A screen in
        /// motion whose pictures take too long even at the lowest quality is also sent smaller, until it rests.
        /// </summary>
        private void ApplyMeasuredLevel()
        {
            double whole = (double)Math.Max(1, _encoder.NativeWidth) * Math.Max(1, _encoder.NativeHeight) * 0.045; // a typical desktop at the lowest quality
            double rate = _pacer.BytesPerMs;
            double[] area = { 0.10, 0.36, 1.0 };
            if (_encoder.NativeWidth > 0)
            {
                if (_sizeLevel > 0 && whole * area[_sizeLevel] / rate > 1000) { _sizeLevel--; _betterSinceMs = -1; }
                else if (_sizeLevel < 2 && whole * area[_sizeLevel + 1] / rate < 500)
                {
                    if (_betterSinceMs < 0) _betterSinceMs = NowMs;
                    else if (NowMs - _betterSinceMs > 5000) { _sizeLevel++; _betterSinceMs = -1; }
                }
                else _betterSinceMs = -1;
            }
            int level = _sizeLevel == 2 && _heavyPictures >= 5 ? 1 : _sizeLevel;
            _config.Scale = level == 2 ? 1f : level == 1 ? 0.6f : 0.42f;
            _config.Grayscale = _forceGrayscale || level == 0;
            _config.LowBitPosterize = level == 0;
            _config.TargetFps = 60;
            _config.JpegQuality = 75;
        }

        /// <summary>
        /// Auto-Adaptive with hysteresis: drop quality as soon as a frame sends slowly, but climb back only one
        /// level at a time after every frame has been fast for 3 s. Each level change resizes the stream and
        /// forces a full keyframe; switching on every single frame (as before) flooded slow links with keyframes
        /// whenever the send time hovered around a threshold.
        /// </summary>
        private void UpdateAdaptiveLevel(long sendMs, long nowMs)
        {
            int measured = sendMs > 160 ? 0 : sendMs > 60 ? 1 : sendMs > 15 ? 2 : 3;
            if (measured < _adaptiveLevel)
            {
                _adaptiveLevel = measured;
                _adaptiveHoldStartMs = nowMs;
            }
            else if (measured == _adaptiveLevel)
            {
                _adaptiveHoldStartMs = nowMs;
            }
            else if (nowMs - _adaptiveHoldStartMs >= 3000)
            {
                _adaptiveLevel++;
                _adaptiveHoldStartMs = nowMs;
            }
        }

        private void ApplyAdaptiveLevel()
        {
            switch (_adaptiveLevel)
            {
                case 0:
                    // Extreme low-bandwidth 2G fallback
                    _config.Scale = 0.42f;
                    _config.JpegQuality = 20;
                    _config.Grayscale = true;
                    _config.LowBitPosterize = true;
                    _config.TargetFps = 20;
                    break;
                case 1:
                    // Moderate 3G / WAN
                    _config.Scale = 0.60f;
                    _config.JpegQuality = 38;
                    _config.Grayscale = false;
                    _config.LowBitPosterize = false;
                    _config.TargetFps = 30;
                    break;
                case 2:
                    // Standard 4G / Fast WAN
                    _config.Scale = 0.80f;
                    _config.JpegQuality = 55;
                    _config.Grayscale = false;
                    _config.LowBitPosterize = false;
                    _config.TargetFps = 45;
                    break;
                default:
                    // Ultra-fast Local LAN / P2P (<15ms send) -> 60 FPS Native Quality!
                    _config.Scale = 1.0f;
                    _config.JpegQuality = 75;
                    _config.Grayscale = false;
                    _config.LowBitPosterize = false;
                    _config.TargetFps = 60;
                    break;
            }

            // The viewer's "Gray" checkbox used to be overwritten here on every frame in Auto-Adaptive mode.
            if (_forceGrayscale) _config.Grayscale = true;
        }

        private void WakeScreenEncoder()
        {
            try { _urgentTrigger.Set(); } catch (ObjectDisposedException) { }
        }

        private async Task CommandReceiveLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && _client.Connected)
            {
                KeyValuePair<PacketType, byte[]>? pkt = await TurboProtocol.ReadPacketAsync(_stream, ct, _sec);
                if (pkt == null) break;
                Interlocked.Exchange(ref _lastReceivedTicks, Stopwatch.GetTimestamp());

                PacketType type = pkt.Value.Key;
                byte[] data = pkt.Value.Value;

                switch (type)
                {
                    case PacketType.MouseInput:
                        HandleMouseInput(data);
                        break;
                    case PacketType.KeyInput:
                        HandleKeyInput(data);
                        break;
                    case PacketType.ConfigUpdate:
                        HandleConfigUpdate(data);
                        break;
                    case PacketType.ForceFullFrame:
                        _encoder.ForceFullKeyFrame();
                        break;
                    case PacketType.Pong:
                        if (data.Length >= 8) _pacer.OnRoundTrip((Stopwatch.GetTimestamp() - BitConverter.ToInt64(data, 0)) * 1000.0 / Stopwatch.Frequency, NowMs);
                        break;
                    case PacketType.FrameAck:
                        if (data.Length >= 4)
                        {
                            _pacer.OnAck(BitConverter.ToUInt32(data, 0) - _unacknowledged, NowMs);
                            WakeScreenEncoder();
                        }
                        break;
                    case PacketType.ShellExec:
                        Task.Run(() => ExecuteRemoteCommandAsync(Encoding.UTF8.GetString(data), ct));
                        break;
                    case PacketType.ClipboardSync:
                        SetHostClipboard(Encoding.UTF8.GetString(data));
                        break;
                    case PacketType.SystemAction:
                        await HandleSystemActionAsync(Encoding.UTF8.GetString(data), ct);
                        break;
                    case PacketType.FileListRequest:
                        await HandleFileListRequestAsync(Encoding.UTF8.GetString(data), ct);
                        break;
                    case PacketType.FileUploadStart:
                        HandleFileUploadStart(Encoding.UTF8.GetString(data));
                        break;
                    case PacketType.FileUploadChunk:
                        await HandleFileUploadChunkAsync(data, ct);
                        break;
                    case PacketType.FileUploadEnd:
                        await HandleFileUploadEndAsync(ct);
                        break;
                    case PacketType.FileDownloadRequest:
                        Task.Run(() => SendFileToClientAsync(Encoding.UTF8.GetString(data), ct));
                        break;
                    case PacketType.Ping:
                        await TurboProtocol.SendPacketAsync(_stream, _writeLock, PacketType.Pong, data, ct, _sec);
                        break;
                }
            }
        }

        private void HandleMouseInput(byte[] data)
        {
            if (data.Length < 13) return;
            MouseActionType action = (MouseActionType)data[0];
            float normX = BitConverter.ToSingle(data, 1);
            float normY = BitConverter.ToSingle(data, 5);
            int wheel = BitConverter.ToInt32(data, 9);

            lock (_heldInputLock)
            {
                _lastMouseX = normX;
                _lastMouseY = normY;
                switch (action)
                {
                    case MouseActionType.LeftDown: case MouseActionType.RightDown: case MouseActionType.MiddleDown:
                        _heldButtons.Add(action);
                        break;
                    case MouseActionType.LeftUp: _heldButtons.Remove(MouseActionType.LeftDown); break;
                    case MouseActionType.RightUp: _heldButtons.Remove(MouseActionType.RightDown); break;
                    case MouseActionType.MiddleUp: _heldButtons.Remove(MouseActionType.MiddleDown); break;
                }
            }

            // If user clicked or scrolled, wake up the screen encoder as soon as the click has been injected.
            NativeInputInjector.InjectMouse(action, normX, normY, wheel, _config.MonitorIndex,
                action != MouseActionType.Move ? new Action(WakeScreenEncoder) : null);
        }

        private bool _warnedOldViewer;

        private void HandleKeyInput(byte[] data)
        {
            if (data.Length < 3) return;
            if (data.Length < 5 && !_warnedOldViewer)
            {
                // Only builds before v2026.11.23 send 3-byte keys; their keyboard handling leaves keys stuck.
                _warnedOldViewer = true;
                _log("[Input] The viewer PC runs an older TurboRemote: keys can get stuck after Alt+Tab or tab switches there. Copy this TurboRemote.exe (v" + TurboProtocol.AppVersion + ") to that PC.");
            }
            ushort vk = BitConverter.ToUInt16(data, 0);
            bool isDown = data[2] == 1;
            // Newer viewers add the scan code and the extended-key flag (bytes 3-4); older ones send only 3 bytes.
            byte scan = data.Length >= 5 ? data[3] : (byte)0;
            bool? extended = data.Length >= 5 ? (bool?)((data[4] & 1) != 0) : null;

            int id = vk | (extended == true ? 0x10000 : 0);
            lock (_heldInputLock)
            {
                if (isDown) _heldKeys[id] = new HeldKey { Vk = vk, Scan = scan, Extended = extended };
                else _heldKeys.Remove(id);
            }
            NativeInputInjector.InjectKey(vk, isDown, scan, extended, WakeScreenEncoder);
        }

        private void ReleaseHeldInput()
        {
            List<HeldKey> keys;
            List<MouseActionType> buttons;
            float x, y;
            lock (_heldInputLock)
            {
                keys = new List<HeldKey>(_heldKeys.Values);
                buttons = new List<MouseActionType>(_heldButtons);
                _heldKeys.Clear();
                _heldButtons.Clear();
                x = _lastMouseX;
                y = _lastMouseY;
            }

            foreach (HeldKey k in keys)
            {
                NativeInputInjector.InjectKey(k.Vk, false, k.Scan, k.Extended);
            }
            foreach (MouseActionType b in buttons)
            {
                MouseActionType up = b == MouseActionType.RightDown ? MouseActionType.RightUp
                    : b == MouseActionType.MiddleDown ? MouseActionType.MiddleUp
                    : MouseActionType.LeftUp;
                NativeInputInjector.InjectMouse(up, x, y, 0, _config.MonitorIndex);
            }
            if (keys.Count > 0 || buttons.Count > 0)
            {
                _log(string.Format("[Input] Released {0} key(s) and {1} mouse button(s) the viewer was still holding.", keys.Count, buttons.Count));
            }
        }

        private void HandleConfigUpdate(byte[] data)
        {
            if (data.Length < 5) return;
            BandwidthProfile profile = (BandwidthProfile)data[0];
            int monitorIdx = data[1];
            bool forceGray = data[2] == 1;

            _config.MonitorIndex = monitorIdx;
            _forceGrayscale = forceGray;
            if (profile != BandwidthProfile.AutoAdaptive)
            {
                _config.ApplyPreset(profile);
            }
            else
            {
                _config.Profile = BandwidthProfile.AutoAdaptive;
            }

            if (forceGray) _config.Grayscale = true;
            // (The encoder notices another size, colours or monitor by itself and then sends everything.)
            if (data[3] == 1) _viewerAcknowledges = true;
            _settingsArrived.Set();
            _log(string.Format("[Stream] Profile={0}, Scale={1:P0}, JPEG Q={2}, Gray={3}", profile, _config.Scale, _config.JpegQuality, _config.Grayscale));
        }

        private async Task ExecuteRemoteCommandAsync(string command, CancellationToken ct)
        {
            _log("[Shell] Executing: " + command);
            byte[] payloadToSend = null;
            try
            {
                // Switch the console output encoding to UTF-8 to match how stdout is decoded below; otherwise
                // non-ASCII output (accented file names, localized messages) arrived garbled. The user's command
                // goes on its own line so error positions still point at it.
                string script =
                    "try { [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding $false } catch { }\n" +
                    command;
                ProcessStartInfo psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    // Proper argv quoting: the old Replace("\"", "\\\"") did not double backslashes, so a command
                    // ending in a backslash (`dir C:\`) swallowed the closing quote. (-EncodedCommand would avoid
                    // quoting, but makes Windows PowerShell print errors as CLIXML instead of readable text.)
                    Arguments = "-NoProfile -NonInteractive -Command " + QuoteWindowsArgument(script),
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };

                using (Process proc = Process.Start(psi))
                {
                    // Drain stdout and stderr at the same time. Reading stdout to the end first deadlocked
                    // (forever) as soon as a command wrote more than the pipe buffer to stderr.
                    Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync();
                    Task<string> stderrTask = proc.StandardError.ReadToEndAsync();
                    await Task.WhenAll(stdoutTask, stderrTask);
                    string stdout = stdoutTask.Result;
                    string stderr = stderrTask.Result;
                    bool exited = proc.WaitForExit(15000);

                    StringBuilder sb = new StringBuilder();
                    sb.AppendLine("PS> " + command);
                    if (!string.IsNullOrWhiteSpace(stdout)) sb.AppendLine(stdout.TrimEnd());
                    if (!string.IsNullOrWhiteSpace(stderr)) sb.AppendLine("[STDERR] " + stderr.TrimEnd());
                    // ExitCode throws while the process is still running.
                    sb.AppendLine(exited ? "[Exit Code: " + proc.ExitCode + "]" : "[Still running]");

                    payloadToSend = TurboProtocol.CompressFast(Encoding.UTF8.GetBytes(sb.ToString()));
                }
            }
            catch (Exception ex)
            {
                payloadToSend = TurboProtocol.CompressFast(Encoding.UTF8.GetBytes("[Shell Error] " + ex.Message + "\n"));
            }

            if (payloadToSend != null)
            {
                try
                {
                    await TurboProtocol.SendPacketAsync(_stream, _writeLock, PacketType.ShellOutput, payloadToSend, ct, _sec);
                }
                catch { } // viewer disconnected while the command was running
            }
        }

        /// <summary>
        /// Quotes one argument with the standard Windows (CommandLineToArgvW) rules: backslashes are literal
        /// except right before a quote, where they must be doubled - including before the closing quote.
        /// </summary>
        private static string QuoteWindowsArgument(string arg)
        {
            StringBuilder sb = new StringBuilder(arg.Length + 8);
            sb.Append('"');
            int backslashes = 0;
            foreach (char c in arg)
            {
                if (c == '\\')
                {
                    backslashes++;
                    continue;
                }
                if (c == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1);
                }
                else
                {
                    sb.Append('\\', backslashes);
                }
                sb.Append(c);
                backslashes = 0;
            }
            sb.Append('\\', backslashes * 2);
            sb.Append('"');
            return sb.ToString();
        }

        private void SetHostClipboard(string text)
        {
            try
            {
                Thread staThread = new Thread(() =>
                {
                    try { Clipboard.SetText(text); } catch { }
                });
                staThread.SetApartmentState(ApartmentState.STA);
                staThread.Start();
                _log("[Clipboard] Synced host clipboard.");
            }
            catch { }
        }

        private async Task HandleSystemActionAsync(string action, CancellationToken ct)
        {
            // "SYNC_LOCKS:CNS" with 1/0 for Caps, Num and Scroll Lock on the viewer's PC. Sent on every focus
            // change, so it is not logged.
            if (action.StartsWith("SYNC_LOCKS:") && action.Length >= 14)
            {
                NativeInputInjector.SyncLockKeys(action[11] == '1', action[12] == '1', action[13] == '1');
                return;
            }

            _log("[SystemAction] Triggered: " + action);
            if (action == "ELEVATE_ADMIN")
            {
                if (!NativeInputInjector.IsRunningAsAdmin())
                {
                    // Off the receive loop: the UAC prompt blocks until someone at the host answers it.
                    Task.Run(() =>
                    {
                        // Restart in Host mode with the same port/PIN. With no arguments the elevated copy
                        // opened the launcher instead of the host server, and this process exited even when
                        // the UAC prompt was declined - either way the remote viewer lost the host for good.
                        string restartArgs = "--host";
                        try { if (_getElevatedRestartArgs != null) restartArgs = _getElevatedRestartArgs(); } catch { }

                        if (NativeInputInjector.RestartAsAdmin(restartArgs))
                        {
                            Environment.Exit(0);
                        }
                        _log("[SystemAction] UAC elevation was declined or failed; host keeps running unelevated.");
                    });
                }
                return;
            }
            if (action == "GET_CLIPBOARD")
            {
                string clip = "";
                Thread sta = new Thread(() =>
                {
                    try { if (Clipboard.ContainsText()) clip = Clipboard.GetText(); } catch { }
                });
                sta.SetApartmentState(ApartmentState.STA);
                sta.Start();
                sta.Join(800);
                await TurboProtocol.SendPacketAsync(_stream, _writeLock, PacketType.ClipboardSync, Encoding.UTF8.GetBytes(clip), ct, _sec);
                return;
            }

            NativeInputInjector.SendSpecialCombo(action);
        }

        private async Task HandleFileListRequestAsync(string folderPath, CancellationToken ct)
        {
            byte[] payloadToSend = null;
            try
            {
                if (string.IsNullOrWhiteSpace(folderPath) || folderPath == "DEFAULT")
                {
                    folderPath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                }

                StringBuilder sb = new StringBuilder();
                sb.AppendLine("PATH|" + folderPath);

                DirectoryInfo dirInfo = new DirectoryInfo(folderPath);
                if (dirInfo.Parent != null)
                {
                    sb.AppendLine("DIR|..|" + dirInfo.Parent.FullName + "|0");
                }

                foreach (DirectoryInfo d in dirInfo.GetDirectories().OrderBy(d => d.Name).Take(250))
                {
                    sb.AppendLine("DIR|" + d.Name + "|" + d.FullName + "|0");
                }

                foreach (FileInfo f in dirInfo.GetFiles().OrderBy(f => f.Name).Take(500))
                {
                    sb.AppendLine("FILE|" + f.Name + "|" + f.FullName + "|" + f.Length);
                }

                payloadToSend = TurboProtocol.CompressFast(Encoding.UTF8.GetBytes(sb.ToString()));
            }
            catch (Exception ex)
            {
                payloadToSend = TurboProtocol.CompressFast(Encoding.UTF8.GetBytes("ERROR|" + ex.Message));
            }

            if (payloadToSend != null)
            {
                await TurboProtocol.SendPacketAsync(_stream, _writeLock, PacketType.FileListResponse, payloadToSend, ct, _sec);
            }
        }

        private void HandleFileUploadStart(string targetFilePath)
        {
            try
            {
                if (_incomingFileStream != null) _incomingFileStream.Dispose();
                _incomingFileStream = null;
                // A bare file name means "the host's default folder" (the viewer cannot know this host's profile path).
                if (!Path.IsPathRooted(targetFilePath))
                {
                    targetFilePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), targetFilePath);
                }
                string dir = Path.GetDirectoryName(targetFilePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                _incomingFilePath = targetFilePath;
                _incomingFileStream = new FileStream(targetFilePath, FileMode.Create, FileAccess.Write, FileShare.None);
                _log("[FileTransfer] Receiving upload -> " + targetFilePath);
            }
            catch (Exception ex)
            {
                _log("[FileTransfer Error] " + ex.Message);
            }
        }

        private async Task HandleFileUploadChunkAsync(byte[] compressedChunk, CancellationToken ct)
        {
            if (_incomingFileStream == null) return;
            try
            {
                byte[] raw = TurboProtocol.DecompressFast(compressedChunk);
                await _incomingFileStream.WriteAsync(raw, 0, raw.Length, ct);
            }
            catch (Exception ex)
            {
                // e.g. disk full: abort this upload instead of letting the exception end the whole session.
                _log("[FileTransfer Error] Upload aborted: " + ex.Message);
                try { _incomingFileStream.Dispose(); } catch { }
                _incomingFileStream = null;
            }
        }

        private async Task HandleFileUploadEndAsync(CancellationToken ct)
        {
            if (_incomingFileStream != null)
            {
                await _incomingFileStream.FlushAsync(ct);
                _incomingFileStream.Dispose();
                _incomingFileStream = null;
                _log("[FileTransfer] Upload completed: " + _incomingFilePath);
            }
        }

        private async Task SendFileToClientAsync(string sourcePath, CancellationToken ct)
        {
            // One download at a time: chunks carry no file id, so two parallel downloads interleaved their
            // chunks into the same stream and corrupted both files on the viewer.
            try { await _downloadLock.WaitAsync(ct); }
            catch (OperationCanceledException) { return; }

            try
            {
                if (!File.Exists(sourcePath))
                {
                    _log("[FileTransfer Error] File not found: " + sourcePath);
                    return;
                }
                string fileName = Path.GetFileName(sourcePath);
                _log("[FileTransfer] Sending " + fileName + " to client...");

                await TurboProtocol.SendPacketAsync(_stream, _writeLock, PacketType.FileUploadStart, Encoding.UTF8.GetBytes(fileName), ct, _sec);

                byte[] buffer = new byte[64 * 1024];
                using (FileStream fs = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    int read;
                    while ((read = await fs.ReadAsync(buffer, 0, buffer.Length, ct)) > 0)
                    {
                        byte[] slice = new byte[read];
                        Buffer.BlockCopy(buffer, 0, slice, 0, read);
                        byte[] compressed = TurboProtocol.CompressFast(slice);
                        await TurboProtocol.SendPacketAsync(_stream, _writeLock, PacketType.FileUploadChunk, compressed, ct, _sec);
                    }
                }

                await TurboProtocol.SendPacketAsync(_stream, _writeLock, PacketType.FileUploadEnd, Encoding.UTF8.GetBytes(fileName), ct, _sec);
                _log("[FileTransfer] Finished sending " + fileName);
            }
            catch (Exception ex)
            {
                _log("[FileTransfer Error] " + ex.Message);
            }
            finally
            {
                _downloadLock.Release();
            }
        }
    }

    public class HostMainForm : Form
    {
        // The port is not in the window any more (it almost never changes); --port sets it.
        private int _port = 9876;
        // The Host ID is this PC's name: viewers find it by that name on the LAN and over Tailscale.
        private static readonly string HostId = Environment.MachineName.ToUpperInvariant();

        private TextBox _txtPin;
        private string _activePublicTunnelEndpoint = "";
        private Button _btnStartStop;
        private Button _btnElevate;
        private CheckBox _chkAutoStart;
        private bool _updatingAutoStartBox;
        private Label _lblLan;
        private ListBox _lstLog;
        private Label _lblStatus;
        private Label _lblAdminBadge;
        private CheckBox _chkShowUacToViewer;
        private bool _suppressUacBoxEvent;
        private bool _uacChangedByUs;
        private int? _uacPreviousValue;
        private Label _lblStats;

        private TcpListener _listener;
        private CancellationTokenSource _serverCts;
        private Process _tunnelProc;
        private bool _isRunning = false;
        private long _totalBytesSent = 0;
        private int _connectedClients = 0;

        // The key saved in %LOCALAPPDATA%\TurboRemote\access_key.txt, and a --pin key used for this run only.
        private string _savedAccessKey;
        private string _commandLineKey;
        // The weak key Internet access was last refused for, so the warning is not repeated every few minutes.
        private string _lastRefusedKey;
        private System.Windows.Forms.Timer _keyApplyTimer;
        private int _listenPort;

        // Tailscale gives this PC a permanent address, so the hourly public tunnel is only a fallback
        // (see TunnelAutoSwitch). UI thread only, except the volatile/Interlocked fields.
        private TunnelAutoSwitch _tunnelSwitch = new TunnelAutoSwitch(TurboSettings.Get("publicTunnel", "auto"));
        private readonly Stopwatch _hostClock = new Stopwatch();
        private volatile bool _tunnelWanted;
        private volatile bool _tunnelStopPending;
        private int _tunnelSessions; // signed-in or signing-in sessions that came in through the tunnel (loopback)
        private TailscaleStatus _tailscale = new TailscaleStatus();
        private bool _tailscaleRefreshing, _updatingTunnelBox;
        private Label _lblTailscale;
        private Button _btnTailscale;
        private CheckBox _chkPublicTunnel;
        private System.Windows.Forms.Timer _tailscaleTimer;
        // A tunnel start is under way (its key is being made off the UI thread): a second start waits for it.
        private bool _tunnelStarting;
        // Tunnel problems already shown since the tunnel last worked: retries every 5 s or 30 s repeat them otherwise.
        private readonly HashSet<string> _tunnelProblemsLogged = new HashSet<string>();
        // The ways in over the Internet that need no Tailscale (see ApplyInternetRoutes). Changed on the UI thread only.
        private volatile PeerHost _peerHost;
        private volatile PortMapper _portMapper;
        private volatile DomainUpdater _domainUpdater;
        private volatile CloudflareTunnel _webTunnel;
        private WebSocketServer _webDoor;
        private string _peerHostFor, _portMapperFor, _domainUpdaterFor, _webTunnelFor, _webDoorFor;
        private HostRouteSettings _routes = HostRouteSettings.Load();
        private Label _lblDirect, _lblDirectDetail, _lblTailscaleDetail;
        private System.Windows.Forms.Timer _publishTimer;
        private System.Windows.Forms.Timer _networkTimer;
        private readonly Queue<DateTime> _publishTimes = new Queue<DateTime>();
        // Connections that have not signed in yet, per address and per pool (see TakeSignInPlace).
        private readonly Dictionary<string, int> _signingIn = new Dictionary<string, int>();
        private const int MaxSigningIn = 48, MaxSigningInPerAddress = 8;
        // A viewer has this long to answer the sign-in challenge.
        private const int SignInTimeoutMs = 20000;

        public HostMainForm()
        {
            Text = "TurboRemote — Host Server  v" + TurboProtocol.AppVersion;
            ClientSize = new Size(759, 623);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(18, 20, 28);
            ForeColor = Color.FromArgb(230, 235, 245);
            Font = new Font("Segoe UI", 9.2f, FontStyle.Regular);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;

            string keyNote;
            _savedAccessKey = AccessKeyStore.LoadOrCreate(out keyNote);
            // Log needs a window handle, so report a first-run key once the form is shown.
            if (keyNote != null) Shown += (s, e) => Log(keyNote);

            NativeInputInjector.PreventSystemSleep();
            InitializeUi();
            _fit = WindowFit.Apply(this);
            UpdateAdminBadge();
            Shown += async (s, e) => await RefreshAutoStartBoxAsync();

            _tailscaleTimer = new System.Windows.Forms.Timer { Interval = 30000 };
            _tailscaleTimer.Tick += async (s, e) => await RefreshTailscaleAsync();
            _tailscaleTimer.Start();
            Shown += async (s, e) => await RefreshTailscaleAsync();

            // Several addresses usually change within a moment (start-up, another Wi-Fi): one note for all of them.
            _publishTimer = new System.Windows.Forms.Timer { Interval = 1200 };
            _publishTimer.Tick += async (s, e) =>
            {
                _publishTimer.Stop();
                if (_isRunning) await PublishTicketToCloudDirectoryAsync();
            };
            _networkTimer = new System.Windows.Forms.Timer { Interval = 2500 };
            _networkTimer.Tick += (s, e) =>
            {
                _networkTimer.Stop();
                OnNetworkSettled();
            };
            System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        }

        private void OnNetworkAddressChanged(object sender, EventArgs e)
        {
            try { if (IsHandleCreated && !IsDisposed) BeginInvoke(new Action(() => { _networkTimer.Stop(); _networkTimer.Start(); })); }
            catch (InvalidOperationException) { }
        }

        /// <summary>UI thread. This PC joined another network: viewers should learn its new addresses now, not in 4 minutes.</summary>
        private void OnNetworkSettled()
        {
            if (IsDisposed) return;
            _lblLan.Text = DescribeLanAddress();
            if (!_isRunning) return;
            PeerHost peer = _peerHost;
            if (peer != null) peer.AskAgain();
            PortMapper port = _portMapper;
            if (port != null) port.AskAgain();
            StunServers.ForgetAddress();
            DomainUpdater domain = _domainUpdater;
            if (domain != null) domain.CheckNow();
            SchedulePublish();
        }

        private void InitializeUi()
        {
            Panel headerPanel = new Panel
            {
                Dock = DockStyle.Top,
                Height = 58,
                BackColor = Color.FromArgb(26, 30, 44)
            };

            Label lblTitle = new Label
            {
                Text = "⚡ TurboRemote Host",
                Font = new Font("Segoe UI", 13f, FontStyle.Bold),
                ForeColor = Color.FromArgb(88, 196, 255),
                Location = new Point(16, 16),
                AutoSize = true
            };

            _lblAdminBadge = new Label
            {
                Text = "🛡 Running as admin",
                Location = new Point(565, 16),
                Size = new Size(180, 28),
                TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("Segoe UI", 8.8f, FontStyle.Bold),
                BackColor = Color.FromArgb(25, 110, 65),
                ForeColor = Color.FromArgb(180, 255, 200)
            };

            // Admin rights let the viewer control elevated windows, UAC prompts and Task Manager, lock this PC's
            // input, and let the Host open Windows Firewall for its port.
            _btnElevate = CreateButton("🛡 Run as admin", 565, 14, 180, 32, Color.FromArgb(190, 115, 30));
            _btnElevate.Click += (s, e) =>
            {
                if (NativeInputInjector.RestartAsAdmin(BuildElevatedRestartArgs()))
                {
                    Application.Exit();
                }
            };

            headerPanel.Controls.AddRange(new Control[] { lblTitle, _lblAdminBadge, _btnElevate });
            Controls.Add(headerPanel);

            GroupBox grpConnect = CreateGroupBox("Connect to this PC", 16, 70, 727, 212);

            Label lblHostId = new Label { Text = "Host ID:", Location = new Point(16, 30), AutoSize = true };
            Label lblHostIdValue = new Label
            {
                Text = HostId,
                Location = new Point(120, 27),
                AutoSize = true,
                ForeColor = Color.FromArgb(255, 230, 130),
                Font = new Font("Consolas", 11f, FontStyle.Bold)
            };
            _lblLan = new Label
            {
                Location = new Point(300, 30),
                Size = new Size(246, 20),
                ForeColor = Color.FromArgb(150, 165, 190),
                Font = new Font("Segoe UI", 8.6f),
                Text = DescribeLanAddress()
            };
            Button btnCopyHostId = CreateButton("📋 Copy Host ID", 552, 24, 160, 28, Color.FromArgb(35, 130, 85));
            btnCopyHostId.Click += (s, e) =>
            {
                try { Clipboard.SetText(HostId); } catch { }
                Log("[Host ID] Copied " + HostId + ". In the viewer, type it in 'Host ID or address'.");
            };

            Label lblPin = new Label { Text = "Access key:", Location = new Point(16, 66), AutoSize = true };
            _txtPin = new TextBox
            {
                Text = _savedAccessKey,
                Location = new Point(120, 62),
                Width = 190,
                BackColor = Color.FromArgb(30, 35, 50),
                ForeColor = Color.FromArgb(120, 255, 160),
                Font = new Font("Consolas", 11f, FontStyle.Bold),
                BorderStyle = BorderStyle.FixedSingle
            };

            // A key edited while sharing is applied once typing pauses: Internet access turns off for a weak key
            // and back on for a strong one, without passing through every half-typed key.
            _keyApplyTimer = new System.Windows.Forms.Timer { Interval = 1500 };
            _keyApplyTimer.Tick += (s, e) =>
            {
                _keyApplyTimer.Stop();
                ApplyAccessKeyToInternetAccess();
            };
            _keyNow = _txtPin.Text.Trim();
            _txtPin.TextChanged += (s, e) =>
            {
                _keyNow = _txtPin.Text.Trim();
                if (!_isRunning) return;
                _keyApplyTimer.Stop();
                _keyApplyTimer.Start();
            };

            Button btnGenKey = CreateButton("🎲 New key", 320, 60, 110, 28, Color.FromArgb(65, 85, 130));
            btnGenKey.Click += (s, e) =>
            {
                _txtPin.Text = TurboProtocol.GenerateStrongAccessKey();
                Log("[Security] Generated new cryptographic access key: " + _txtPin.Text);
                RememberAccessKey(_txtPin.Text);
            };

            // Each way in: what it is, how it stands, and one quiet line of detail.
            Label lblInternet = new Label { Text = "Internet:", Location = new Point(16, 99), AutoSize = true };
            _lblDirect = CreateStateLabel(98);
            _lblDirectDetail = CreateDetailLabel(116);
            Button btnOptions = CreateButton("⚙ Connection options", 552, 100, 160, 28, Color.FromArgb(55, 85, 135));
            btnOptions.Click += (s, e) => { using (ConnectionOptionsForm f = new ConnectionOptionsForm(this)) f.ShowDialog(this); };

            Label lblTailscaleCaption = new Label { Text = "Tailscale:", Location = new Point(16, 140), AutoSize = true };
            _lblTailscale = CreateStateLabel(139);
            _lblTailscaleDetail = CreateDetailLabel(157);
            SetState(_lblTailscale, _lblTailscaleDetail, "Tailscale", new RouteState(0, "checking…"));
            SetState(_lblDirect, _lblDirectDetail, "Direct over the Internet", new RouteState(0, "starts with sharing"));

            // Tailscale is re-read every 30 s; this is for right after signing in to it or starting it.
            Button btnCheckTailscale = CreateButton("↻", 552, 141, 34, 28, Color.FromArgb(55, 70, 100));
            btnCheckTailscale.AccessibleName = "Check again";
            new ToolTip().SetToolTip(btnCheckTailscale, "Check Tailscale again");
            btnCheckTailscale.Click += async (s, e) =>
            {
                await RefreshTailscaleAsync();
                Log("[Tailscale] Checked again: " + _lblTailscale.AccessibleName);
            };

            _btnTailscale = CreateButton("📋 Copy name", 592, 141, 120, 28, Color.FromArgb(45, 95, 110));
            _btnTailscale.Visible = false;
            _btnTailscale.Click += (s, e) => OnTailscaleButtonClicked();

            // The hourly public tunnel is only a fallback for viewer PCs without Tailscale.
            _chkPublicTunnel = new CheckBox
            {
                Location = new Point(18, 181),
                AutoSize = true,
                ForeColor = Color.FromArgb(190, 205, 230),
                Font = new Font("Segoe UI", 8.6f)
            };
            _chkPublicTunnel.CheckedChanged += (s, e) => OnPublicTunnelBoxChanged();
            UpdateTunnelBox();

            grpConnect.Controls.AddRange(new Control[] { lblHostId, lblHostIdValue, _lblLan, btnCopyHostId, lblPin, _txtPin, btnGenKey, lblInternet, _lblDirect, _lblDirectDetail, btnOptions, lblTailscaleCaption, _lblTailscale, _lblTailscaleDetail, btnCheckTailscale, _btnTailscale, _chkPublicTunnel });
            Controls.Add(grpConnect);

            _btnStartStop = CreateButton("▶ Start sharing", 16, 294, 170, 34, Color.FromArgb(34, 155, 95));
            _btnStartStop.Click += async (s, e) => await ToggleServerAsync();

            _lblStatus = new Label
            {
                Text = "● Not sharing",
                Location = new Point(200, 303),
                AutoSize = true,
                Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
                ForeColor = Color.FromArgb(255, 180, 90)
            };

            _chkAutoStart = new CheckBox
            {
                Text = "Start sharing automatically when I sign in to Windows",
                Location = new Point(18, 338),
                AutoSize = true,
                ForeColor = Color.FromArgb(190, 205, 230)
            };
            _chkAutoStart.CheckedChanged += (s, e) => OnAutoStartBoxChanged();

            // Windows shows UAC (admin) prompts on the secure desktop by default, which screen capture can't see
            // and injected input can't reach - so the viewer never sees them. Ticking this (only works when the
            // Host runs as admin) moves them to the normal desktop so the viewer can see and click them. The
            // original setting is restored when the Host closes.
            _chkShowUacToViewer = new CheckBox
            {
                Text = "Show Windows admin (UAC) prompts to the viewer",
                Location = new Point(18, 362),
                AutoSize = true,
                ForeColor = Color.FromArgb(190, 205, 230)
            };
            _chkShowUacToViewer.CheckedChanged += (s, e) => OnShowUacBoxChanged();

            Controls.AddRange(new Control[] { _btnStartStop, _lblStatus, _chkAutoStart, _chkShowUacToViewer });

            GroupBox grpLog = CreateGroupBox("Activity", 16, 392, 727, 214);
            _lblStats = new Label
            {
                Text = "Viewers: 0 | Out: 0.0 KB/s | Sent: 0.0 MB",
                Location = new Point(14, 22),
                AutoSize = true,
                Font = new Font("Consolas", 9f),
                ForeColor = Color.FromArgb(150, 220, 180)
            };

            _lstLog = new ListBox
            {
                Location = new Point(14, 46),
                Size = new Size(698, 156),
                BackColor = Color.FromArgb(14, 16, 22),
                ForeColor = Color.FromArgb(200, 215, 230),
                Font = new Font("Segoe UI", 8.6f),
                BorderStyle = BorderStyle.FixedSingle,
                DrawMode = DrawMode.OwnerDrawVariable, // long lines wrap; their end used to be cut off
                IntegralHeight = false
            };
            _lstLog.MeasureItem += (s, e) =>
            {
                if (e.Index < 0) return;
                Size needed = TextRenderer.MeasureText(e.Graphics, _lstLog.Items[e.Index].ToString(), _lstLog.Font, new Size(LogTextWidth, 0), LogTextFormat);
                e.ItemHeight = Math.Min(250, needed.Height + 3);
            };
            _lstLog.DrawItem += (s, e) =>
            {
                if (e.Index < 0) return;
                bool selected = (e.State & DrawItemState.Selected) != 0;
                using (SolidBrush back = new SolidBrush(selected ? Color.FromArgb(40, 55, 85) : _lstLog.BackColor)) e.Graphics.FillRectangle(back, e.Bounds);
                TextRenderer.DrawText(e.Graphics, _lstLog.Items[e.Index].ToString(), _lstLog.Font, new Rectangle(e.Bounds.X + 4, e.Bounds.Y + 1, LogTextWidth, e.Bounds.Height), _lstLog.ForeColor, LogTextFormat);
            };

            grpLog.Controls.AddRange(new Control[] { _lblStats, _lstLog });
            Controls.Add(grpLog);
        }

        private float _fit = 1; // this window's enlargement, see WindowFit
        private int LogTextWidth { get { return (int)(668 * _fit); } } // leaves room for the scroll bar
        private const TextFormatFlags LogTextFormat = TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPrefix;

        private static Label CreateStateLabel(int y)
        {
            return new Label { Location = new Point(118, y), Size = new Size(426, 18), AutoEllipsis = true, UseMnemonic = false, Font = new Font("Segoe UI", 9.2f, FontStyle.Bold) };
        }

        private static Label CreateDetailLabel(int y)
        {
            return new Label { Location = new Point(118, y), Size = new Size(426, 17), AutoEllipsis = true, UseMnemonic = false, ForeColor = Color.FromArgb(150, 165, 190), Font = new Font("Segoe UI", 8.4f) };
        }

        /// <summary>Fills a state line; a screen reader hears the way's name with it, since the caption is a separate label.</summary>
        private static void SetState(Label state, Label detail, string way, RouteState s)
        {
            string shown = "● " + char.ToUpper(s.Text[0]) + s.Text.Substring(1);
            if (state.Text != shown) state.Text = shown;
            if (detail.Text != s.Detail) detail.Text = s.Detail;
            state.AccessibleName = s.Spoken ?? way + ": " + s.Text + (s.Detail.Length > 0 ? ". " + s.Detail : "");
            state.ForeColor = s.Level > 0 ? Color.FromArgb(120, 235, 170) : s.Level < 0 ? Color.FromArgb(255, 210, 120) : Color.FromArgb(170, 185, 210);
        }

        /// <summary>The LAN address(es) a viewer in the same office can use, for the hint next to the Host ID.</summary>
        private static string DescribeLanAddress()
        {
            List<string> lan = new List<string>();
            foreach (string ip in SmartRouteEngine.GetRawHostIps())
            {
                if (!TailscaleInfo.IsTailscaleAddress(ip) && !ip.StartsWith("169.254.")) lan.Add(ip);
            }
            return lan.Count == 0 ? "" : "on this network: " + string.Join(", ", lan.Take(2));
        }

        /// <summary>Off the UI thread: ticks the auto-start box when the sign-in task exists.</summary>
        private async Task RefreshAutoStartBoxAsync()
        {
            bool installed = await Task.Run(() => NativeInputInjector.IsUnattendedStartupTaskInstalled());
            if (IsDisposed) return;
            _updatingAutoStartBox = true;
            try { _chkAutoStart.Checked = installed; }
            finally { _updatingAutoStartBox = false; }
        }

        private void OnAutoStartBoxChanged()
        {
            if (_updatingAutoStartBox) return;
            bool want = _chkAutoStart.Checked;
            if (!NativeInputInjector.IsRunningAsAdmin())
            {
                MessageBox.Show(this, "Starting automatically at sign-in needs administrator rights.\n\nClick '🛡 Run as admin' first, then tick the box again.",
                    "TurboRemote Host", MessageBoxButtons.OK, MessageBoxIcon.Information);
                _updatingAutoStartBox = true;
                try { _chkAutoStart.Checked = !want; }
                finally { _updatingAutoStartBox = false; }
                return;
            }

            bool ok = want
                ? NativeInputInjector.InstallUnattendedAdminStartupTask(_port.ToString(), _txtPin.Text.Trim())
                : NativeInputInjector.RemoveUnattendedStartupTask();
            Log(ok
                ? (want ? "[Auto-start] This PC now starts sharing automatically when you sign in to Windows."
                        : "[Auto-start] This PC no longer starts sharing at sign-in.")
                : "[Auto-start] Windows Task Scheduler refused the change.");
            if (!ok)
            {
                _updatingAutoStartBox = true;
                try { _chkAutoStart.Checked = !want; }
                finally { _updatingAutoStartBox = false; }
            }
        }


        // ntfy.sh allows 250 messages a day per public IP and keeps them for 12 hours. Re-publishing every
        // 4 minutes (360 a day) hit that limit after ~16 hours; from then on new tunnel addresses (pinggy's
        // free tunnel changes every 60 minutes) could not be published and Internet clients only found dead
        // ones. Publish when the ticket changes, plus a keep-alive well inside the 12-hour expiry.
        private static readonly TimeSpan CloudKeepAliveInterval = TimeSpan.FromHours(3);
        private string _lastPublishedCloudKey = "";
        private DateTime _lastCloudPublishUtc = DateTime.MinValue;

        /// <summary>The names viewers can look this PC up by: the Host ID and its own domains.</summary>
        private List<string> OwnNames()
        {
            List<string> names = new List<string> { HostId };
            foreach (string d in new[] { _routes.Domain, _routes.WebMode == HostRouteSettings.WebToken || _routes.WebMode == HostRouteSettings.WebProxy ? _routes.WebDomain : "" })
            {
                string clean = DomainUpdater.CleanDomain(d);
                if (clean != null && !names.Contains(clean.ToUpperInvariant())) names.Add(clean.ToUpperInvariant());
            }
            return names;
        }

        /// <summary>The addresses beyond this PC's own ones: opened router port, peer-to-peer, web tunnel.</summary>
        private List<string> MoreAddresses()
        {
            List<string> more = new List<string>();
            PortMapper port = _portMapper;
            IPEndPoint opened = port != null && port.State == PortState.Open ? port.External : null;
            if (opened != null) more.Add(opened.ToString());
            PeerHost peer = _peerHost;
            if (peer != null) foreach (IPEndPoint ep in peer.EndPoints()) more.Add(PeerDialer.Scheme + ep);
            string web = WebAddress();
            if (web.Length > 0) more.Add(web);
            return more;
        }

        private string WebAddress()
        {
            if (_routes.WebMode == HostRouteSettings.WebProxy) return _webDoor != null ? "wss://" + _routes.WebDomain : "";
            CloudflareTunnel tunnel = _webTunnel;
            return tunnel != null ? tunnel.Url : "";
        }

        /// <summary>Any thread. Publishes shortly, together with other changes that are just happening.</summary>
        private void SchedulePublish()
        {
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action(SchedulePublish)); } catch (InvalidOperationException) { }
                return;
            }
            if (!_isRunning || IsDisposed) return;
            _publishTimer.Stop();
            // The directory takes about 250 notes a day per public address. An address that keeps changing (some
            // routers) must not use them up: after a dozen within an hour, one every 10 minutes.
            lock (_publishTimes)
            {
                while (_publishTimes.Count > 0 && DateTime.UtcNow - _publishTimes.Peek() > TimeSpan.FromHours(1)) _publishTimes.Dequeue();
                _publishTimer.Interval = _publishTimes.Count < 12 ? 1200 : 600000;
            }
            _publishTimer.Start();
        }

        /// <summary>Safe from any thread: the text boxes are read through Invoke when needed.</summary>
        private async Task PublishTicketToCloudDirectoryAsync(bool force = false)
        {
            string pin = GetPinThreadSafe();

            // The directory is found by Host ID (the machine name) + key: under a weak key anyone could read
            // this PC's addresses.
            if (IsInternetRefusedForKey(pin)) return;

            List<string> names = OwnNames();
            string ticket = SmartRouteEngine.BuildSmartConnectTicket(_port, _activePublicTunnelEndpoint, MoreAddresses());

            string publishKey = string.Join(",", names) + "|" + pin + "|" + ticket;
            if (!force && publishKey == _lastPublishedCloudKey && DateTime.UtcNow - _lastCloudPublishUtc < CloudKeepAliveInterval)
            {
                return;
            }
            _lastPublishedCloudKey = publishKey; // also keeps a second caller from publishing the same at this moment

            // Key derivation and the HTTP request (whose DNS lookup is synchronous) run off the UI thread.
            string error = null;
            foreach (string name in names)
            {
                string n = name;
                error = await Task.Run(() => SmartRouteEngine.PublishHostTicketToCloudAsync(n, pin, ticket)) ?? error;
            }
            lock (_publishTimes) _publishTimes.Enqueue(DateTime.UtcNow);
            if (error == null)
            {
                _lastCloudPublishUtc = DateTime.UtcNow;
                string ways = DescribeWays();
                string line = ways.Length == 0
                    ? "[Directory] Host ID '" + HostId + "' published for this network; no way in from the Internet is open yet."
                    : "[Directory READY] Viewers can type '" + string.Join("' or '", names) + "' with the access key from anywhere: " + ways + ".";
                if (line != _lastDirectoryLine) Log(line);
                _lastDirectoryLine = line;
            }
            else
            {
                if (_lastPublishedCloudKey == publishKey) _lastPublishedCloudKey = "";
                Log("[Directory] Publishing this PC's addresses failed (" + error + "). Viewers on this network and over Tailscale are not affected.");
            }
        }

        private string _lastDirectoryLine = "";

        /// <summary>The ways in from the Internet that are open now, for the log.</summary>
        private string DescribeWays()
        {
            List<string> ways = new List<string>();
            PeerHost peer = _peerHost;
            if (peer != null && peer.EndPoints().Count > 0) ways.Add("directly (peer-to-peer)");
            PortMapper port = _portMapper;
            if (port != null && port.State == PortState.Open) ways.Add("router port");
            if (_tailscale.IsRunning) ways.Add("Tailscale");
            if (WebAddress().Length > 0) ways.Add("web tunnel");
            if (_activePublicTunnelEndpoint.Length > 0) ways.Add("public tunnel");
            return string.Join(", ", ways);
        }

        // ------------------------------------------------------------------ direct ways, domain, web tunnel

        internal int WebDoorPort { get { return _port < 65535 ? _port + 1 : _port - 1; } }
        internal bool HasCloudflared { get { return CloudflareTunnel.FindProgram() != null; } }

        /// <summary>UI thread. The user saved the connection options.</summary>
        internal void OnRouteSettingsSaved()
        {
            _routes = HostRouteSettings.Load();
            Log("[Options] Connection options saved.");
            ApplyInternetRoutes();
            SchedulePublish();
        }

        /// <summary>
        /// UI thread. Starts, restarts or stops every way in so that it matches the options, the access key and
        /// whether this PC is sharing. Nothing here opens under a weak key.
        /// </summary>
        private void ApplyInternetRoutes()
        {
            if (IsDisposed) return;
            string key = _txtPin.Text.Trim();
            bool open = _isRunning && !IsInternetRefusedForKey(key);
            int port = _port;
            CancellationTokenSource server = _serverCts;

            string want = open && _routes.Direct ? key + "\n" + string.Join(",", OwnNames()) : null;
            if (want != _peerHostFor)
            {
                PeerHost old = _peerHost;
                _peerHost = null;
                UdpEndpoint socket = null;
                if (old != null)
                {
                    if (!_isRunning) old.Dispose(); // sharing stopped: ends its sessions too
                    else
                    {
                        // Viewers who are connected this way stay connected, as those on the other ways do.
                        socket = old.Release();
                        if (want == null) socket.Retire();
                    }
                }
                _peerHostFor = want;
                if (want != null)
                {
                    try
                    {
                        CancellationToken token = server.Token;
                        PeerHost fresh = new PeerHost(port, OwnNames(), key, link => { Task session = HandleClientSessionAsync(link, token); }, Log, socket);
                        fresh.Changed += OnRouteChanged;
                        _peerHost = fresh;
                    }
                    catch (Exception ex)
                    {
                        _peerHostFor = null;
                        Log("[Direct] Direct connections could not be started: " + ex.Message);
                    }
                }
            }

            want = open && _routes.RouterPort ? "on" : null;
            if (want != _portMapperFor)
            {
                PortMapper old = _portMapper;
                _portMapper = null;
                if (old != null) old.Stop(false);
                _portMapperFor = want;
                if (want != null)
                {
                    PortMapper fresh = new PortMapper(port, PublicIPv4, Log);
                    _portMapper = fresh;
                    fresh.Changed += OnRouteChanged;
                }
            }

            want = open && DomainUpdater.CleanDomain(_routes.Domain) != null ? _routes.Domain + "\n" + _routes.DomainProvider + "\n" + _routes.DomainSecret : null;
            if (want != _domainUpdaterFor)
            {
                DomainUpdater old = _domainUpdater;
                _domainUpdater = null;
                if (old != null) old.Dispose();
                _domainUpdaterFor = want;
                if (want != null)
                {
                    DomainUpdater fresh = new DomainUpdater(_routes.Domain, _routes.DomainProvider, _routes.DomainSecret, PublicIPv4ForDomain, PublicIPv6, Log);
                    _domainUpdater = fresh;
                    fresh.Changed += ShowDirectLineSoon;
                }
            }

            string mode = open ? _routes.WebMode : HostRouteSettings.WebOff;
            want = mode != HostRouteSettings.WebOff ? "on" : null;
            if (want != _webDoorFor)
            {
                if (_webDoor != null) { _webDoor.Dispose(); _webDoor = null; }
                _webDoorFor = want;
                if (want != null)
                {
                    CancellationToken token = server.Token;
                    Action<TurboLink> onLink = link => { Task session = HandleClientSessionAsync(link, token); };
                    try { _webDoor = new WebSocketServer(WebDoorPort, onLink); }
                    catch (SocketException ex)
                    {
                        _webDoorFor = null;
                        Log("[Web tunnel] Port " + WebDoorPort + " on this PC is in use (" + ex.Message + "); the web tunnel stays off.");
                    }
                }
            }
            bool runs = _webDoor != null && (mode == HostRouteSettings.WebQuick || mode == HostRouteSettings.WebToken);
            want = runs ? mode + "\n" + (mode == HostRouteSettings.WebToken ? _routes.WebDomain + "\n" + _routes.WebSecret : "") : null;
            if (want != _webTunnelFor)
            {
                CloudflareTunnel old = _webTunnel;
                _webTunnel = null;
                if (old != null) old.Dispose();
                _webTunnelFor = want;
                if (want != null)
                {
                    string exe = CloudflareTunnel.FindProgram();
                    if (exe == null)
                    {
                        _webTunnelFor = null; // looked for again at the next change or start
                        Log("[Cloudflare] The program cloudflared was not found on this PC. Install it (Connection options has the link), then save the options again.");
                    }
                    else
                    {
                        CloudflareTunnel fresh = new CloudflareTunnel(exe, _webDoor.Port, _routes.WebDomain, mode == HostRouteSettings.WebToken ? _routes.WebSecret : "", Log);
                        _webTunnel = fresh;
                        fresh.Changed += OnRouteChanged;
                    }
                }
            }
            ShowDirectLine();
        }

        /// <summary>Any thread. An address of one of the ways changed.</summary>
        private void OnRouteChanged()
        {
            DomainUpdater domain = _domainUpdater;
            if (domain != null) domain.CheckNow();
            ShowDirectLineSoon();
            SchedulePublish();
        }

        private void ShowDirectLineSoon()
        {
            try { if (IsHandleCreated && !IsDisposed) BeginInvoke(new Action(ShowDirectLine)); } catch (InvalidOperationException) { }
        }

        private IPAddress PublicIPv4()
        {
            PeerHost peer = _peerHost;
            if (peer != null && peer.PublicEndPoint != null) return peer.PublicEndPoint.Address;
            return peer != null ? null : StunServers.PublicAddress();
        }

        /// <summary>An address shared with the provider's other customers leads nowhere: better no IPv4 address in the domain.</summary>
        private IPAddress PublicIPv4ForDomain()
        {
            PortMapper port = _portMapper;
            if (port != null && port.State == PortState.SharedAddress && PublicIPv6() != null) return null;
            return PublicIPv4();
        }

        private static IPAddress PublicIPv6() { return LocalAddresses.PublicIPv6().FirstOrDefault(); }

        private void ShowDirectLine()
        {
            if (IsDisposed) return;
            RouteState s = DescribeDirect();
            List<string> extra = new List<string>();
            PortMapper port = _portMapper;
            if (port != null && port.State == PortState.Open) extra.Add("router port");
            if (WebAddress().Length > 0) extra.Add("web tunnel");
            DomainUpdater domain = _domainUpdater;
            if (domain != null && domain.Ok) extra.Add(_routes.Domain);
            string detail = s.Detail;
            if (extra.Count > 0) detail = (s.Level > 0 ? "Also open: " : "But open: ") + string.Join(", ", extra) + ".";
            if (domain != null && !domain.Ok) detail = (extra.Count > 0 ? detail + "  " : "") + "Not ready: " + _routes.Domain + ".";
            SetState(_lblDirect, _lblDirectDetail, "Direct over the Internet", new RouteState(s.Level, s.Text, detail));
        }

        private bool KeyTooWeak { get { return AccessKeyStore.WhyTooWeakForInternet(_txtPin.Text.Trim()) != null; } }

        internal RouteState DescribeDirect()
        {
            if (!_routes.Direct) return new RouteState(0, "off", "Viewers need another way in from the Internet.");
            if (!_isRunning) return new RouteState(0, "starts with sharing");
            if (KeyTooWeak) return new RouteState(-1, "off", "The access key is too weak for the Internet. Click 'New key'.");
            PeerHost peer = _peerHost;
            switch (peer == null ? PeerReadiness.Off : peer.Readiness)
            {
                case PeerReadiness.Ready: return new RouteState(1, "ready", "Viewers type the Host ID and the access key. Nothing to set up.");
                case PeerReadiness.Strict: return new RouteState(-1, "ready for most viewers", "This network makes it harder; a second way in helps.");
                case PeerReadiness.NoUdp: return new RouteState(-1, "not possible on this network", "It blocks direct connections, or is offline. Use another way in.");
                case PeerReadiness.NoDirectory: return new RouteState(-1, "waiting for the directory service", "It cannot be reached right now; trying again.");
                case PeerReadiness.Starting: return new RouteState(0, "checking this network…");
                default: return new RouteState(-1, "could not be started", "The activity list below says why.");
            }
        }

        internal RouteState DescribeRouter()
        {
            if (!_routes.RouterPort) return new RouteState(0, "Off");
            PortMapper port = _portMapper;
            if (port == null) return new RouteState(0, KeyTooWeak ? "Off, because the access key is too weak" : "Starts with sharing");
            switch (port.State)
            {
                case PortState.Open: return new RouteState(1, "Open: " + port.External);
                case PortState.SharedAddress: return new RouteState(-1, "Opened, but your provider shares one address between customers, so it cannot be reached. Use another way.");
                case PortState.NotSupported: return new RouteState(-1, "The router did not do it. Turn on UPnP there, or forward TCP port " + _port + " to this PC yourself.");
                default: return new RouteState(0, "Asking the router…");
            }
        }

        internal RouteState DescribeDomain()
        {
            if (_routes.Domain.Length == 0) return new RouteState(0, "No domain set");
            DomainUpdater d = _domainUpdater;
            if (d == null) return new RouteState(0, KeyTooWeak ? "Off, because the access key is too weak" : "Starts with sharing");
            return new RouteState(d.Ok ? 1 : -1, _routes.Domain + ": " + d.Status);
        }

        internal RouteState DescribeWeb()
        {
            if (_routes.WebMode == HostRouteSettings.WebOff) return new RouteState(0, "Off");
            if (!_isRunning || KeyTooWeak) return new RouteState(0, KeyTooWeak ? "Off, because the access key is too weak" : "Starts with sharing");
            if (_webDoor == null) return new RouteState(-1, "Port " + WebDoorPort + " on this PC is used by another program");
            string address = WebAddress();
            if (address.Length > 0) return new RouteState(1, "Open: " + address);
            return _webTunnel == null ? new RouteState(-1, "cloudflared is not installed on this PC") : new RouteState(0, "Opening the tunnel…");
        }

        /// <summary>
        /// True when <paramref name="key"/> must not face the Internet (no tunnel, no cloud publish). Logs why
        /// once per key. Safe from any thread.
        /// </summary>
        private bool IsInternetRefusedForKey(string key)
        {
            string weakness = AccessKeyStore.WhyTooWeakForInternet(key);
            if (weakness == null)
            {
                _lastRefusedKey = null;
                return false;
            }
            if (_lastRefusedKey != key)
            {
                _lastRefusedKey = key;
                Log("[Security] Internet access is OFF: the access key is too weak to expose to the Internet (" + weakness + "). " +
                    "LAN and direct connections still work. Click 🎲 for a random key, or type one with " + AccessKeyStore.MinInternetKeyLength +
                    "+ characters; Internet access then turns on by itself.");
            }
            return true;
        }

        /// <summary>Stores a key the user chose in the Host UI for the next start; --pin keys are for one run only.</summary>
        private void RememberAccessKey(string key)
        {
            key = (key ?? "").Trim();
            if (key.Length == 0 || key == _savedAccessKey || key == _commandLineKey) return;
            if (AccessKeyStore.Save(key))
            {
                _savedAccessKey = key;
                Log("[Security] Access key saved for the next start in " + AccessKeyStore.KeyFilePath + ".");
            }
        }

        /// <summary>UI thread.</summary>
        private void ShowListeningStatus(bool internetAllowed)
        {
            _lblStatus.Text = "● Sharing on port " + _listenPort +
                (internetAllowed ? " — LAN and Internet" : " — this network only (access key too weak for the Internet)");
            _lblStatus.ForeColor = internetAllowed ? Color.FromArgb(95, 245, 155) : Color.FromArgb(255, 210, 120);
        }

        /// <summary>UI thread. Brings the tunnel and cloud directory in line with the key now in the box.</summary>
        private void ApplyAccessKeyToInternetAccess()
        {
            if (!_isRunning) return;
            string key = _txtPin.Text.Trim();
            RememberAccessKey(key);
            bool refused = IsInternetRefusedForKey(key);
            ShowListeningStatus(!refused);
            ApplyInternetRoutes();
            if (refused)
            {
                Process tunnel = _tunnelProc;
                if (tunnel != null)
                {
                    try
                    {
                        if (!tunnel.HasExited)
                        {
                            tunnel.Kill();
                            Log("[Auto-Tunnel] Public Internet tunnel closed because the new access key is too weak.");
                        }
                    }
                    catch { }
                }
                return;
            }
            StartBuiltInPublicSshTunnel();
            SchedulePublish();
        }

        /// <summary>UI thread. Re-reads Tailscale (off the UI thread) and applies the public-tunnel decision.</summary>
        private async Task RefreshTailscaleAsync()
        {
            if (_tailscaleRefreshing || IsDisposed) return;
            _tailscaleRefreshing = true;
            try
            {
                TailscaleStatus st = await Task.Run(() => TailscaleInfo.Query());
                if (IsDisposed) return;
                _tailscale = st;
                ShowTailscaleLine(st);
                if (_isRunning)
                {
                    _tunnelWanted = _tunnelSwitch.Update(st.State, _hostClock.Elapsed);
                    ApplyTunnelPolicy();
                }
                UpdateTunnelBox();
            }
            catch { }
            finally
            {
                _tailscaleRefreshing = false;
            }
        }

        private void ShowTailscaleLine(TailscaleStatus st)
        {
            RouteState s;
            _btnTailscale.Visible = st.State == TailscaleState.Running || st.State == TailscaleState.NotInstalled;
            switch (st.State)
            {
                case TailscaleState.Running:
                    string address = !st.MagicDnsEnabled || string.IsNullOrEmpty(st.DnsName) ? st.IPv4 : st.DnsName + "  ·  " + st.IPv4;
                    s = new RouteState(1, "on", st.MagicDnsEnabled ? address : address + "  (MagicDNS is off, so names do not work)") { Spoken = TailscaleInfo.HostLine(st, Environment.MachineName) };
                    _btnTailscale.Text = "📋 Copy name";
                    break;
                case TailscaleState.Starting:
                    s = new RouteState(0, "starting…");
                    break;
                case TailscaleState.NotInstalled:
                    s = new RouteState(0, "not installed", "Optional: one more way in, for networks that block direct connections.");
                    _btnTailscale.Text = "⬇ Get Tailscale";
                    break;
                default:
                    s = new RouteState(0, "not connected", "Open the Tailscale app and sign in to use it.");
                    break;
            }
            SetState(_lblTailscale, _lblTailscaleDetail, "Tailscale", s);
        }

        private void OnTailscaleButtonClicked()
        {
            if (_tailscale.IsRunning)
            {
                string name = _tailscale.ConnectName;
                try { Clipboard.SetText(name); } catch { }
                Log("[Tailscale] Copied " + name + ". On any PC in your Tailscale account, type it (or just the Host ID) in the viewer.");
                return;
            }
            try { Process.Start("https://tailscale.com/download"); } catch { }
        }

        /// <summary>The tunnel switch wants the tunnel and the key is strong enough to face the Internet. Any thread.</summary>
        private bool WantTunnel()
        {
            if (!_tunnelWanted) return false;
            string key;
            try { key = GetPinThreadSafe(); } catch { return false; } // form closing
            return !IsInternetRefusedForKey(key);
        }

        /// <summary>UI thread. Opens or closes the public tunnel to match <see cref="WantTunnel"/>.</summary>
        private void ApplyTunnelPolicy()
        {
            if (!_isRunning) return;
            if (WantTunnel())
            {
                _tunnelStopPending = false;
                StartBuiltInPublicSshTunnel();
                return;
            }

            Process tunnel = _tunnelProc;
            bool open = false;
            try { open = tunnel != null && !tunnel.HasExited; } catch { }
            if (!open) return;

            // Never cut a viewer who is connected through the tunnel; close it once they leave.
            if (Volatile.Read(ref _tunnelSessions) > 0)
            {
                if (!_tunnelStopPending) Log("[Auto-Tunnel] The public tunnel will close when the viewer connected through it disconnects.");
                _tunnelStopPending = true;
                return;
            }

            _tunnelStopPending = false;
            try { tunnel.Kill(); } catch { }
            Log(_tunnelSwitch.IsAutomatic
                ? "[Auto-Tunnel] Public tunnel closed: Tailscale gives this PC a permanent address."
                : "[Auto-Tunnel] Public tunnel closed.");
        }

        private void UpdateTunnelBox()
        {
            _updatingTunnelBox = true;
            try
            {
                _chkPublicTunnel.Text = "Also allow viewers without Tailscale through a public tunnel (slower fallback)" +
                                        (_tunnelSwitch.IsAutomatic ? " (automatic)" : "");
                _chkPublicTunnel.Checked = _isRunning ? _tunnelWanted : TurboSettings.Get("publicTunnel", "auto") == "on";
            }
            finally
            {
                _updatingTunnelBox = false;
            }
        }

        private void OnPublicTunnelBoxChanged()
        {
            if (_updatingTunnelBox) return;
            string setting = _chkPublicTunnel.Checked ? "on" : "off";
            TurboSettings.Set("publicTunnel", setting);
            _tunnelSwitch = new TunnelAutoSwitch(setting);
            _tunnelWanted = _tunnelSwitch.Update(_tailscale.State, _hostClock.Elapsed);
            Log("[Auto-Tunnel] Public tunnel set to " + setting + " (saved for the next start).");
            ResetTunnelProblems(); // the user acted: tell them again what stands in the way
            ApplyTunnelPolicy();
            UpdateTunnelBox();
        }

        /// <summary>
        /// UI thread. Starts the tunnel if it is wanted and not running. Making its key can take seconds on first
        /// use, so that happens on a worker thread; meanwhile further starts are ignored. (Waiting on the UI thread
        /// let a second start slip in, and the first ssh.exe was then orphaned.)
        /// </summary>
        private void StartBuiltInPublicSshTunnel()
        {
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action(StartBuiltInPublicSshTunnel)); } catch (InvalidOperationException) { }
                return;
            }
            if (_tunnelStarting || IsTunnelRunning()) return;

            // Opening the tunnel exposes the key check to the whole Internet, and with Tailscale running it
            // only adds a route that dies every hour.
            if (!WantTunnel()) return;

            _tunnelStarting = true;
            Task.Run(() =>
            {
                string keyError;
                string keyPath = PublicTunnel.EnsureTunnelKey(out keyError);
                try { BeginInvoke(new Action(() => LaunchTunnelProcess(keyPath, keyError))); }
                catch (InvalidOperationException) { } // the window is closing
            });
        }

        private bool IsTunnelRunning()
        {
            try { return _tunnelProc != null && !_tunnelProc.HasExited; } catch { return false; }
        }

        /// <summary>UI thread. Second half of <see cref="StartBuiltInPublicSshTunnel"/>, once the key is there.</summary>
        private void LaunchTunnelProcess(string keyPath, string keyError)
        {
            _tunnelStarting = false;
            // Things may have changed while the key was made: sharing stopped, box unticked, key weakened.
            if (IsDisposed || !_isRunning || IsTunnelRunning() || !WantTunnel()) return;

            if (keyPath == null)
            {
                LogTunnelProblemOnce("[Auto-Tunnel] Could not create the SSH key the tunnel signs in with (" + keyError + "). Make sure the Windows 'OpenSSH Client' optional feature is installed.");
                return;
            }

            try
            {
                int port = _port;
                Log("[Auto-Tunnel] Starting background OpenSSH Public Internet TCP Relay for local port " + port + "...");
                ProcessStartInfo psi = new ProcessStartInfo
                {
                    FileName = PublicTunnel.FindOpenSshTool("ssh.exe"),
                    Arguments = PublicTunnel.BuildSshArguments(port, keyPath),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    // Our own stdin pipe, kept open: ssh neither takes it for a terminal nor sees EOF and quits.
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                Process proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
                proc.OutputDataReceived += (s, e) => ParseTunnelOutputLine(e.Data);
                proc.ErrorDataReceived += (s, e) => ParseTunnelOutputLine(e.Data);
                proc.Exited += (s, e) => OnTunnelExited(proc);
                _tunnelProc = proc;
                try
                {
                    proc.Start();
                    ChildPrograms.Tie(proc);
                }
                catch
                {
                    // A never-started Process would make the HasExited check above throw on every later attempt.
                    _tunnelProc = null;
                    throw;
                }
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                LogTunnelProblemOnce("[Auto-Tunnel] Could not start ssh.exe (" + ex.Message + "). Install the Windows 'OpenSSH Client' optional feature.");
            }
            catch (Exception ex)
            {
                LogTunnelProblemOnce("[Auto-Tunnel] Background SSH tunnel note: " + ex.Message);
            }
        }

        /// <summary>Any thread. Logs a tunnel problem unless it was already shown since the tunnel last worked.</summary>
        private void LogTunnelProblemOnce(string message)
        {
            lock (_tunnelProblemsLogged)
            {
                if (!_tunnelProblemsLogged.Add(message)) return;
            }
            Log(message);
        }

        private void ResetTunnelProblems()
        {
            lock (_tunnelProblemsLogged) { _tunnelProblemsLogged.Clear(); }
        }

        private void OnTunnelExited(Process proc)
        {
            // An old tunnel killed by Stop + quick Start must not clear the address of the new one.
            if (!ReferenceEquals(proc, _tunnelProc)) return;

            // A dead tunnel's address must not stay in the ticket the keep-alive publishes.
            string deadEndpoint = _activePublicTunnelEndpoint;
            _activePublicTunnelEndpoint = "";

            if (!IsDisposed && IsHandleCreated && !string.IsNullOrEmpty(deadEndpoint))
            {
                Log("[Auto-Tunnel] The public tunnel address " + deadEndpoint + " is gone.");
            }

            CancellationTokenSource cts = _serverCts;
            if (_isRunning && cts != null && !cts.IsCancellationRequested)
            {
                // Closed on purpose (weak key, Tailscale running, box unticked): nothing to restart.
                if (!WantTunnel()) return;

                LogTunnelProblemOnce("[Auto-Tunnel] Tunnel closed; reconnecting in 5 seconds...");
                CancellationToken token = cts.Token;
                Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(5000, token);
                        // Every start happens on the UI thread: one started from here could race one from there.
                        if (_isRunning && !token.IsCancellationRequested && !IsDisposed) BeginInvoke(new Action(ApplyTunnelPolicy));
                    }
                    catch { }
                });
            }
        }

        private void ParseTunnelOutputLine(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            // pinggy prints e.g. "tcp://abcd-1-2-3-4.run.pinggy-free.link:35793"
            string endpoint = PublicTunnel.TryParseEndpoint(line);
            if (endpoint == null)
            {
                // Show what ssh says ("Permission denied", "Could not resolve hostname"), so a tunnel that
                // fails is no longer silent. pinggy's free-tier banner is about pinggy accounts, not the PIN.
                if (line.IndexOf("Permanently added", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    line.IndexOf("not authenticated", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return;
                }
                if (line.IndexOf("expire in 60 minutes", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    Log("[Auto-Tunnel] Free pinggy tunnel: its address changes every 60 minutes; TurboRemote reconnects and re-publishes it automatically.");
                    return;
                }
                LogTunnelProblemOnce("[Auto-Tunnel] " + line.Trim());
                return;
            }

            ResetTunnelProblems(); // it works: show the next problem when it comes
            if (_activePublicTunnelEndpoint == endpoint) return;
            _activePublicTunnelEndpoint = endpoint;
            Log("[PUBLIC INTERNET TUNNEL ACTIVE] -> " + endpoint);
            // This runs on an ssh output thread: an exception here (form already closed) would
            // crash the process, so guard the cross-thread call.
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                BeginInvoke(new Action(SchedulePublish));
            }
            catch (InvalidOperationException) { }
        }

        public void ConfigureFromArgs(string[] args)
        {
            bool autoStart = true;
            for (int i = 0; i < args.Length; i++)
            {
                int argPort;
                if (args[i] == "--port" && i + 1 < args.Length && int.TryParse(args[i + 1], out argPort)) _port = argPort;
                if (args[i] == "--pin" && i + 1 < args.Length)
                {
                    _commandLineKey = args[i + 1].Trim();
                    _txtPin.Text = _commandLineKey;
                    _keyNow = _commandLineKey;
                }
                if (args[i] == "--no-autostart") autoStart = false;
            }

            if (autoStart)
            {
                Shown += async (s, e) => await StartServerAsync();
            }
        }

        private void UpdateAdminBadge()
        {
            // Either the badge or the button: a "Run as admin" button on an admin Host only invited a pointless click.
            bool isAdmin = NativeInputInjector.IsRunningAsAdmin();
            _lblAdminBadge.Visible = isAdmin;
            _btnElevate.Visible = !isAdmin;

            if (_chkShowUacToViewer != null)
            {
                // Not disabled: Windows writes disabled text in black, unreadable on this background. A click explains.
                _chkShowUacToViewer.ForeColor = isAdmin ? Color.FromArgb(190, 205, 230) : Color.FromArgb(120, 132, 155);
                _chkShowUacToViewer.Text = isAdmin
                    ? "Show Windows admin (UAC) prompts to the viewer"
                    : "Show Windows admin (UAC) prompts to the viewer (needs 'Run as admin')";
                _suppressUacBoxEvent = true;
                _chkShowUacToViewer.Checked = isAdmin && !NativeInputInjector.IsUacPromptOnSecureDesktop();
                _suppressUacBoxEvent = false;
            }
        }

        private void OnShowUacBoxChanged()
        {
            if (_suppressUacBoxEvent) return;

            if (!NativeInputInjector.IsRunningAsAdmin())
            {
                Log("[UAC] Run the Host as admin first, then tick this to show UAC prompts to the viewer.");
                _suppressUacBoxEvent = true;
                _chkShowUacToViewer.Checked = false;
                _suppressUacBoxEvent = false;
                return;
            }

            if (_chkShowUacToViewer.Checked)
            {
                int? prev;
                if (NativeInputInjector.TrySetUacPromptOnSecureDesktop(false, out prev))
                {
                    if (!_uacChangedByUs) { _uacPreviousValue = prev; _uacChangedByUs = true; }
                    Log("[UAC] UAC prompts now appear on the normal desktop; the viewer can see and click them.");
                }
                else
                {
                    Log("[UAC] Could not change the UAC setting (administrator rights needed).");
                    _suppressUacBoxEvent = true;
                    _chkShowUacToViewer.Checked = false;
                    _suppressUacBoxEvent = false;
                }
            }
            else
            {
                RestoreUacSecureDesktop();
                Log("[UAC] UAC prompts moved back to the secure desktop.");
            }
        }

        /// <summary>Puts the UAC secure-desktop setting back the way it was before this Host changed it.</summary>
        private void RestoreUacSecureDesktop()
        {
            if (!_uacChangedByUs) return;
            // Keep it off only if the user had explicitly turned it off (0) before; otherwise restore the default.
            bool onSecure = !(_uacPreviousValue.HasValue && _uacPreviousValue.Value == 0);
            int? ignored;
            NativeInputInjector.TrySetUacPromptOnSecureDesktop(onSecure, out ignored);
            _uacChangedByUs = false;
        }

        private async Task ToggleServerAsync()
        {
            if (_isRunning) StopServer();
            else await StartServerAsync();
        }

        private async Task AutoOpenFirewallAndTunnelAsync(int port, CancellationToken ct)
        {
            // 1. Automatically open Windows Firewall inbound rule (if running as Admin)
            if (NativeInputInjector.IsRunningAsAdmin())
            {
                bool fwOk = NetworkHelper.EnsureFirewallRule("TurboRemote_Host_TCP", port, "TCP");
                NetworkHelper.EnsureFirewallRule("TurboRemote_Host_UDP", SmartRouteEngine.DiscoveryUdpPort, "UDP");
                NetworkHelper.EnsureFirewallRule("TurboRemote_Host_Direct", port, "UDP");
                if (fwOk)
                {
                    Log("[Auto-Port] Windows Firewall opened automatically for TCP and UDP port " + port + " and UDP " + SmartRouteEngine.DiscoveryUdpPort + ".");
                }
            }

            // 2. Decide about the public tunnel from Tailscale's state (re-checked every 30 s by the timer). The
            //    tunnel only opens when that decision wants it and the access key is strong enough.
            try { BeginInvoke(new Func<Task>(RefreshTailscaleAsync)); } catch (InvalidOperationException) { }

            // 3. Every 4 minutes, re-publish the Cloud Rendezvous ticket if it changed (new LAN IP, PIN or Host ID)
            //    or the keep-alive is due, so Internet clients can always find this Host.
            PeerHost peer = _peerHost;
            for (int i = 0; i < 30 && peer != null && peer.Readiness == PeerReadiness.Starting; i++)
            {
                try { await Task.Delay(100, ct); } catch { return; } // its address belongs in the first note
            }
            while (_isRunning && !ct.IsCancellationRequested)
            {
                try { await PublishTicketToCloudDirectoryAsync(); }
                catch (Exception ex) { LogBlocked("publish", "[Directory] Publishing failed: " + ex.Message); }
                try
                {
                    await Task.Delay(240000, ct);
                }
                catch
                {
                    break;
                }
            }
        }

        /// <summary>
        /// Listens on IPv4 and IPv6 at once. Many providers give no public IPv4 address any more but do give IPv6,
        /// so there IPv6 is the way in without any help from outside.
        /// </summary>
        private static TcpListener OpenListener(int port)
        {
            if (Socket.OSSupportsIPv6)
            {
                TcpListener both = new TcpListener(IPAddress.IPv6Any, port);
                try
                {
                    both.Server.DualMode = true;
                    both.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                    both.Start();
                    return both;
                }
                catch (SocketException) { both.Stop(); } // IPv6 switched off in Windows: IPv4 alone
            }
            TcpListener v4 = new TcpListener(IPAddress.Any, port);
            v4.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            v4.Start();
            return v4;
        }

        private async Task StartServerAsync()
        {
            if (_isRunning) return;
            int port;
            port = _port;
            if (port < 1 || port > 65535)
            {
                MessageBox.Show("Please enter a valid TCP port (1-65535).", "Invalid Port", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            // Work on locals: after Stop + quick re-Start the fields point at the NEW listener, and the old
            // accept loop's exception must not stop that new server.
            CancellationTokenSource cts = new CancellationTokenSource();
            TcpListener listener = null;
            bool started = false;
            try
            {
                _serverCts = cts;
                listener = OpenListener(port);
                _listener = listener;
                started = true;

                // Start zero-config UDP LAN Auto-Discovery Beacon on port 9878
                SmartRouteEngine.StartLanBeaconResponder(() => port, cts.Token);

                // A fresh decision per start: the 60 s wait for a Tailscale that is still starting counts from here.
                _tunnelSwitch = new TunnelAutoSwitch(TurboSettings.Get("publicTunnel", "auto"));
                _tunnelWanted = false;
                _tunnelStopPending = false;
                _hostClock.Restart();

                _isRunning = true;
                _btnStartStop.Text = "■ Stop sharing";
                _btnStartStop.BackColor = Color.FromArgb(185, 55, 55);
                _listenPort = port;
                _lblStatus.ForeColor = Color.FromArgb(95, 245, 155);

                Log(string.Format("[Server] Sharing on port {0} (Host ID: {1}, access key: {2})", port, HostId, _txtPin.Text));
                RememberAccessKey(_txtPin.Text);
                _lastRefusedKey = null; // say again on every start why Internet access is off
                ShowListeningStatus(!IsInternetRefusedForKey(_txtPin.Text.Trim()));
                _routes = HostRouteSettings.Load();
                _lastPublishedCloudKey = "";
                ApplyInternetRoutes();

                // Open Windows Firewall, start the public tunnel when wanted, and publish the addresses to the cloud directory.
                // Pass THIS server's token so a quick Stop + Start cannot leave two publish loops running.
                CancellationToken autoToken = cts.Token;
                Task.Run(() => AutoOpenFirewallAndTunnelAsync(port, autoToken));

                TcpListener open = listener;
                Task accepting = Task.Run(() => AcceptLoopAsync(open, autoToken));
                await Task.Yield();
            }
            catch (Exception ex)
            {
                if (!started)
                {
                    // Used to be swallowed silently, leaving the user with a server that never started.
                    Log("[Server] Could not start listener on port " + port + ": " + ex.Message);
                    try { if (listener != null) listener.Stop(); } catch { }
                }
                else if (_isRunning && ReferenceEquals(listener, _listener))
                {
                    Log("[Server] Stopped: " + ex.Message);
                    StopServer();
                }
            }
        }

        /// <summary>
        /// Off the window's thread, so a busy window keeps nobody waiting. Somebody who connects and hangs up at once
        /// makes the accept itself fail; that used to stop sharing altogether until someone came to this PC.
        /// </summary>
        private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
        {
            int failures = 0;
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    failures = 0;
                }
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested) return;
                    if (!(ex is SocketException) || ++failures > 50)
                    {
                        // The listener itself is broken: open a new one.
                        Log("[Server] Listening failed (" + ex.Message + "); starting again.");
                        try { BeginInvoke(new Action(() => { if (_isRunning && ReferenceEquals(listener, _listener)) { StopServer(); Task again = StartServerAsync(); } })); }
                        catch (InvalidOperationException) { }
                        return;
                    }
                    Thread.Sleep(failures < 10 ? 5 : 200);
                    continue;
                }
                Task session = Task.Run(() => HandleClientSessionAsync(new TcpTurboLink(client), ct));
            }
        }

        private void StopServer()
        {
            try
            {
                _isRunning = false;
                if (_serverCts != null) _serverCts.Cancel();
                if (_listener != null) _listener.Stop();
                if (_tunnelProc != null && !_tunnelProc.HasExited)
                {
                    try { _tunnelProc.Kill(); } catch { }
                }
            }
            catch { }
            ApplyInternetRoutes(); // not sharing: closes them all

            _btnStartStop.Text = "▶ Start sharing";
            _btnStartStop.BackColor = Color.FromArgb(34, 155, 95);
            _lblStatus.Text = "● Not sharing";
            _lblStatus.ForeColor = Color.FromArgb(255, 180, 90);
            Log("[Server] Sharing stopped; every way in is closed.");
        }

        // Signed-in sessions, so a new sign-in can close the dead ones (see CloseSilentSessions).
        private readonly List<ClientSessionHandler> _sessions = new List<ClientSessionHandler>();
        private const int DeadSiblingSilenceMs = 5000;

        /// <summary>
        /// Every viewer pings once a second, so a session silent for over 5 s when another viewer signs in is that
        /// viewer's dead previous session (a reconnect after a dropped link). It used to linger until its 45 s
        /// watchdog, keeping any key or button it held pressed into the new session.
        /// </summary>
        private void CloseSilentSessions()
        {
            List<ClientSessionHandler> silent = new List<ClientSessionHandler>();
            lock (_sessions)
            {
                foreach (ClientSessionHandler s in _sessions)
                {
                    if (s.SilentMs > DeadSiblingSilenceMs) silent.Add(s);
                }
            }
            foreach (ClientSessionHandler s in silent)
            {
                Log("[Session] A viewer signed in; closing a session that has been silent for " + (s.SilentMs / 1000) + " s (its keys and buttons are released).");
                s.Abort();
            }
        }

        /// <summary>
        /// A place for a connection that has not signed in yet; false when too many are waiting. With a port open to the
        /// Internet, strangers could otherwise keep thousands of half-open sign-ins here.
        /// </summary>
        /// <param name="pool">Connections of one sort share a limit; null for this network, which has only the limit per address.</param>
        private bool TakeSignInPlace(string address, string pool)
        {
            lock (_signingIn)
            {
                int mine, all = 0;
                _signingIn.TryGetValue(address, out mine);
                if (pool != null) _signingIn.TryGetValue(pool, out all);
                if (mine >= MaxSigningInPerAddress || all >= MaxSigningIn) return false;
                _signingIn[address] = mine + 1;
                if (pool != null) _signingIn[pool] = all + 1;
                return true;
            }
        }

        private void FreeSignInPlace(string address, string pool)
        {
            lock (_signingIn)
            {
                foreach (string counted in new[] { address, pool })
                {
                    int n;
                    if (counted == null || !_signingIn.TryGetValue(counted, out n)) continue;
                    if (n <= 1) _signingIn.Remove(counted); else _signingIn[counted] = n - 1;
                }
            }
        }

        private async Task HandleClientSessionAsync(TurboLink client, CancellationToken ct)
        {
            string remoteEp = client.RemoteText;
            IPAddress remoteIp = client.RemoteEndPoint != null ? client.RemoteEndPoint.Address : null;
            // Every tunnel user arrives from 127.0.0.1 through the tunnel's program, so a loopback address
            // says nothing about who is connecting: a per-IP lockout there locked out all Internet users at once.
            bool knocked = client is UdpLink; // has already shown that it knows the key, and comes through no tunnel
            bool sharedAddress = !knocked && remoteIp != null && SharedAddressThrottle.IsSharedAddress(remoteIp);
            bool publicAddress = NetAddress.IsPublic(remoteIp);
            bool ownNetwork = publicAddress && remoteIp.AddressFamily == AddressFamily.InterNetworkV6 && NetAddress.IsOnOwnIPv6Network(remoteIp, LocalAddresses.All());
            bool stranger = publicAddress && !ownNetwork && !knocked;
            string remoteIpOnly = NetAddress.LockoutBucket(remoteIp, ownNetwork);

            int lockoutRemaining;
            if (!sharedAddress && BruteForceProtector.IsIpLockedOut(remoteIpOnly, out lockoutRemaining))
            {
                LogBlocked(remoteIpOnly, string.Format("[Security BLOCKED] IP {0} is locked out for {1}s due to failed attempts.", remoteIpOnly, lockoutRemaining));
                client.Close();
                return;
            }

            // A weak key keeps this PC off the Internet: that must also hold for a port somebody forwarded by hand and
            // for IPv6, where every PC has a public address.
            if (stranger && AccessKeyStore.WhyTooWeakForInternet(GetPinThreadSafe()) != null)
            {
                LogBlocked(remoteIpOnly, "[Security BLOCKED] " + remoteIpOnly + " tried to connect from the Internet. With this weak access key only this network may connect; click 'New key' for a strong one.");
                client.Close();
                return;
            }

            // Tunnels and direct connections have a limit of their own each, so a flood through one way leaves the others
            // open; this network and viewers who knocked are not part of either.
            string place = sharedAddress ? "tunnel " + remoteEp : remoteIpOnly;
            string pool = sharedAddress ? "all tunnels" : stranger ? "all direct" : null;
            bool hasPlace = TakeSignInPlace(place, pool);
            if (!hasPlace)
            {
                client.Close(); // not logged: a flood would fill the log as well
                return;
            }

            Interlocked.Increment(ref _connectedClients);
            if (sharedAddress) Interlocked.Increment(ref _tunnelSessions);
            Log("[Connect] Incoming connection from " + remoteEp);

            try
            {
                TcpTurboLink tcp = client as TcpTurboLink;
                if (tcp != null) tcp.Tune();

                using (Stream stream = client.Stream)
                using (SemaphoreSlim writeLock = new SemaphoreSlim(1, 1))
                {
                    // 1. Send 32-byte Cryptographic Challenge (16B Salt + 16B Nonce)
                    byte[] salt16 = new byte[16];
                    byte[] challenge16 = new byte[16];
                    using (RandomNumberGenerator rng = RandomNumberGenerator.Create())
                    {
                        rng.GetBytes(salt16);
                        rng.GetBytes(challenge16);
                    }

                    byte[] challengePayload = new byte[32];
                    Buffer.BlockCopy(salt16, 0, challengePayload, 0, 16);
                    Buffer.BlockCopy(challenge16, 0, challengePayload, 16, 16);
                    await TurboProtocol.SendPacketAsync(stream, writeLock, PacketType.AuthChallenge, challengePayload, ct);

                    // 2. Read Zero-Knowledge HMAC Proof from Client (PIN never sent in cleartext!). A connection that
                    //    never answers is closed: it used to stay for ever, and through the tunnel it also kept a
                    //    tunnel the Host wanted closed open. (A pending read ignores its token, so close the socket.)
                    KeyValuePair<PacketType, byte[]>? authPacket;
                    using (CancellationTokenSource signIn = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    using (signIn.Token.Register(() => { try { client.Close(); } catch { } }))
                    {
                        signIn.CancelAfter(SignInTimeoutMs);
                        try
                        {
                            authPacket = await TurboProtocol.ReadPacketAsync(stream, signIn.Token, null, TurboProtocol.MaxSignInPacket);
                        }
                        catch (Exception)
                        {
                            if (!signIn.IsCancellationRequested || ct.IsCancellationRequested) throw;
                            Log("[Security] " + remoteEp + " did not sign in within " + (SignInTimeoutMs / 1000) + " s; connection closed.");
                            return;
                        }
                    }
                    if (authPacket == null || authPacket.Value.Key != PacketType.AuthResponse || authPacket.Value.Value.Length != 32)
                    {
                        Log("[Security] Malformed challenge response from " + remoteEp);
                        return;
                    }

                    GuessThrottle.Turn turn = null;
                    if (sharedAddress || (stranger && PublicAddressThrottle.Guesses.FailureStreak >= PublicAddressThrottle.FreeFailures))
                    {
                        turn = await (sharedAddress ? SharedAddressThrottle.WaitForTurnAsync(ct) : PublicAddressThrottle.Guesses.WaitForTurnAsync(ct));
                        if (turn == null)
                        {
                            await TurboProtocol.SendPacketAsync(stream, writeLock, PacketType.AuthResult, Encoding.UTF8.GetBytes("FAIL:Host is busy checking other sign-ins from the Internet. Try again in a minute."), ct);
                            LogBlocked("busy", "[Security] Too many sign-ins from the Internet are waiting; turned away " + remoteEp + ".");
                            return;
                        }
                    }

                    SecurityContext sec = null;
                    bool keyIsRight = false;
                    try
                    {
                        sec = new SecurityContext(GetPinThreadSafe(), salt16, challenge16);
                        byte[] expectedClientProof = sec.ComputeHandshakeProof(challenge16, "CLIENT_AUTH_V2");
                        keyIsRight = TurboProtocol.ConstantTimeEquals(authPacket.Value.Value, expectedClientProof);
                        if (stranger && turn == null) turn = PublicAddressThrottle.Guesses.CountOnly();
                        if (turn != null) turn.RecordResult(keyIsRight);
                    }
                    catch
                    {
                        if (sec != null) sec.Dispose();
                        throw;
                    }
                    finally
                    {
                        // Hand the turn on now, not after the (possibly hours-long) session.
                        if (turn != null) turn.Dispose();
                    }

                    using (sec)
                    {
                        if (!keyIsRight)
                        {
                            if (sharedAddress)
                            {
                                int streak = SharedAddressThrottle.FailureStreak;
                                await TurboProtocol.SendPacketAsync(stream, writeLock, PacketType.AuthResult, Encoding.UTF8.GetBytes("FAIL:Invalid Access Key/PIN"), ct);
                                Log(string.Format("[Security ALERT] Rejected wrong access key from {0} via loopback/Internet tunnel ({1} wrong in a row; next key check waits {2}s; nobody is locked out)",
                                    remoteEp, streak, (int)SharedAddressThrottle.DelayAfterFailures(streak).TotalSeconds));
                            }
                            else
                            {
                                int fails = BruteForceProtector.RecordFailedAttempt(remoteIpOnly);
                                await TurboProtocol.SendPacketAsync(stream, writeLock, PacketType.AuthResult, Encoding.UTF8.GetBytes("FAIL:Invalid Access Key/PIN (Attempt " + fails + "/5)"), ct);
                                Log(string.Format("[Security ALERT] Rejected invalid HMAC proof from {0} (Fail #{1}/5)", remoteEp, fails));
                            }
                            return;
                        }

                        if (!sharedAddress) BruteForceProtector.ResetAttempts(remoteIpOnly);

                        // 3. Send AES-256 + HMAC-SHA256 Encrypted AuthResult back to Client
                        // Field 6 (the version) is new; older viewers read only the first fields and ignore it.
                        string machineInfo = string.Format("OK|{0}|{1}|{2}|AES-256-HMAC-SHA256|v{3}", Environment.MachineName, NativeInputInjector.IsRunningAsAdmin() ? "ADMIN" : "USER", Screen.AllScreens.Length, TurboProtocol.AppVersion);
                        await TurboProtocol.SendPacketAsync(stream, writeLock, PacketType.AuthResult, Encoding.UTF8.GetBytes(machineInfo), ct, sec);
                        Log("[Security VERIFIED] " + remoteEp + " authenticated via Zero-Knowledge PBKDF2-SHA256 & AES-256 E2EE.");

                        ClientSessionHandler session = new ClientSessionHandler(client, stream, writeLock, sec, Log, AddBytesSent, BuildElevatedRestartArgs);
                        CloseSilentSessions();
                        FreeSignInPlace(place, pool);
                        hasPlace = false;
                        lock (_sessions) { _sessions.Add(session); }
                        try
                        {
                            await session.RunAsync(ct);
                        }
                        finally
                        {
                            lock (_sessions) { _sessions.Remove(session); }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log("[Session Closed] " + remoteEp + ": " + ex.Message);
            }
            finally
            {
                if (hasPlace) FreeSignInPlace(place, pool);
                Interlocked.Decrement(ref _connectedClients);
                // The last viewer on the tunnel left: a close that was waiting for them can happen now.
                if (sharedAddress && Interlocked.Decrement(ref _tunnelSessions) == 0 && _tunnelStopPending && !IsDisposed)
                {
                    try { BeginInvoke(new Action(ApplyTunnelPolicy)); } catch (InvalidOperationException) { }
                }
                UpdateStatsLabel(0);
                try { client.Close(); } catch { }
            }
        }

        /// <summary>Command line that restarts this PC as an elevated Host with the same port and PIN.</summary>
        private string BuildElevatedRestartArgs()
        {
            if (InvokeRequired)
            {
                return (string)Invoke(new Func<string>(BuildElevatedRestartArgs));
            }
            return string.Format("--host --port {0} --pin \"{1}\"", _port, _txtPin.Text.Trim());
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // A viewer sending Alt+F4 to close a remote program closed this window instead whenever it was the
            // focused one, and the viewer lost this PC for good. Ask first; "No" is the default, so a stray
            // Enter from the viewer keeps the Host running.
            if (e.CloseReason == CloseReason.UserClosing && Volatile.Read(ref _connectedClients) > 0)
            {
                DialogResult answer = MessageBox.Show(this,
                    "A remote viewer is connected to this PC.\n\nClose TurboRemote Host and disconnect them?",
                    "TurboRemote Host", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
                if (answer != DialogResult.Yes)
                {
                    e.Cancel = true;
                    return;
                }
            }
            base.OnFormClosing(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            // Stop first so the tunnel watchdog does not schedule a restart when the tunnel is killed below.
            _isRunning = false;
            System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
            try { _publishTimer.Dispose(); } catch { }
            try { _networkTimer.Dispose(); } catch { }
            PortMapper port = _portMapper;
            try { if (_peerHost != null) _peerHost.Dispose(); } catch { }
            try { if (_domainUpdater != null) _domainUpdater.Dispose(); } catch { }
            try { if (_webTunnel != null) _webTunnel.Dispose(); } catch { }
            try { if (_webDoor != null) _webDoor.Dispose(); } catch { }
            try { if (port != null) port.Stop(true); } catch { } // the router must not keep the port open
            try { _keyApplyTimer.Dispose(); } catch { }
            try { _tailscaleTimer.Dispose(); } catch { }
            try { if (_serverCts != null) _serverCts.Cancel(); } catch { }
            try { if (_listener != null) _listener.Stop(); } catch { }
            // The ssh.exe tunnel used to outlive TurboRemote as an orphan process, keeping the public relay open.
            try { if (_tunnelProc != null && !_tunnelProc.HasExited) _tunnelProc.Kill(); } catch { }
            // Don't leave the PC with the UAC secure desktop disabled after the Host is gone.
            try { RestoreUacSecureDesktop(); } catch { }
            base.OnFormClosed(e);
        }

        // The access key as it is in the box right now, for any thread: a sign-in must not wait for the window.
        private volatile string _keyNow = "";
        private string GetPinThreadSafe() { return _keyNow; }

        private readonly Dictionary<string, DateTime> _blockedLogged = new Dictionary<string, DateTime>();

        /// <summary>One line a minute per address: somebody who keeps trying must not bury everything else.</summary>
        private void LogBlocked(string address, string message)
        {
            lock (_blockedLogged)
            {
                DateTime last;
                if (_blockedLogged.TryGetValue(address, out last) && DateTime.UtcNow - last < TimeSpan.FromMinutes(1)) return;
                if (_blockedLogged.Count > 500) _blockedLogged.Clear();
                _blockedLogged[address] = DateTime.UtcNow;
            }
            Log(message);
        }

        private void AddBytesSent(int bytes, double currentKbps)
        {
            Interlocked.Add(ref _totalBytesSent, bytes);
            UpdateStatsLabel(currentKbps);
        }

        private void UpdateStatsLabel(double kbps)
        {
            if (IsDisposed) return;
            try
            {
                BeginInvoke(new Action(() =>
                {
                    double mb = _totalBytesSent / (1024.0 * 1024.0);
                    _lblStats.Text = string.Format("Viewers: {0} | Out: {1:F1} KB/s | Sent: {2:F2} MB", _connectedClients, kbps, mb);
                }));
            }
            catch { }
        }

        private void Log(string message)
        {
            if (IsDisposed) return;
            string line = string.Format("[{0:HH:mm:ss}] {1}", DateTime.Now, message);
            try
            {
                BeginInvoke(new Action(() =>
                {
                    _lstLog.Items.Add(line);
                    if (_lstLog.Items.Count > 200) _lstLog.Items.RemoveAt(0);
                    _lstLog.TopIndex = _lstLog.Items.Count - 1;
                }));
            }
            catch { }
        }

        private static GroupBox CreateGroupBox(string title, int x, int y, int w, int h)
        {
            return new GroupBox
            {
                Text = title,
                Location = new Point(x, y),
                Size = new Size(w, h),
                ForeColor = Color.FromArgb(140, 195, 255),
                Font = new Font("Segoe UI", 9f, FontStyle.Bold)
            };
        }

        internal static Button CreateButton(string text, int x, int y, int w, int h, Color bg)
        {
            return new Button
            {
                Text = text,
                Location = new Point(x, y),
                Size = new Size(w, h),
                BackColor = bg,
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 8.6f, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
        }
    }
}
