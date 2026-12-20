using System;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using TurboCore;

namespace TurboHost
{
    /// <summary>Which ways into this PC the user wants, besides the LAN and Tailscale.</summary>
    public sealed class HostRouteSettings
    {
        public const string WebOff = "off", WebQuick = "quick", WebToken = "own", WebProxy = "proxy";

        /// <summary>Peer-to-peer: opens nothing to strangers, so it is on unless turned off.</summary>
        public bool Direct = true;
        public bool RouterPort;
        public string Domain = "", DomainProvider = DomainUpdater.None, DomainSecret = "";
        public string WebMode = WebOff, WebDomain = "", WebSecret = "";

        public static HostRouteSettings Load()
        {
            return new HostRouteSettings
            {
                Direct = TurboSettings.Get("direct", "on") != "off",
                RouterPort = TurboSettings.Get("routerPort", "off") == "on",
                Domain = TurboSettings.Get("domain", ""),
                DomainProvider = TurboSettings.Get("domainProvider", DomainUpdater.None),
                DomainSecret = SecretSettings.Get("domainSecret"),
                WebMode = TurboSettings.Get("webTunnel", WebOff),
                WebDomain = TurboSettings.Get("webTunnelDomain", ""),
                WebSecret = SecretSettings.Get("webTunnelSecret")
            };
        }

        public void Save()
        {
            TurboSettings.Set("direct", Direct ? "on" : "off");
            TurboSettings.Set("routerPort", RouterPort ? "on" : "off");
            TurboSettings.Set("domain", Domain);
            TurboSettings.Set("domainProvider", DomainProvider);
            SecretSettings.Set("domainSecret", DomainSecret);
            TurboSettings.Set("webTunnel", WebMode);
            TurboSettings.Set("webTunnelDomain", WebDomain);
            SecretSettings.Set("webTunnelSecret", WebSecret);
        }

        /// <summary>Null when complete, else what is missing, in words for the user.</summary>
        public string WhatIsMissing()
        {
            if (Domain.Length > 0)
            {
                if (DomainUpdater.CleanDomain(Domain) == null) return "'" + Domain + "' is not a domain name. Example: office.example.com";
                if (DomainProvider == DomainUpdater.DuckDns && DomainSecret.Length == 0) return "Enter your DuckDNS token (shown at the top of duckdns.org after signing in).";
                if (DomainProvider == DomainUpdater.Cloudflare && DomainSecret.Length == 0) return "Enter a Cloudflare API token that may edit the DNS of your domain.";
                if (DomainProvider == DomainUpdater.CustomUrl && !DomainSecret.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                    return "Enter your provider's update address. {ip}, {ipv6} and {domain} in it are filled in.";
            }
            if ((WebMode == WebToken || WebMode == WebProxy) && DomainUpdater.CleanDomain(WebDomain) == null)
                return "Enter the domain name of your web tunnel. Example: office.example.com";
            if (WebMode == WebToken && WebSecret.Length == 0) return "Enter the tunnel token from the Cloudflare dashboard.";
            return null;
        }
    }

    /// <summary>The Host's "Connection options": every way in, what it needs, and whether it works right now.</summary>
    public sealed class ConnectionOptionsForm : Form
    {
        private static readonly string[] ProviderNames = { "Nobody: it already points here", "DuckDNS (free)", "Cloudflare", "Another provider (update address)" };
        private static readonly string[] Providers = { DomainUpdater.None, DomainUpdater.DuckDns, DomainUpdater.Cloudflare, DomainUpdater.CustomUrl };
        private static readonly string[] WebNames = { "Off", "Cloudflare, random address (no account)", "Cloudflare, my own domain", "My own web server on this PC" };
        private static readonly string[] WebModes = { HostRouteSettings.WebOff, HostRouteSettings.WebQuick, HostRouteSettings.WebToken, HostRouteSettings.WebProxy };

        private static readonly Color Back = Color.FromArgb(18, 20, 28), Field = Color.FromArgb(30, 35, 50), Plain = Color.FromArgb(230, 235, 245);
        private static readonly Color Dim = Color.FromArgb(160, 175, 200), Good = Color.FromArgb(120, 235, 170), Warn = Color.FromArgb(255, 210, 120);

        private readonly HostMainForm _host;
        private readonly CheckBox _direct, _router;
        private readonly TextBox _domain, _domainSecret, _webDomain, _webSecret;
        private readonly ComboBox _provider, _web;
        private readonly Label _directState, _routerState, _domainState, _webState, _domainSecretLabel, _domainHelp, _webDomainLabel, _webSecretLabel, _webHelp;
        private readonly Button _getCloudflared;
        private readonly GroupBox[] _groups;
        private readonly Control[] _buttons;
        private readonly Timer _refresh;

        public ConnectionOptionsForm(HostMainForm host)
        {
            _host = host;
            HostRouteSettings now = HostRouteSettings.Load();
            Text = "Connection options";
            ClientSize = new Size(640, 602);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Back;
            ForeColor = Plain;
            Font = new Font("Segoe UI", 9f);

            Controls.Add(Note("Every way that is on works at the same time; the viewer takes the fastest one that gets through.", 16, 10, 608, 20));

            GroupBox direct = Group("Direct, nothing to set up", 34, 76);
            _direct = Check("Let viewers connect directly over the Internet (peer-to-peer)", 14, 24, now.Direct);
            _directState = State(32, 48);
            direct.Controls.AddRange(new Control[] { _direct, _directState });

            GroupBox router = Group("Direct, through a port of my router", 132, 102);
            _router = Check("Open the port on my router automatically", 14, 24, now.RouterPort);
            router.Controls.Add(Note("Anyone on the Internet then reaches this PC's key check, so keep a long access key.", 32, 46, 570, 18));
            _routerState = State(32, 65);
            router.Controls.AddRange(new Control[] { _router, _routerState });

            GroupBox domain = Group("My own domain name", 246, 146);
            domain.Controls.Add(Caption("Domain:", 14, 27));
            _domain = Box(116, 24, 200, now.Domain, "Own domain", false);
            domain.Controls.Add(Caption("Updated by:", 326, 27));
            _provider = List(404, 24, 196, ProviderNames, Array.IndexOf(Providers, now.DomainProvider), "Domain provider");
            _domainSecretLabel = Caption("Token:", 14, 59);
            _domainSecret = Box(116, 56, 484, now.DomainSecret, "Domain token", true);
            _domainHelp = Note("Viewers can type this name instead of the Host ID. It is kept pointing at this PC when your address changes.", 14, 84, 590, 18);
            _domainState = State(14, 102);
            domain.Controls.AddRange(new Control[] { _domain, _provider, _domainSecretLabel, _domainSecret, _domainHelp, _domainState });

            GroupBox web = Group("Web tunnel, for networks that block everything else", 398, 156);
            web.Controls.Add(Caption("Use:", 14, 27));
            _web = List(116, 24, 280, WebNames, Array.IndexOf(WebModes, now.WebMode), "Web tunnel");
            _getCloudflared = HostMainForm.CreateButton("⬇ Get cloudflared", 452, 22, 148, 27, Color.FromArgb(45, 95, 110));
            _getCloudflared.Click += (s, e) => { try { Process.Start("https://developers.cloudflare.com/cloudflare-one/connections/connect-networks/downloads/"); } catch { } };
            _webDomainLabel = Caption("Domain:", 14, 59);
            _webDomain = Box(116, 56, 180, now.WebDomain, "Web tunnel domain", false);
            _webSecretLabel = Caption("Token:", 306, 59);
            _webSecret = Box(356, 56, 244, now.WebSecret, "Web tunnel token", true);
            _webHelp = Note("", 14, 84, 590, 34);
            _webState = State(14, 116);
            web.Controls.AddRange(new Control[] { _web, _getCloudflared, _webDomainLabel, _webDomain, _webSecretLabel, _webSecret, _webHelp, _webState });

            Button save = HostMainForm.CreateButton("Save", 430, 562, 92, 30, Color.FromArgb(34, 155, 95));
            save.Click += (s, e) => SaveAll();
            Button close = HostMainForm.CreateButton("Close", 532, 562, 92, 30, Color.FromArgb(55, 70, 100));
            close.Click += (s, e) => Close();
            Controls.AddRange(new Control[] { direct, router, domain, web, save, close });
            CancelButton = close;

            _groups = new[] { direct, router, domain, web };
            _buttons = new Control[] { save, close };
            _provider.SelectedIndexChanged += (s, e) => ShowFields();
            _web.SelectedIndexChanged += (s, e) => ShowFields();
            ShowFields();

            _fit = WindowFit.Apply(this, 660); // with every field shown and a long explanation
            Arrange();

            _refresh = new Timer { Interval = 1000 };
            _refresh.Tick += (s, e) => ShowStates();
            _refresh.Start();
            ShowStates();
            FormClosed += (s, e) => _refresh.Dispose();
            Shown += (s, e) => WindowFit.KeepOnScreen(this);
        }

        private void ShowFields()
        {
            string provider = Providers[Math.Max(0, _provider.SelectedIndex)];
            _domainSecret.Visible = _domainSecretLabel.Visible = provider != DomainUpdater.None;
            _domainSecretLabel.Text = provider == DomainUpdater.CustomUrl ? "Address:" : "Token:";
            // A web address is easier to check when it can be read; a token is nobody else's business.
            _domainSecret.UseSystemPasswordChar = provider != DomainUpdater.CustomUrl;

            string web = WebModes[Math.Max(0, _web.SelectedIndex)];
            bool ownWeb = web == HostRouteSettings.WebToken || web == HostRouteSettings.WebProxy;
            _webDomain.Visible = _webDomainLabel.Visible = ownWeb;
            _webSecret.Visible = _webSecretLabel.Visible = web == HostRouteSettings.WebToken;
            string door = "http://127.0.0.1:" + _host.WebDoorPort;
            _webHelp.Text = web == HostRouteSettings.WebQuick ? "Needs Cloudflare's free program cloudflared on this PC. The address is new at every start; viewers find it by the Host ID."
                : web == HostRouteSettings.WebToken ? "In the Cloudflare dashboard (Networks, Tunnels), give your tunnel the public hostname above with the service " + door + "."
                : web == HostRouteSettings.WebProxy ? "Let your web server (Caddy, nginx, ...) pass the domain on to " + door + ", web sockets included."
                : "Goes through another company's server, so it is slower than the direct ways. The session stays encrypted end to end.";
            Arrange();
        }

        /// <summary>Places everything below each other: no gaps for hidden fields, and room for long explanations.</summary>
        private float _fit = 1;
        private int Px(int designed) { return (int)Math.Round(designed * _fit); }

        private void Arrange()
        {
            string provider = Providers[Math.Max(0, _provider.SelectedIndex)], web = WebModes[Math.Max(0, _web.SelectedIndex)];
            Label[] states = { _directState, _routerState, _domainState, _webState };
            _directState.Top = Px(47);
            _routerState.Top = Px(65);
            _domainHelp.Top = Px(provider != DomainUpdater.None ? 86 : 56);
            FitHeight(_domainHelp);
            _domainState.Top = _domainHelp.Bottom + Px(3);
            _webHelp.Top = web == HostRouteSettings.WebToken || web == HostRouteSettings.WebProxy ? Px(86) : Px(56);
            FitHeight(_webHelp);
            _webState.Top = _webHelp.Bottom + Px(3);

            int y = Px(36);
            for (int i = 0; i < _groups.Length; i++)
            {
                FitHeight(states[i]);
                _groups[i].Top = y;
                _groups[i].Height = states[i].Bottom + Px(10);
                y = _groups[i].Bottom + Px(10);
            }
            foreach (Control b in _buttons) b.Top = y + Px(2);
            ClientSize = new Size(ClientSize.Width, y + Px(44));
            WindowFit.KeepOnScreen(this);
        }

        private void FitHeight(Label l)
        {
            l.Height = Math.Max(Px(17), TextRenderer.MeasureText(l.Text.Length == 0 ? "X" : l.Text, l.Font, new Size(l.Width, 0), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height + 1);
        }

        private void ShowStates()
        {
            Show(_directState, _host.DescribeDirect());
            Show(_routerState, _host.DescribeRouter());
            Show(_domainState, _host.DescribeDomain());
            Show(_webState, _host.DescribeWeb());
            _getCloudflared.Visible = (_web.SelectedIndex == 1 || _web.SelectedIndex == 2) && !_host.HasCloudflared;
        }

        private void Show(Label label, RouteState state)
        {
            string text = state.Text.IndexOf(": ", StringComparison.Ordinal) > 0 ? state.Text // starts with a domain name
                        : char.ToUpper(state.Text[0]) + state.Text.Substring(1) + (state.Detail.Length > 0 ? ". " + state.Detail : "");
            label.ForeColor = state.Level > 0 ? Good : state.Level < 0 ? Warn : Dim;
            if (label.Text == text) return;
            label.Text = text;
            Arrange();
        }

        private void SaveAll()
        {
            HostRouteSettings s = new HostRouteSettings
            {
                Direct = _direct.Checked,
                RouterPort = _router.Checked,
                Domain = _domain.Text.Trim(),
                DomainProvider = Providers[Math.Max(0, _provider.SelectedIndex)],
                DomainSecret = _domainSecret.Text.Trim(),
                WebMode = WebModes[Math.Max(0, _web.SelectedIndex)],
                WebDomain = _webDomain.Text.Trim(),
                WebSecret = _webSecret.Text.Trim()
            };
            if (s.DomainProvider == DomainUpdater.DuckDns && s.Domain.Length > 0 && s.Domain.IndexOf('.') < 0) s.Domain += ".duckdns.org";
            string missing = s.WhatIsMissing();
            if (missing != null)
            {
                MessageBox.Show(this, missing, "Connection options", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (s.Domain.Length > 0) s.Domain = DomainUpdater.CleanDomain(s.Domain);
            if (s.WebDomain.Length > 0) s.WebDomain = DomainUpdater.CleanDomain(s.WebDomain) ?? s.WebDomain;
            _domain.Text = s.Domain;
            _webDomain.Text = s.WebDomain;
            s.Save();
            _host.OnRouteSettingsSaved();
            ShowStates();
        }

        // ---- controls in the Host window's style ----

        private static GroupBox Group(string title, int y, int h)
        {
            return new GroupBox { Text = title, Location = new Point(16, y), Size = new Size(608, h), ForeColor = Color.FromArgb(140, 195, 255), Font = new Font("Segoe UI", 9f, FontStyle.Bold) };
        }

        private static CheckBox Check(string text, int x, int y, bool on)
        {
            return new CheckBox { Text = text, Location = new Point(x, y), AutoSize = true, Checked = on, ForeColor = Plain, Font = new Font("Segoe UI", 9f) };
        }

        private static Label Note(string text, int x, int y, int w, int h)
        {
            return new Label { Text = text, Location = new Point(x, y), Size = new Size(w, h), ForeColor = Dim, Font = new Font("Segoe UI", 8.4f) };
        }

        private static Label State(int x, int y)
        {
            return new Label { Location = new Point(x, y), Size = new Size(602 - x, 36), ForeColor = Dim, UseMnemonic = false, Font = new Font("Segoe UI", 8.6f, FontStyle.Bold) };
        }

        private static Label Caption(string text, int x, int y)
        {
            return new Label { Text = text, Location = new Point(x, y), AutoSize = true, ForeColor = Plain, Font = new Font("Segoe UI", 9f) };
        }

        private static TextBox Box(int x, int y, int w, string text, string name, bool secret)
        {
            return new TextBox
            {
                Text = text, AccessibleName = name, Location = new Point(x, y), Width = w, BackColor = Field, ForeColor = Plain,
                BorderStyle = BorderStyle.FixedSingle, Font = new Font("Segoe UI", 9f), UseSystemPasswordChar = secret
            };
        }

        private static ComboBox List(int x, int y, int w, string[] items, int selected, string name)
        {
            ComboBox c = new ComboBox
            {
                AccessibleName = name, Location = new Point(x, y), Width = w, DropDownStyle = ComboBoxStyle.DropDownList, BackColor = Field, ForeColor = Plain, Font = new Font("Segoe UI", 9f)
            };
            c.Items.AddRange(items);
            c.SelectedIndex = Math.Max(0, selected);
            return c;
        }
    }

    /// <summary>One line of state: 1 works, 0 neutral, -1 needs attention.</summary>
    public struct RouteState
    {
        public int Level;
        /// <summary>In a few words, starting in lower case.</summary>
        public string Text;
        /// <summary>One sentence more, or "".</summary>
        public string Detail;
        /// <summary>What a screen reader says instead; null for the usual.</summary>
        public string Spoken;
        public RouteState(int level, string text, string detail = "") { Level = level; Text = text; Detail = detail; Spoken = null; }
    }
}
