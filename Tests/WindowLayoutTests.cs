using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Forms;
using Microsoft.Win32;
using TurboCore;

// Every button of the real program is where a user can reach it: inside its window, above the taskbar, on no other
// button. Checked twice, because Windows changes how it scales a program after that has captured the screen once: the
// text then grew and the buttons stayed where they were.
class WindowLayoutTests
{
    const string FlagsKey = @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers";

    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

    static Rectangle Place(AutomationElement e)
    {
        System.Windows.Rect r = e.Current.BoundingRectangle;
        return r.IsEmpty ? Rectangle.Empty : Rectangle.FromLTRB((int)r.Left, (int)r.Top, (int)r.Right, (int)r.Bottom);
    }

    /// <summary>Returns the window's size; every name in <paramref name="expected"/> must belong to a control that can be used.</summary>
    static Size Look(string name, IntPtr h, params string[] expected)
    {
        Rectangle room = Screen.PrimaryScreen.WorkingArea, window = Place(AutomationElement.FromHandle(h));
        List<string> wrong = new List<string>();
        if (window.Bottom > room.Bottom + 8 || window.Right > room.Right + 8 || window.Top < room.Top - 8) wrong.Add("window " + window + " beyond the usable screen " + room);
        List<KeyValuePair<string, Rectangle>> buttons = new List<KeyValuePair<string, Rectangle>>();
        HashSet<string> missing = new HashSet<string>(expected);
        foreach (AutomationElement e in AutomationElement.FromHandle(h).FindAll(TreeScope.Descendants, System.Windows.Automation.Condition.TrueCondition))
        {
            try
            {
                ControlType t = e.Current.ControlType;
                if (t != ControlType.Button && t != ControlType.CheckBox && t != ControlType.ComboBox && t != ControlType.Edit) continue;
                Rectangle r = Place(e);
                string n = e.Current.Name;
                if (r.Width < 2 || e.Current.IsOffscreen) continue;
                // Parts of Windows' own controls (title bar, scroll bars, the arrow of a list) are not ours to place.
                if (t == ControlType.Button)
                {
                    AutomationElement parent = TreeWalker.ControlViewWalker.GetParent(e);
                    ControlType p = parent == null ? null : parent.Current.ControlType;
                    if (p == ControlType.TitleBar || p == ControlType.ScrollBar || p == ControlType.ComboBox || p == ControlType.Header) continue;
                }
                if (r.Bottom > window.Bottom || r.Right > window.Right || r.Bottom > room.Bottom) { wrong.Add("'" + n + "' cut off at " + r); continue; }
                missing.RemoveWhere(m => n.Contains(m));
                if (t == ControlType.Button) buttons.Add(new KeyValuePair<string, Rectangle>(n, r));
            }
            catch (ElementNotAvailableException) { }
        }
        for (int i = 0; i < buttons.Count; i++)
            for (int j = i + 1; j < buttons.Count; j++)
                if (buttons[i].Value.IntersectsWith(buttons[j].Value)) wrong.Add("'" + buttons[i].Key + "' on '" + buttons[j].Key + "'");
        wrong.AddRange(missing.Select(m => "'" + m + "' not visible"));
        TestKit.Check(name + ": every button can be reached", wrong.Count == 0, wrong.Count == 0 ? window.Width + "x" + window.Height + ", " + buttons.Count + " buttons" : string.Join("; ", wrong));
        return window.Size;
    }

    static void Select(IntPtr h, string tab)
    {
        foreach (AutomationElement e in AutomationElement.FromHandle(h).FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem)))
            if (e.Current.Name.Contains(tab)) ((SelectionItemPattern)e.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        Thread.Sleep(600);
    }

    static Size HostWindows(string when, bool capture)
    {
        int port = TestKit.FreePort();
        Process host = TestKit.StartApp("--host --port " + port + " --pin 2580");
        try
        {
            TestKit.WaitUntil(() => Uia.HasName(Uia.Window(host), "Stop sharing"), 20000);
            Thread.Sleep(2500);
            IntPtr h = Uia.Window(host);
            Size size = Look("Host" + when, h, "Run as admin", "Copy Host ID", "New key", "Connection options", "Stop sharing", "Start sharing automatically", "Show Windows admin");

            new Thread(() => { try { Uia.Invoke(h, "Connection options"); } catch { } }) { IsBackground = true }.Start();
            AutomationElement options = null;
            TestKit.WaitUntil(() => (options = AutomationElement.RootElement.FindFirst(TreeScope.Descendants, new AndCondition(
                new PropertyCondition(AutomationElement.ProcessIdProperty, host.Id), new PropertyCondition(AutomationElement.NameProperty, "Connection options"),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Window)))) != null, 8000);
            Thread.Sleep(1200);
            if (options == null) TestKit.Check("the Connection options window opens" + when, false, null);
            else
            {
                IntPtr o = new IntPtr(options.Current.NativeWindowHandle);
                Look("Connection options" + when, o, "Let viewers connect directly", "Open the port on my router", "Own domain", "Save", "Close");
            }

            if (capture)
            {
                using (FakeViewer v = FakeViewer.Connect("127.0.0.1", port, "2580"))
                {
                    v.SendSettings(4, true);
                    TestKit.Check("the Host captures the screen", TestKit.WaitUntil(() => v.Pictures > 0, 8000, 50), null);
                    Thread.Sleep(500);
                }
            }
            return size;
        }
        finally { TestKit.Kill(host); }
    }

    static void ViewerWindows()
    {
        int port = TestKit.FreePort();
        using (FakeHost host = new FakeHost(port, "2580", "FAKE-PC") { AuthResultOverride = "OK|FAKE-PC|USER|2|AES-256-HMAC-SHA256|v" + TurboProtocol.AppVersion })
        {
            Process viewer = TestKit.StartApp("--client --connect 127.0.0.1 --port " + port + " --pin 2580");
            try
            {
                TestKit.WaitUntil(() => host.SessionsAccepted == 1 && Uia.WindowTitle(viewer).Contains("FAKE-PC"), 20000);
                Thread.Sleep(1500);
                IntPtr h = Uia.Window(viewer);
                Look("viewer, connected", h, "Disconnect", "Refresh", "Send clipboard", "Get clipboard", "Lock host input", "Restart host as admin", "Route");
                Select(h, "PowerShell");
                Look("viewer, PowerShell tab", h, "Execute", "PowerShell command");
                Select(h, "Files");
                Look("viewer, Files tab", h, "List Remote Files", "Upload File to Host", "Download Selected");
            }
            finally { TestKit.Kill(viewer); }
        }
    }

    static int Main(string[] args)
    {
        SetProcessDPIAware(); // real pixels, whatever the display scaling
        TestKit.Init(args);
        File.WriteAllText(Path.Combine(TestKit.SandboxDir, "settings.txt"), "publicTunnel=off\r\n");

        // A copy under a path Windows has never seen, so it starts without Windows' flag.
        string fresh = Path.Combine(TestKit.SandboxDir, "TurboRemote.exe");
        File.Copy(TestKit.ExePath, fresh);
        TestKit.ExePath = fresh;
        try
        {
            Process launcher = TestKit.StartApp("");
            try
            {
                TestKit.WaitUntil(() => Uia.Window(launcher) != IntPtr.Zero, 10000);
                Thread.Sleep(1000);
                Look("launcher", Uia.Window(launcher), "Share this PC", "Control another PC");
            }
            finally { TestKit.Kill(launcher); }

            Size first = HostWindows("", true);
            Thread.Sleep(1500);
            Size second = HostWindows(", started again after a capture", false);
            TestKit.Check("the Host window is the same size after a capture", first == second, first + " and " + second);
            ViewerWindows();

            Environment.SetEnvironmentVariable("TURBOREMOTE_UI_SCALE", "2.5"); // more than this screen can hold
            HostWindows(" at 250%", false);
            Environment.SetEnvironmentVariable("TURBOREMOTE_UI_SCALE", null);
        }
        finally
        {
            // Windows' note about the copy, which is deleted with the sandbox.
            try { using (RegistryKey k = Registry.CurrentUser.OpenSubKey(FlagsKey, true)) if (k != null) k.DeleteValue(fresh, false); } catch { }
        }
        return TestKit.Summary();
    }
}
