// TopSticky - keep any window above all others.
// Targets C# 5 so it builds with the compiler that ships with Windows (see build.cmd).
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyTitle("TopSticky")]
[assembly: System.Reflection.AssemblyProduct("TopSticky")]
[assembly: System.Reflection.AssemblyVersion("1.0.0.0")]

namespace TopSticky
{
    static class Program
    {
        public static readonly int ShowMessage = Native.RegisterWindowMessage("TopSticky.Show");

        [STAThread]
        static void Main()
        {
            bool first;
            using (new Mutex(true, "TopSticky.SingleInstance", out first))
            {
                if (!first)
                {
                    // Already running (probably in the tray): bring that one up instead.
                    Native.AllowSetForegroundWindow(-1);
                    Native.PostMessage((IntPtr)0xFFFF, ShowMessage, IntPtr.Zero, IntPtr.Zero);
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm());
            }
        }
    }

    public class WindowInfo
    {
        public IntPtr Handle;
        public string Title;
        public string App;      // e.g. "chrome"
        public string Profile;  // browser profile name, or ""
        public bool TopMost;
    }

    /// <summary>Finds windows and changes their always-on-top state.</summary>
    public static class Windows
    {
        static readonly HashSet<string> ShellClasses = new HashSet<string> {
            "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
            "XamlExplorerHostIslandWindow", "Windows.UI.Core.CoreWindow"
        };

        public static List<WindowInfo> List()
        {
            var result = new List<WindowInfo>();
            Native.EnumWindows(delegate(IntPtr h, IntPtr l)
            {
                if (IsPinnable(h)) result.Add(Describe(h));
                return true;
            }, IntPtr.Zero);
            return result;
        }

        public static bool IsPinnable(IntPtr h)
        {
            if (h == IntPtr.Zero || !Native.IsWindowVisible(h)) return false;
            uint pid;
            Native.GetWindowThreadProcessId(h, out pid);
            if (pid == Native.GetCurrentProcessId()) return false;

            int ex = Native.GetWindowLong(h, Native.GWL_EXSTYLE);
            bool appWindow = (ex & Native.WS_EX_APPWINDOW) != 0;
            if (!appWindow && (ex & (Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE)) != 0) return false;
            if (!appWindow && Native.GetWindow(h, Native.GW_OWNER) != IntPtr.Zero) return false;

            int cloaked; // hidden store apps and windows on other virtual desktops
            if (Native.DwmGetWindowAttribute(h, Native.DWMWA_CLOAKED, out cloaked, 4) == 0 && cloaked != 0) return false;

            var cls = new StringBuilder(256);
            Native.GetClassName(h, cls, cls.Capacity);
            return !ShellClasses.Contains(cls.ToString()) && GetTitle(h).Length > 0;
        }

        public static WindowInfo Describe(IntPtr h)
        {
            string exe = GetExePath(h);
            return new WindowInfo {
                Handle = h,
                Title = GetTitle(h),
                App = exe.Length > 0 ? Path.GetFileNameWithoutExtension(exe) : "?",
                Profile = BrowserProfiles.NameFor(h, exe),
                TopMost = IsTopMost(h)
            };
        }

        public static string GetTitle(IntPtr h)
        {
            var sb = new StringBuilder(512);
            Native.GetWindowText(h, sb, sb.Capacity);
            return sb.ToString().Trim();
        }

        public static bool IsTopMost(IntPtr h)
        {
            return (Native.GetWindowLong(h, Native.GWL_EXSTYLE) & Native.WS_EX_TOPMOST) != 0;
        }

        /// <summary>Returns null on success, otherwise a message for the user.</summary>
        public static string SetTopMost(IntPtr h, bool on)
        {
            if (!Native.IsWindow(h)) return "That window has been closed.";
            if (Native.IsHungAppWindow(h)) return "That window is not responding.";
            bool ok = Native.SetWindowPos(h, (IntPtr)(on ? -1 : -2), 0, 0, 0, 0,
                Native.SWP_NOSIZE | Native.SWP_NOMOVE | Native.SWP_NOACTIVATE);
            int error = Marshal.GetLastWin32Error();
            if (ok && IsTopMost(h) == on) return null;
            if (error == 5) return "Windows blocked this: that app runs as administrator. Run TopSticky as administrator too.";
            return "The window refused the change.";
        }

        public static string GetExePath(IntPtr h)
        {
            uint pid;
            Native.GetWindowThreadProcessId(h, out pid);
            IntPtr p = Native.OpenProcess(0x1000 /* QUERY_LIMITED_INFORMATION */, false, pid);
            if (p == IntPtr.Zero) return "";
            try
            {
                var sb = new StringBuilder(1024);
                int size = sb.Capacity;
                return Native.QueryFullProcessImageName(p, 0, sb, ref size) ? sb.ToString() : "";
            }
            finally { Native.CloseHandle(p); }
        }

        public static Bitmap GetIcon(IntPtr h)
        {
            IntPtr icon = IntPtr.Zero;
            foreach (int kind in new[] { 1, 2, 0 }) // big, small2, small
            {
                if (icon != IntPtr.Zero) break;
                Native.SendMessageTimeout(h, 0x7F /* WM_GETICON */, (IntPtr)kind, IntPtr.Zero, 2, 50, out icon);
            }
            if (icon == IntPtr.Zero) icon = Native.GetClassLongPtr(h, -14);
            try
            {
                if (icon != IntPtr.Zero)
                    using (Icon i = Icon.FromHandle(icon)) return i.ToBitmap();
                using (Icon i = Icon.ExtractAssociatedIcon(GetExePath(h))) return i.ToBitmap();
            }
            catch (Exception) { return SystemIcons.Application.ToBitmap(); }
        }
    }

    /// <summary>
    /// Works out which browser profile a window belongs to. Chromium browsers give each
    /// profile's windows an AppUserModelID like "Chrome.UserData.Profile1"; the friendly
    /// name for "Profile 1" is in the browser's "Local State" file.
    /// </summary>
    public static class BrowserProfiles
    {
        class Cache { public DateTime Stamp; public Dictionary<string, string> Names; }
        static readonly Dictionary<string, Cache> caches = new Dictionary<string, Cache>();

        public static string NameFor(IntPtr h, string exe)
        {
            string dir;
            switch (Path.GetFileName(exe).ToLowerInvariant())
            {
                case "chrome.exe": dir = @"Google\Chrome\User Data"; break;
                case "msedge.exe": dir = @"Microsoft\Edge\User Data"; break;
                case "brave.exe": dir = @"BraveSoftware\Brave-Browser\User Data"; break;
                default: return "";
            }
            string id = GetAppId(h);
            if (id.Length == 0) return "";

            string key = "Default", folder = "UserData";
            string[] parts = id.Split('.');
            if (parts.Length >= 3)
            {
                folder = parts[parts.Length - 2];
                key = parts[parts.Length - 1];
            }
            if (folder != "UserData") return folder; // custom data folder (e.g. an anti-detect browser)

            // Chromium forks also use the name chrome.exe but keep their data elsewhere.
            if (dir.StartsWith("Google") && exe.IndexOf(@"\Google\Chrome", StringComparison.OrdinalIgnoreCase) < 0) return "";

            string name;
            return Load(dir).TryGetValue(key, out name) ? name : key;
        }

        static Dictionary<string, string> Load(string dir)
        {
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), dir, "Local State");
            DateTime stamp = File.GetLastWriteTimeUtc(path);
            Cache cache;
            if (caches.TryGetValue(path, out cache) && cache.Stamp == stamp) return cache.Names;

            var names = new Dictionary<string, string>();
            try
            {
                var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
                string text;
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream, Encoding.UTF8)) text = reader.ReadToEnd();
                var root = (Dictionary<string, object>)json.DeserializeObject(text);
                var profiles = (Dictionary<string, object>)((Dictionary<string, object>)root["profile"])["info_cache"];
                foreach (var p in profiles)
                    names[Strip(p.Key)] = (string)((Dictionary<string, object>)p.Value)["name"];
            }
            catch (Exception)
            {
                // Missing or half-written file: keep whatever we knew before.
                if (cache != null) names = cache.Names;
            }
            caches[path] = new Cache { Stamp = stamp, Names = names };
            return names;
        }

        static string Strip(string s)
        {
            var sb = new StringBuilder();
            foreach (char c in s) if (char.IsLetterOrDigit(c)) sb.Append(c);
            return sb.ToString();
        }

        public static string GetAppId(IntPtr h)
        {
            Guid iid = new Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
            Native.IPropertyStore store;
            if (Native.SHGetPropertyStoreForWindow(h, ref iid, out store) != 0) return "";
            try
            {
                var key = new Native.PropertyKey { Format = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), Id = 5 };
                Native.PropVariant value;
                if (store.GetValue(ref key, out value) != 0) return "";
                string s = value.Type == 31 ? Marshal.PtrToStringUni(value.Pointer) : "";
                Native.PropVariantClear(ref value);
                return s ?? "";
            }
            finally { Marshal.ReleaseComObject(store); }
        }
    }

    class BufferedListView : ListView
    {
        public BufferedListView() { DoubleBuffered = true; }
    }

    class MainForm : Form
    {
        const int HotkeyId = 1;

        readonly BufferedListView list = new BufferedListView();
        readonly TextBox search = new TextBox();
        readonly Label status = new Label();
        readonly ImageList icons = new ImageList();
        readonly NotifyIcon tray = new NotifyIcon();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        readonly HashSet<IntPtr> pinned = new HashSet<IntPtr>(); // windows we pinned
        readonly float scale;
        bool refreshing, exiting, trayHintShown, hotkeyOk;

        public MainForm()
        {
            using (Graphics g = CreateGraphics()) scale = g.DpiX / 96f;

            Text = "TopSticky";
            Font = new Font("Segoe UI", 9.5f);
            Icon = MakeIcon();
            ClientSize = new Size(S(760), S(460));
            MinimumSize = new Size(S(460), S(300));
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.White;

            var help = new Label {
                Text = "Tick a window to keep it on top of everything else.",
                Dock = DockStyle.Top, Height = S(32), TextAlign = ContentAlignment.MiddleLeft
            };
            search.Dock = DockStyle.Top;
            search.AccessibleName = "Filter windows";
            search.HandleCreated += delegate { Native.SendMessageText(search.Handle, 0x1501, (IntPtr)1, "Filter by title, app or profile"); };
            search.TextChanged += delegate { RefreshList(); };

            icons.ImageSize = new Size(S(20), S(20));
            icons.ColorDepth = ColorDepth.Depth32Bit;

            list.Dock = DockStyle.Fill;
            list.View = View.Details;
            list.CheckBoxes = true;
            list.FullRowSelect = true;
            list.MultiSelect = false;
            list.HideSelection = false;
            list.ShowItemToolTips = true;
            list.BorderStyle = BorderStyle.FixedSingle;
            list.SmallImageList = icons;
            list.Columns.Add("Window", S(440));
            list.Columns.Add("Profile", S(150));
            list.Columns.Add("App", S(110));
            list.ItemChecked += OnItemChecked;
            list.Resize += delegate { FitColumns(); };

            var unpin = new Button { Text = "Unpin all", Dock = DockStyle.Right, Width = S(100), FlatStyle = FlatStyle.System };
            unpin.Click += delegate { UnpinAll(); RefreshList(); ShowSummary(); };
            status.Dock = DockStyle.Fill;
            status.TextAlign = ContentAlignment.MiddleLeft;
            status.AutoEllipsis = true;
            var bottom = new Panel { Dock = DockStyle.Bottom, Height = S(42), Padding = new Padding(0, S(10), 0, 0) };
            bottom.Controls.Add(status);
            bottom.Controls.Add(unpin);

            Padding = new Padding(S(12), S(4), S(12), S(10));
            Controls.Add(list);
            Controls.Add(new Panel { Dock = DockStyle.Top, Height = S(8) });
            Controls.Add(search);
            Controls.Add(help);
            Controls.Add(bottom);

            var menu = new ContextMenuStrip();
            menu.Items.Add("Open TopSticky", null, delegate { ShowWindow(); });
            menu.Items.Add("Unpin all", null, delegate { UnpinAll(); RefreshList(); ShowSummary(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Exit", null, delegate { exiting = true; Close(); });
            tray.Icon = Icon;
            tray.Text = "TopSticky";
            tray.ContextMenuStrip = menu;
            tray.MouseClick += delegate(object s, MouseEventArgs e) { if (e.Button == MouseButtons.Left) ShowWindow(); };
            tray.Visible = true;

            timer.Interval = 1000;
            timer.Tick += delegate { KeepPinned(); if (Visible) RefreshList(); };
            timer.Start();
        }

        int S(int px) { return (int)Math.Round(px * scale); }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            hotkeyOk = Native.RegisterHotKey(Handle, HotkeyId, 0x4003 /* Ctrl+Alt, no repeat */, (int)Keys.T);
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            Native.UnregisterHotKey(Handle, HotkeyId);
            base.OnHandleDestroyed(e);
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            RefreshList();
            ShowSummary();
            ActiveControl = list;
        }

        // While in use this window must be able to sit above a pinned, maximized one.
        protected override void OnActivated(EventArgs e) { base.OnActivated(e); TopMost = true; }
        protected override void OnDeactivate(EventArgs e) { TopMost = false; base.OnDeactivate(e); }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!exiting && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                if (!trayHintShown)
                {
                    trayHintShown = true;
                    tray.ShowBalloonTip(3000, "TopSticky is still running", "Right-click the tray icon to exit.", ToolTipIcon.None);
                }
                return;
            }
            timer.Stop();
            UnpinAll();
            tray.Visible = false;
            base.OnFormClosing(e);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x312 /* WM_HOTKEY */) ToggleActiveWindow();
            else if (m.Msg == Program.ShowMessage) ShowWindow();
            base.WndProc(ref m);
        }

        void ShowWindow()
        {
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
            RefreshList();
        }

        void ToggleActiveWindow()
        {
            IntPtr h = Native.GetAncestor(Native.GetForegroundWindow(), 3 /* GA_ROOTOWNER */);
            if (!Windows.IsPinnable(h)) return;
            bool on = !Windows.IsTopMost(h);
            string error = Pin(h, on);
            string title = Windows.GetTitle(h);
            if (title.Length > 200) title = title.Substring(0, 200);
            tray.ShowBalloonTip(1500, error != null ? "Could not change window" : on ? "Pinned on top" : "Unpinned", error ?? title, ToolTipIcon.None);
            RefreshList();
        }

        string Pin(IntPtr h, bool on)
        {
            string error = Windows.SetTopMost(h, on);
            if (error == null)
            {
                if (on) pinned.Add(h); else pinned.Remove(h);
                ShowSummary();
            }
            else Say(error, true);
            return error;
        }

        void UnpinAll()
        {
            foreach (IntPtr h in new List<IntPtr>(pinned))
                if (Native.IsWindow(h)) Windows.SetTopMost(h, false);
            pinned.Clear();
        }

        // Some apps drop the flag themselves (e.g. when leaving full screen), so put it back.
        void KeepPinned()
        {
            int before = pinned.Count;
            pinned.RemoveWhere(delegate(IntPtr h) { return !Native.IsWindow(h); });
            foreach (IntPtr h in pinned)
                if (!Windows.IsTopMost(h)) Windows.SetTopMost(h, true);
            if (pinned.Count != before) ShowSummary();
        }

        void OnItemChecked(object sender, ItemCheckedEventArgs e)
        {
            if (refreshing) return;
            var h = (IntPtr)e.Item.Tag;
            if (Windows.IsTopMost(h) != e.Item.Checked) Pin(h, e.Item.Checked);
            RefreshList();
        }

        void RefreshList()
        {
            if (refreshing) return;
            refreshing = true;
            try
            {
                string filter = search.Text.Trim();
                var current = new Dictionary<IntPtr, WindowInfo>();
                var order = new List<WindowInfo>();
                foreach (WindowInfo w in Windows.List())
                {
                    string all = w.Title + "\n" + w.App + "\n" + w.Profile;
                    if (filter.Length > 0 && all.IndexOf(filter, StringComparison.CurrentCultureIgnoreCase) < 0) continue;
                    current[w.Handle] = w;
                    order.Add(w);
                }

                // Update rows in place so the list doesn't flicker or jump around.
                for (int i = list.Items.Count - 1; i >= 0; i--)
                {
                    ListViewItem item = list.Items[i];
                    WindowInfo w;
                    if (!current.TryGetValue((IntPtr)item.Tag, out w)) { list.Items.RemoveAt(i); continue; }
                    Update(item, w);
                    current.Remove(w.Handle);
                }
                foreach (WindowInfo w in order)
                {
                    if (!current.ContainsKey(w.Handle)) continue;
                    string key = w.Handle.ToString();
                    if (!icons.Images.ContainsKey(key)) icons.Images.Add(key, Windows.GetIcon(w.Handle));
                    var item = new ListViewItem(new[] { w.Title, w.Profile, w.App }) { Tag = w.Handle, ImageKey = key };
                    list.Items.Add(item);
                    Update(item, w);
                }
            }
            finally { refreshing = false; }
        }

        void Update(ListViewItem item, WindowInfo w)
        {
            if (item.Text != w.Title) item.Text = w.Title;
            if (item.ToolTipText != w.Title) item.ToolTipText = w.Title;
            if (item.SubItems[1].Text != w.Profile) item.SubItems[1].Text = w.Profile;
            if (item.Checked != w.TopMost) item.Checked = w.TopMost;
            Color back = w.TopMost ? Color.FromArgb(255, 244, 204) : Color.White;
            if (item.BackColor != back) item.BackColor = back;
        }

        void FitColumns()
        {
            if (list.Columns.Count < 3) return;
            int width = list.ClientSize.Width - list.Columns[1].Width - list.Columns[2].Width - SystemInformation.VerticalScrollBarWidth;
            list.Columns[0].Width = Math.Max(S(160), width);
        }

        void ShowSummary()
        {
            string s = pinned.Count == 0 ? "Nothing pinned." : pinned.Count == 1 ? "1 window pinned." : pinned.Count + " windows pinned.";
            Say(s + (hotkeyOk ? "  Ctrl+Alt+T pins or unpins the active window." : "  Ctrl+Alt+T is in use by another app, so the shortcut is off."), false);
        }

        void Say(string text, bool error)
        {
            status.Text = text;
            status.ForeColor = error ? Color.Firebrick : Color.DimGray;
        }

        static Icon MakeIcon()
        {
            using (var bmp = new Bitmap(32, 32))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                using (var red = new SolidBrush(Color.FromArgb(220, 60, 50)))
                using (var needle = new Pen(Color.FromArgb(120, 125, 135), 3))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.DrawLine(needle, 16, 18, 16, 31);
                    g.FillRectangle(red, 8, 1, 16, 5);
                    g.FillRectangle(red, 11, 5, 10, 9);
                    g.FillPie(red, 5, 11, 22, 18, 180, 180);
                }
                return Icon.FromHandle(bmp.GetHicon());
            }
        }
    }

    static class Native
    {
        public const int GWL_EXSTYLE = -20, WS_EX_TOPMOST = 0x8, WS_EX_TOOLWINDOW = 0x80, WS_EX_APPWINDOW = 0x40000, WS_EX_NOACTIVATE = 0x8000000;
        public const int GW_OWNER = 4, DWMWA_CLOAKED = 14;
        public const uint SWP_NOSIZE = 1, SWP_NOMOVE = 2, SWP_NOACTIVATE = 0x10;

        public delegate bool EnumProc(IntPtr h, IntPtr l);

        [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc proc, IntPtr l);
        [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsHungAppWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr h, int flags);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern bool AllowSetForegroundWindow(int pid);
        [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr h, int index);
        [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW")] public static extern IntPtr GetClassLongPtr(IntPtr h, int index);
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder s, int max);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder s, int max);
        [DllImport("user32.dll", SetLastError = true)] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int ht, uint flags);
        [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr h, int id, int mods, int key);
        [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr h, int id);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int RegisterWindowMessage(string s);
        [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageW")] public static extern IntPtr SendMessageText(IntPtr h, int msg, IntPtr w, string l);
        [DllImport("user32.dll")] public static extern IntPtr SendMessageTimeout(IntPtr h, int msg, IntPtr w, IntPtr l, int flags, int ms, out IntPtr result);
        [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);
        [DllImport("kernel32.dll")] public static extern uint GetCurrentProcessId();
        [DllImport("kernel32.dll")] public static extern IntPtr OpenProcess(int access, bool inherit, uint pid);
        [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern bool QueryFullProcessImageName(IntPtr p, int flags, StringBuilder s, ref int size);
        [DllImport("shell32.dll")] public static extern int SHGetPropertyStoreForWindow(IntPtr h, ref Guid iid, out IPropertyStore store);
        [DllImport("ole32.dll")] public static extern int PropVariantClear(ref PropVariant v);

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        public struct PropertyKey { public Guid Format; public int Id; }

        [StructLayout(LayoutKind.Sequential)]
        public struct PropVariant { public ushort Type; public ushort R1, R2, R3; public IntPtr Pointer; public IntPtr Extra; }

        [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IPropertyStore
        {
            [PreserveSig] int GetCount(out uint count);
            [PreserveSig] int GetAt(uint index, out PropertyKey key);
            [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
            [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
            [PreserveSig] int Commit();
        }
    }
}
