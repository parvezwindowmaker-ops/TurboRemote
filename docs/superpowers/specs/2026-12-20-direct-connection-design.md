# Direct connections without Tailscale, and a faster picture — design

Date: 2026-12-20 · Asked for by the user: "a domain connection or anything which can connect directly without
Tailscale as well, all the options, the fastest and smoothest, and check the edge cases"

## Intent

A viewer types the Host ID and gets in from anywhere, with or without Tailscale, over the best way there is. The
picture keeps up with what happens on the Host. Older builds on the other PC keep working.

## Ways in

| Way | Decision |
|---|---|
| **Peer-to-peer UDP** (hole punching) | **On by default.** No setup, opens no port to strangers. Needs a meeting point: the existing ntfy directory, sealed notes only |
| Router port (NAT-PMP, then UPnP) | Off by default: it exposes the key check to the whole Internet |
| IPv6 | The Host listens on IPv4 and IPv6; public IPv6 addresses are published with the others |
| Own domain | DuckDNS, Cloudflare, any provider with an update address, or kept by the user. Also a name in the directory |
| Web socket (Cloudflare Tunnel, own web server) | For networks that only let web traffic out. Needs `cloudflared` on the Host only; not bundled and not downloaded by the app |
| Tailscale, pinggy | Unchanged |
| TCP hole punching, QUIC | Not chosen: the first works through fewer routers, the second is not part of .NET Framework |

The viewer races them all. LAN beats direct, direct beats Tailscale, and relays come last. A better kind gets a short
moment to answer (`ConnectionRace.WaitForBetter`), because a VPN often answers before the LAN has been found.

## Parts

- `TurboLinkPortable.cs`: `TurboLink`, one interface for TCP, web socket and UDP; address questions; web-socket door on
  `127.0.0.1:port+1`; tunnel programs end with the Host (job object).
- `TurboUdpPortable.cs`: `UdpEndpoint` (socket, STUN) and `UdpLink`, a reliable ordered stream: selective
  acknowledgements, loss found by packet order and time, speed control in the manner of BBR, change of path in
  mid-session. Packets that open or move a path are signed; the payload is encrypted by the session on top.
- `TurboDirectPortable.cs`: knock signalling, `PeerHost`, `PeerDialer`, `PortMapper`, `DomainUpdater`,
  `CloudflareTunnel`, DPAPI for tokens.
- `TurboCapturePortable.cs`: Desktop Duplication (GDI as fallback), `FrameEncoder`, `FramePacer`, `RemoteScreen`.
- `TurboCryptoPortable.cs`: the same packets as before, computed by Windows (`bcrypt.dll`).
- `TurboOptionsPortable.cs`: the Connection options window.

## Compatibility

- Packet format, sign-in and picture format are unchanged. Pictures use deflate's "stored" form, which old viewers read.
- New: `FrameAck` (20), sent after each picture. A viewer announces it in byte 3 of `ConfigUpdate`, which was always 0.
  Without it the Host uses the old quality rule. The Host also pings the viewer now; old viewers are not pinged.
- The directory ticket has new entries (`p2p://`, `wss://`, `[IPv6]:port`). Old viewers skip them.
- New access keys have 12 characters instead of 8: a sign-in recorded on a direct connection can be attacked offline.
  Shorter keys already in use keep working.

## Limits worth knowing

- ntfy.sh: about 250 notes a day per public address. A viewer knocks at most 4 times quickly, then every 30 s and
  slower; the Host publishes at most 12 changes in an hour, then one every 10 minutes. A new note can be read after
  1 to 2 s.
- Peer-to-peer fails between two routers that both use a new port for every destination. The Host shows "harder".
- Windows 11 ignores `timeBeginPeriod` for covered windows; `PreciseWait` uses high-resolution waitable timers.
- Windows marks a program that is not DPI-aware `HIGHDPIAWARE` in the registry (AppCompatFlags\Layers) once it has used
  Desktop Duplication. From its next start the text grew with the display scaling and the pixel positions did not. A
  manifest that says "unaware" does not prevent it. So the app is declared DPI-aware (`app.manifest`) and every window
  enlarges itself at the end of its constructor (`WindowFit`); positions set later go through `Px()`.

## Checked

- `Tests\run-tests.ps1`: new `UdpLinkTests` (simulated loss, delay, queue, moves), `DirectConnectTests`, `WaysInTests`,
  `PictureTests`, all with local stand-ins.
- By hand on 2026-12-20: STUN and the ntfy directory with throwaway names; pictures in both directions between this
  version and 2026.11.24.
- Not checked: two PCs on two real networks, a real router's UPnP, a real Cloudflare tunnel, DuckDNS and Cloudflare DNS
  accounts, a PC with public IPv6, several monitors.
