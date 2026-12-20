# ⚡ TurboRemote — Ultra-Low Bandwidth Windows Remote Suite

**TurboRemote** is a high-speed, zero-dependency, single-file Windows remote control application engineered to run smoothly even on very slow internet connections (`2G / 3G / congested Wi-Fi / long-distance WAN`) while providing full **Administrator (UAC) control**, **AES-256 End-to-End Encryption**, **Remote PowerShell**, and **Compressed File Transfer**.

👉 **The program:** [`TurboRemote.exe`](TurboRemote.exe)

---

## 📦 1. Quick Setup (Only 1 File Needed on Both PCs)

You do **not** need to install Python, .NET Core, or any third-party libraries. `TurboRemote.exe` runs natively on every Windows 10 and Windows 11 PC out of the box.

1. Copy **[`TurboRemote.exe`](TurboRemote.exe)** to both Windows computers:
   - **Host PC** (the computer you want to control remotely)
   - **Client PC** (the computer you are sitting at)
2. Double-click **`TurboRemote.exe`**. A launcher window appears with 2 buttons:
   - **🖥 Share this PC** — click this on the Host PC.
   - **⚡ Control another PC** — click this on the Client PC.

---

## 🖥 2. Setting Up the Host PC (`Share this PC`)

Once you click **🖥 Share this PC**, sharing starts right away. The **Connect to this PC** box shows everything the other PC needs:

1. **Host ID** (this PC's name, e.g. `WM-DEV-07`) with a **`📋 Copy Host ID`** button, and its LAN address.
2. **Access key**:
   - On first run the Host generates a random access key (e.g., `K9X4-M7P2-QW3E`) and saves it for your Windows user in `%LOCALAPPDATA%\TurboRemote\access_key.txt`, so it stays the same on every start. Give this key to whoever connects. A shorter key from an earlier version keeps working; **`🎲 New key`** makes a new, longer one.
   - A key you generate or type in the Host window is saved for the next start (a key passed with `--pin` is used for that run only).
   - **Internet access needs a strong key**: at least 8 characters (dashes and spaces don't count) with at least 4 different characters. With a weaker key, such as the old `2580`, the Host stays LAN-only: no way in from the Internet is opened, nothing is published, connections from Internet addresses are refused, and the log says why. Change the key while sharing and Internet access turns on or off by itself.
3. **Internet**: `● Ready` means viewers can connect directly from anywhere, without Tailscale and without any setup; otherwise the line below says why not. **`⚙ Connection options`** has the other ways in: a router port, your own domain name, a web tunnel (see Section 3, Case B).
4. **Tailscale**: `● On` with this PC's permanent Tailscale name and address, or a **Get Tailscale** button when it is not installed. **`↻`** checks Tailscale again right away (it is also re-read every 30 s), e.g. just after you sign in to it. If MagicDNS is switched off in your Tailscale account, names do not work, so the line and **`📋 Copy name`** give the Tailscale address (`100.x.y.z`) instead.
5. **Also allow viewers without Tailscale through a public tunnel**: the slower fallback tunnel (`tcp://xxxx.run.pinggy-free.link:PORT`). It opens by itself when Tailscale is **not** running on this PC; tick the box to open it anyway. The free tunnel's address changes every 60 minutes; the Host reconnects and re-publishes it on its own.

Also in the Host window:
- **`🛡 Run as admin`** (top right; hidden once the Host runs as admin) — needed to control elevated windows, Task Manager, UAC prompts, and to lock the Host's keyboard/mouse. As admin, the Host also opens Windows Firewall for its port automatically.
- **Show Windows admin (UAC) prompts to the viewer** — tick this (only works once the Host runs as admin) if the viewer sees a **frozen or dimmed screen with no dialog** whenever an admin/UAC prompt should appear. By default Windows draws UAC prompts on the *secure desktop*, which screen sharing cannot capture and the viewer cannot click. This moves them to the normal desktop so the viewer can see and answer them. It is a Windows security trade-off (the secure desktop shields the prompt from other software), so the Host puts the setting back the way it was when you close it. **Note:** elevating the Host *itself* (the first UAC prompt) still has to be answered at the remote PC, or set up without a prompt via *Start sharing automatically…* below; after that, every later UAC prompt is visible to the viewer.
- **Start sharing automatically when I sign in to Windows** — creates (or removes) a Windows Scheduled Task (`/RL HIGHEST`) that starts `TurboRemote.exe` in Host mode at every sign-in. Needs admin.
- Behind the scenes: TCP and UDP port `9876` on IPv4 and IPv6 (change it with `--port`), LAN discovery on UDP `9878`, the web tunnel's door on `127.0.0.1:9877` (only while a web tunnel is on), and your encrypted addresses published under your **Host ID** whenever they change (refreshed every 3 hours) while the key is strong enough.

---

## 🌍 3. How to Connect from the Client PC (`Control another PC`)

Type the **Host ID** and the **access key**, click **`⚡ Connect`**. The viewer tries every way at once and takes the best one that answers: local network, then direct over the Internet, then Tailscale. Tunnels through other companies' servers are only used when nothing direct answers within a few seconds. The status line shows the way in use, e.g. `LIVE · 30 fps · 850.0 KB/s · 24 ms · direct (peer-to-peer)`.

With the **Route** list you can insist on one kind (`Direct only`, `Tailscale only`, `Tunnel only`). Leave it at `Auto (fastest)` unless you are testing.

### Case A: Both PCs Are on the Same Wi-Fi / Office LAN (Fastest: `< 1 ms`, 60 FPS)
1. Open `TurboRemote.exe` on the Client PC and click **⚡ Control another PC**.
2. In the **Host ID or address** box, either:
   - Leave it as **`AUTO`** (automatically discovers the Host on your local network via UDP broadcast), **OR**
   - Type the Host's **Host ID** (e.g., `WM-DEV-07`) or **Local IP** (e.g., `192.168.1.56`). Add `:port` only if the Host uses a port other than `9876`.
3. Enter the Host's **access key** (shown in the Host window, e.g. `K9X4-M7P2-QW3E`) in the **Access key** box and click **`⚡ Connect`**.
   -*(If you ever make a typo or want to abort while connecting, click the orange **`✖ Stop / Cancel`** button to cancel immediately.)*

---

### Case B: Connecting Over the Internet (Different Wi-Fi / Anywhere in the World)

#### ⭐ Directly, with nothing to set up (no Tailscale, no account, no router settings)
1. **On the Host PC**: click **Share this PC**. When the **Internet** line says `● Ready`, it works.
2. **On the Client PC**: type the **Host ID** and the **access key**, click **`⚡ Connect`**.

Both PCs send to each other at the same moment, so both routers let the connection through ("peer-to-peer"). The pictures travel straight between the two PCs; only a small encrypted note ("here I am") goes through the directory service. Nothing is opened to strangers. When the viewer changes networks during a session, the session continues if the Host's router allows it; otherwise it reconnects by itself within seconds.

It does not work between every pair of networks. Some company networks block it, and some mobile and office routers use a new address for every destination; the Host line says so when it sees that. Then add one of these, under **`⚙ Connection options`** on the Host. All ways that are on work at the same time, and viewers always just type the Host ID:

| Way | What you need | Good to know |
| :--- | :--- | :--- |
| **Direct (peer-to-peer)**, on by default | Nothing | The fastest way over the Internet |
| **Router port** | A router with UPnP or NAT-PMP, or a port forwarded by hand (TCP `9876`) | Says so when your provider shares one address between customers, where no port can be opened |
| **IPv6**, automatic | IPv6 on both sides, and the Host's router or firewall lets TCP `9876` in | Also works where the provider shares one IPv4 address |
| **My own domain** | A domain: free from DuckDNS, at Cloudflare, or at any provider with an update address | Viewers can type `office.example.com`; it is kept pointing at your PC |
| **Tailscale** | The free [Tailscale](https://tailscale.com/download) app on both PCs, same account | A permanent private address, also between difficult networks |
| **Web tunnel (Cloudflare)** | The free program [cloudflared](https://developers.cloudflare.com/cloudflare-one/connections/connect-networks/downloads/) on the Host only | Gets out of networks that allow nothing but web pages; slower, because it goes through Cloudflare |
| **Public tunnel (pinggy)** | Nothing | Last resort; its address changes every hour |

#### Your own domain name
Open **`⚙ Connection options`** → **My own domain name**, type the name and choose who updates it:
- **DuckDNS (free)**: sign in at [duckdns.org](https://www.duckdns.org), add a name, and copy the token from the top of the page.
- **Cloudflare**: create an API token with the permission *Zone → DNS → Edit* for your domain.
- **Another provider**: paste the update address from its help page. `{ip}`, `{ipv6}` and `{domain}` in it are filled in; `https://user:password@...` works.
- **Nobody**: the name already points here, for example because your router updates it.

Viewers can then type the domain instead of the Host ID. Through the directory it finds every way in, including peer-to-peer; the plain address behind it needs an open router port. Tokens are stored encrypted for your Windows user.

#### Web tunnel with your own domain
Either **Cloudflare, my own domain**: in the Cloudflare dashboard create a tunnel, give it a public hostname with the service `http://127.0.0.1:9877`, and paste its token. Or **My own web server on this PC**: let Caddy, nginx or similar pass the domain on to `http://127.0.0.1:9877`, web sockets included. Viewers need nothing in either case, and a company proxy set in Windows is used.

#### Tailscale
1. **Install [Tailscale](https://tailscale.com/download) on the Host PC and on the Client PC**, and **sign in to the same Tailscale account** on both.
2. **On the Host PC**: the **Tailscale** line shows `● On` and the PC's permanent name. If it says `Not connected`, open the Tailscale app and sign in.
3. **On the Client PC**: type the Host's **Host ID** and the **access key**, as always.
4. While Tailscale runs, the Host keeps the public tunnel below switched **off**. To be reachable over Tailscale and the LAN only, also turn off **Direct** in the connection options.

> **Sessions reconnect by themselves.** If the connection drops (Wi-Fi switch, network change, the Host PC restarting its network), the viewer keeps the last picture on screen, shows *Connection lost — reconnecting…*, and retries every few seconds until the session is back. Click **`✖ Stop reconnecting`** to give up. A wrong access key is never retried. A connection that goes silent is noticed within 20 s by the viewer and 45 s by the Host (10 s on both sides for peer-to-peer). When Windows reports that the network is back, the viewer tries at once.

#### Fallback: Built-In Public Tunnel (address changes every hour)
1. **On the Host PC**: the tunnel opens by itself when Tailscale is **not** running on the Host. With Tailscale running, tick **`Also allow viewers without Tailscale through a public tunnel`** in the **Connect to this PC** box (the choice is remembered).
   - This uses Windows' built-in OpenSSH Client (`ssh.exe`) in the background to open a public TCP relay (`tcp://xxxx.run.pinggy-free.link:PORT`). On first use it creates its own sign-in key in `%LOCALAPPDATA%\TurboRemote\tunnel_ed25519`. If the log says `ssh.exe` could not be started, add the **OpenSSH Client** optional feature in Windows Settings.
   - Within 3–5 seconds, the Host log will show:
     `[PUBLIC INTERNET TUNNEL ACTIVE] -> xxxx.run.pinggy-free.link:12345`
     `[Directory READY] Viewers can type 'YOUR-PC-NAME' with the access key from anywhere: ... public tunnel.`
   - If the log instead says `Internet access is OFF: the access key is too weak...`, click **`🎲 New key`** (or type a stronger key) and the tunnel starts by itself.
2. **On the Client PC**:
   - Type the Host's **Host ID** (e.g., `WM-DEV-07`) into **Host ID or address**. The tunnel address itself works too, but it changes every hour, so the Host ID is the better choice.
   - Enter the Host's **access key** and click **`⚡ Connect`**. Finding a Host by its Host ID needs this TurboRemote version (or newer) on both PCs.
   - pinggy cuts the free tunnel every 60 minutes. The viewer then reconnects on its own (by Host ID) through the tunnel's new address.

---

## ⚡ 4. Choosing the Picture Quality (Top Bar)

You can switch quality live during a session from the **Quality** list:

| Quality | Resolution | Color Mode | Target FPS | Best For |
| :--- | :---: | :---: | :---: | :--- |
| **`Auto` (Default)** | `100%` (smaller on very slow links) | Color | up to `60 FPS` | **Recommended.** Measures the link all the time; see below. |
| **`2G`** | `42%` | 16-Level Grayscale | `22 FPS` | Extreme slow internet (`10–25 KB/s`), mobile hotspot, or heavy packet loss. |
| **`3G`** | `55%` | Color (JPEG Q=35) | `32 FPS` | Weak Wi-Fi or long-distance international connections. |
| **`4G`** | `75%` | Color (JPEG Q=52) | `45 FPS` | Everyday remote work over standard internet. |
| **`LAN`** | `100%` (Full HD) | Color (JPEG Q=78) | `60 FPS` | Local LAN or high-speed fiber internet. |

**How `Auto` works.** Every picture is sized to what the link carries in a few hundredths of a second. A large change appears at once, a little softer, and is sharpened as soon as it rests (about a quarter of a second). The viewer confirms each picture, so at most a few are on the way and a click never waits behind old pictures. Both PCs need version 2026.12.20 or newer for this; with an older one on the other side, everything works as it did before.

**Capture.** The graphics card reports what changed on the screen, so a still screen costs no processor time and no bandwidth (`0.0 KB/s`). Where that is not available (remote desktop sessions, rotated monitors), the older and slower way is used by itself.

Measured with `Tests\bench\run-bench.ps1 -Only LiveBench` on a two-core laptop (i3-10110U, 1920x1080) that ran the Host, the viewer side and the test window all at once; a page of text scrolling over most of the screen, over simulated links:

| Link | Pictures per second: before → now | Age of the picture when seen (median): before → now | Host processor use (of one core): before → now |
| :--- | :---: | :---: | :---: |
| LAN | 9 → **32** | 110 → **41 ms** | 57% → 54% |
| 100 Mbit/s, 20 ms round trip | 8 → **30** | 148 → **65 ms** | 105% → 56% |
| 20 Mbit/s, 40 ms | 8 → **21** | 247 → **115 ms** | 108% → 39% |
| 5 Mbit/s, 80 ms | 7 → **11** | 335 → **194 ms** | 100% → 40% |

"Before" is version 2026.11.24. On two separate PCs, each has only its own share of the work.

---

## 🛠 5. Built-In Remote Tools & Shortcuts

### Session Toolbar (Viewer, shown while connected)
- **`↻ Refresh`**: Sends a fresh full picture of the remote screen.
- **`📋 Send clipboard` / `📥 Get clipboard`**: Copies clipboard text to or from the remote PC.
- **`🔒 Lock host input`**: Locks the physical mouse and keyboard on the Host PC (requires Host running as Admin).
- **`🛡 Restart host as admin`**: Restarts the Host in Administrator mode (someone at the Host confirms the UAC prompt).
- **`Screen 1 / 2 / …`**: Switches between the Host's monitors (shown only when the Host has more than one).
- Task Manager and Show Desktop need no buttons: press `Ctrl+Shift+Esc` or `Win+D` and they happen on the remote PC.

### Workspace Tabs
1. **🖥 Remote Desktop**: Real-time view of the changed parts of the screen with `120 Hz` mouse tracking and full keyboard injection.
2. **💻 PowerShell**: Run administrative PowerShell commands instantaneously using `< 1 KB` of compressed text—works even when video bandwidth is near zero.
3. **📁 Files**: Browse remote folders (double-click any `[DIR]` to open), upload local files to the Host, and download remote files to your `Downloads\TurboRemote` folder with automatic stream compression.

### Keyboard in the Remote Desktop
While the remote screen has keyboard focus (click it once), **every key goes to the remote PC**, including the Windows key and Win+combos, `Alt+Tab`, `Ctrl+Tab`, `Ctrl+Esc`, `Alt+Space`, `Alt+F4` and `Print Screen`. Switching tabs, using the toolbar, or clicking another program moves the keyboard back to your PC as expected.
- **No stuck keys:** whenever the remote screen loses focus (another tab, `Alt+Tab` away, a dialog), any key or mouse button you were still holding is released on the remote PC. If the connection drops, the Host releases them itself.
- **Caps / Num / Scroll Lock** work on your PC as usual, and the remote PC is kept in the same state.
- **Stays on your PC:** `Win+L` (locks *your* PC; a locked remote PC could not be unlocked through TurboRemote), volume and media keys, and `Ctrl+Alt+Del` (Windows never lets a program capture it).
- If a viewer sends `Alt+F4` while the TurboRemote Host window itself is focused, the Host asks before closing (`No` is the default), so the remote PC isn't lost by accident.

---

## 🔒 6. Security Architecture

- **Zero-Knowledge Challenge-Response Handshake**: Your PIN/Access Key is **never** sent over the network. The Host sends a 32-byte random salt + challenge, and both sides derive a 512-bit key using **PBKDF2-SHA256 (`15,000 iterations`)**.
- **AES-256-CBC + Encrypt-Then-MAC (`HMAC-SHA256`)**: Every screen frame, mouse click, keystroke, PowerShell output, and file chunk is encrypted with AES-256 (fresh CSPRNG IV per packet) and verified with HMAC-SHA256.
- **Anti-Replay**: Every packet embeds an authenticated 64-bit sequence counter to block replay attacks.
- **Brute-Force Protection**:
  - LAN, Tailscale and direct connections: any IP that enters a wrong key 5 times is locked out for 5 minutes (for IPv6, the whole `/64` network of that customer). Connections that have not signed in are limited in number and closed after 20 seconds.
  - Direct connections from public addresses have a common limit on top: after 10 wrong keys in a row from anywhere, checks are spaced out in the same way as for tunnels below.
  - Internet tunnel (and anything else arriving from `127.0.0.1`): every tunnel user shares the address `127.0.0.1`, so nobody is locked out by address. Instead keys are checked one at a time, and after repeated wrong keys the checks are spaced out (1, 2, 4, 8, 16, then 30 seconds), so the whole Internet together gets at most one guess every 30 seconds. A user with the right key still gets in at their turn, which clears the slowdown; 10 quiet minutes clear it too. While someone floods the tunnel with sign-ins, others may see "Host is busy" and need to retry.
- **Strong Keys for the Internet**: Every Host gets its own random access key; a weak key keeps the Host off the Internet (see Section 2).
- **Peer-to-peer without open doors**: the Host answers only to viewers whose "knock" is sealed with a key derived from Host ID + access key; a port scan gets no answer. The packets that open or move a path are signed, and the session on top has the same sign-in and encryption as every other way.
- **Web tunnel**: its door listens on `127.0.0.1` only and refuses web pages. Cloudflare or your web server sees encrypted data only.
- **Private Host ID Directory**: The cloud directory entry is found and encrypted with a key derived from Host ID + access key through PBKDF2-SHA256 (`100,000 iterations`), so neither the directory service nor anyone else can test access keys quickly offline.

---

## 💻 7. Command-Line Automation & Verification

You can also launch `TurboRemote.exe` directly via command line or batch scripts:

```powershell
# Start directly in Host Server mode on port 9876 with this user's saved access key:
.\TurboRemote.exe --host --port 9876

# ...or with a specific access key for this run only:
.\TurboRemote.exe --host --port 9876 --pin K9X4-M7P2-QW3E

# Start directly in Viewer Client mode and auto-connect to a Host:
.\TurboRemote.exe --client --connect WM-DEV-07 --port 9876 --pin K9X4-M7P2-QW3E

# Run the built-in automated diagnostic self-test (Screen Capture + AES-256 E2EE + Internet hardening checks):
.\TurboRemote.exe --self-test
```

Advanced: environment variables move what TurboRemote uses (the tests use them to run in a sandbox):
- `TURBOREMOTE_DATA_DIR` — the folder for `settings.txt`, `access_key.txt` and the tunnel key (default `%LOCALAPPDATA%\TurboRemote`).
- `TURBOREMOTE_OPENSSH_DIR` — a folder with `ssh.exe` and `ssh-keygen.exe` to use instead of Windows' OpenSSH Client.
- `TURBOREMOTE_DIRECTORY_URL` — the cloud directory instead of `https://ntfy.sh/`, e.g. your own ntfy server.
- `TURBOREMOTE_STUN` — the servers that tell a PC its public address, as `host:port,host:port`; `off` for none.
- `TURBOREMOTE_CLOUDFLARED` — the full path of `cloudflared.exe`.
- `TURBOREMOTE_UI_SCALE` — the size of TurboRemote's windows, e.g. `1.25`, instead of Windows' display scaling.

Tests: `powershell -ExecutionPolicy Bypass -File .\Tests\run-tests.ps1` (about 15 minutes; `-Only Udp*` for some). They use local stand-ins for every outside service.
