// PoE Quick Buy - saved PoE2 trade searches; one click travels to the cheapest instant-buyout seller.
// One click = one travel. No auto-repeat, no live search. Requests run inside an embedded browser
// (WebView2) with your own pathofexile.com login, exactly like clicking on the trade site.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace PoeQuickBuy
{
    static class Program
    {
        [STAThread]
        static void Main()
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }
    }

    public class SavedSearch
    {
        public string Name { get; set; } = "";
        public decimal MaxPrice { get; set; }
        public string Url { get; set; } = "";
        public bool ShowOverlay { get; set; }
        public int OverlayX { get; set; } = int.MinValue;
        public int OverlayY { get; set; } = int.MinValue;
    }

    class AppData
    {
        public List<SavedSearch> Searches { get; set; } = new();
        public bool TopMost { get; set; }
        public bool OverlayOnlyInGame { get; set; } = true;
    }

    // Small always-on-top button over the game. It never takes focus (the game keeps keyboard input);
    // left click buys, right-drag moves it.
    class OverlayButton : Form
    {
        const int WS_EX_NOACTIVATE = 0x08000000, WS_EX_TOOLWINDOW = 0x80, WS_EX_TOPMOST = 0x8;
        const int WM_MOUSEACTIVATE = 0x21, MA_NOACTIVATE = 3;

        public readonly SavedSearch Search;
        readonly Action<OverlayButton> onClick;
        readonly Action onMoved;
        Color border = Color.FromArgb(90, 90, 90);
        bool dragging, moved;
        Point dragStart, formStart;
        readonly ToolTip tip = new();

        public OverlayButton(SavedSearch s, Action<OverlayButton> click, Action movedCb)
        {
            Search = s; onClick = click; onMoved = movedCb;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.FromArgb(24, 24, 28);
            ForeColor = Color.FromArgb(235, 220, 180);
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
            Opacity = 0.92;
            DoubleBuffered = true;
            Cursor = Cursors.Hand;
            UpdateText();
        }

        protected override CreateParams CreateParams
        {
            get { var cp = base.CreateParams; cp.ExStyle |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST; return cp; }
        }

        protected override bool ShowWithoutActivation => true;

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_MOUSEACTIVATE) { m.Result = (IntPtr)MA_NOACTIVATE; return; }
            base.WndProc(ref m);
        }

        public void UpdateText()
        {
            var sz = TextRenderer.MeasureText(string.IsNullOrWhiteSpace(Search.Name) ? "?" : Search.Name, Font);
            Size = new Size(Math.Max(70, sz.Width + 22), Math.Max(28, sz.Height + 12));
            Invalidate();
        }

        public void SetState(Color c, string tooltip = null)
        {
            border = c;
            if (tooltip != null) tip.SetToolTip(this, tooltip);
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using (var p = new Pen(border, 2)) g.DrawRectangle(p, 1, 1, Width - 3, Height - 3);
            TextRenderer.DrawText(g, Search.Name, Font, ClientRectangle, ForeColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }

        // Either mouse button drags the button. A left press that barely moves counts as a click (buy).
        MouseButtons dragButton = MouseButtons.None;

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left && e.Button != MouseButtons.Right) return;
            dragButton = e.Button; dragging = true; moved = false;
            dragStart = Cursor.Position; formStart = Location;
            Capture = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (!dragging) return;
            var c = Cursor.Position;
            if (!moved && Math.Abs(c.X - dragStart.X) + Math.Abs(c.Y - dragStart.Y) < 5) return;
            moved = true;
            Location = new Point(formStart.X + c.X - dragStart.X, formStart.Y + c.Y - dragStart.Y);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (!dragging || e.Button != dragButton) return;
            dragging = false; Capture = false;
            if (moved) { Search.OverlayX = Left; Search.OverlayY = Top; onMoved(); }
            else if (e.Button == MouseButtons.Left) onClick(this);
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            // Capture lost mid-drag (e.g. Alt-Tab): keep wherever the button ended up.
            if (dragging && moved) { Search.OverlayX = Left; Search.OverlayY = Top; onMoved(); }
            dragging = false;
            base.OnMouseCaptureChanged(e);
        }
    }

    // Off-screen host for the worker browser. It must never take focus, or the main window and the
    // game would flash inactive every time the page loads.
    class HiddenHost : Form
    {
        protected override CreateParams CreateParams
        {
            get { var cp = base.CreateParams; cp.ExStyle |= 0x08000000 /*NOACTIVATE*/ | 0x80 /*TOOLWINDOW*/; return cp; }
        }
        protected override bool ShowWithoutActivation => true;
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x21 /*WM_MOUSEACTIVATE*/) { m.Result = (IntPtr)3; return; }
            base.WndProc(ref m);
        }
    }

    static class Paths
    {
        public static string Roaming => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PoeQuickBuy");
        public static string Local => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PoeQuickBuy");
        public static string DataFile => Path.Combine(Roaming, "searches.json");
        public static string BrowserData => Path.Combine(Local, "WebView2");
    }

    class MainForm : Form
    {
        const string SiteUrl = "https://www.pathofexile.com";
        const int BuyColumn = 2, OverlayColumn = 3;
        readonly Dictionary<SavedSearch, OverlayButton> overlays = new();
        readonly CheckBox overlayOnlyInGame = new() { Text = "Overlay tik žaidime", AutoSize = true, Checked = true, Margin = new Padding(8, 6, 3, 3) };
        readonly System.Windows.Forms.Timer overlayTimer = new() { Interval = 300 };
        bool overlaysHidden;

        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        static extern int GetClassName(IntPtr h, StringBuilder sb, int max);
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);

        void RefreshOverlays()
        {
            int stack = 0;
            foreach (var s in searches)
            {
                overlays.TryGetValue(s, out var ov);
                if (s.ShowOverlay)
                {
                    if (ov == null)
                    {
                        ov = new OverlayButton(s, async o => await BuyFromOverlay(o), SaveData);
                        if (s.OverlayX == int.MinValue)
                        {
                            var wa = Screen.PrimaryScreen.WorkingArea;
                            s.OverlayX = wa.Left + 20;
                            s.OverlayY = wa.Top + 200 + stack * 36;
                        }
                        ov.Location = new Point(s.OverlayX, s.OverlayY);
                        overlays[s] = ov;
                        if (!overlaysHidden) ov.Show();
                    }
                    ov.UpdateText();
                    stack++;
                }
                else if (ov != null)
                {
                    ov.Close();
                    overlays.Remove(s);
                }
            }
            foreach (var dead in new List<SavedSearch>(overlays.Keys))
                if (!searches.Contains(dead)) { overlays[dead].Close(); overlays.Remove(dead); }
        }

        async Task BuyFromOverlay(OverlayButton ov)
        {
            if (busy) { StopBuy(); return; }
            ov.SetState(Color.Orange, "Perku... (spausk dar kartą – stabdyti)");
            await Buy(ov.Search);
            bool ok = status.ForeColor == Color.DarkGreen;
            ov.SetState(ok ? Color.LimeGreen : Color.Red, status.Text);
            await Task.Delay(4000);
            ov.SetState(Color.FromArgb(90, 90, 90));
        }

        // Hide the overlay buttons while another program (not the game) is in front.
        void OverlayVisibilityTick()
        {
            bool show = true;
            if (overlayOnlyInGame.Checked)
            {
                var fg = GetForegroundWindow();
                if (fg == IntPtr.Zero) return;   // focus is changing hands: keep the current state
                var sb = new StringBuilder(64);
                GetClassName(fg, sb, sb.Capacity);
                GetWindowThreadProcessId(fg, out uint pid);
                // Any window of this app (main form, overlays, tooltips, login) counts as "in game" too.
                show = sb.ToString() == "POEWindowClass" || pid == (uint)Environment.ProcessId;
            }
            if (show == !overlaysHidden) return;
            overlaysHidden = !show;
            foreach (var ov in overlays.Values) { if (show) ov.Show(); else ov.Hide(); }
        }

        readonly BindingList<SavedSearch> searches = new();
        readonly DataGridView grid = new();
        readonly TextBox urlBox = new() { PlaceholderText = "Įklijuok trade2 paieškos nuorodą" };
        readonly Label status = new() { AutoSize = false, Height = 40, Dock = DockStyle.Bottom, Padding = new Padding(6, 4, 6, 4) };
        readonly Label loginState = new() { AutoSize = true, ForeColor = Color.DimGray, Margin = new Padding(8, 8, 3, 3) };
        readonly CheckBox onTop = new() { Text = "Visada viršuje", AutoSize = true, Margin = new Padding(8, 6, 3, 3) };
        // The worker browser lives in an off-screen window with a normal desktop size, so the trade page
        // lays out and renders its buttons exactly as it does for a person.
        readonly WebView2 worker = new() { Dock = DockStyle.Fill };
        readonly Form workerHost = new HiddenHost()
        {
            FormBorderStyle = FormBorderStyle.None, ShowInTaskbar = false, StartPosition = FormStartPosition.Manual,
            Location = new Point(-5000, -5000), Size = new Size(1280, 900), Text = "PoE Quick Buy worker"
        };
        TaskCompletionSource<(int status, string body)> whisperTcs;

        CoreWebView2Environment env;
        bool ready, busy, stopBuy;

        void StopBuy()
        {
            if (!busy) return;
            stopBuy = true;
            SetStatus("Stabdau po šio bandymo...", Color.DimGray);
        }
        int requestId;
        TaskCompletionSource<JsonElement> pending;
        TaskCompletionSource<bool> navDone;

        public MainForm()
        {
            Text = $"PoE Quick Buy v{CurrentVersion.Major}.{CurrentVersion.Minor}";
            Size = new Size(940, 420);
            MinimumSize = new Size(480, 300);
            Font = new Font("Segoe UI", 9f);
            StartPosition = FormStartPosition.CenterScreen;

            var top = new TableLayoutPanel { Dock = DockStyle.Top, Height = 36, ColumnCount = 2, Padding = new Padding(6, 6, 6, 0) };
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            urlBox.Dock = DockStyle.Fill;
            var add = new Button { Text = "Pridėti", AutoSize = true };
            add.Click += (s, e) => AddSearch();
            urlBox.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; AddSearch(); } };
            top.Controls.Add(urlBox, 0, 0);
            top.Controls.Add(add, 1, 0);

            var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 34, Padding = new Padding(4, 2, 4, 0), WrapContents = false };
            var login = new Button { Text = "Prisijungti", AutoSize = true };
            login.Click += (s, e) => OpenLogin();
            var del = new Button { Text = "Ištrinti pažymėtą", AutoSize = true };
            del.Click += (s, e) => DeleteSelected();
            bar.Controls.Add(login);
            bar.Controls.Add(del);
            var view = new Button { Text = "Atidaryti naršyklėje", AutoSize = true };
            view.Click += (s, e) =>
            {
                if (env == null || grid.CurrentRow == null || grid.CurrentRow.Index < 0) return;
                var sel = searches[grid.CurrentRow.Index];
                using (var f = new LoginForm(env, sel.Url, "PoE Quick Buy – " + sel.Name)) f.ShowDialog(this);
            };
            bar.Controls.Add(view);
            var logs = new Button { Text = "Log failai", AutoSize = true };
            logs.Click += (s, e) =>
            {
                try
                {
                    Directory.CreateDirectory(Paths.Local);
                    var log = Path.Combine(Paths.Local, "last_travel.txt");
                    // Open the folder with the log file selected, or just the folder if there is no log yet.
                    var args = File.Exists(log) ? $"/select,\"{log}\"" : $"\"{Paths.Local}\"";
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", args) { UseShellExecute = true });
                }
                catch (Exception ex) { SetStatus("Nepavyko atidaryti aplanko: " + ex.Message, Color.Firebrick); }
            };
            bar.Controls.Add(logs);
            bar.Controls.Add(onTop);
            bar.Controls.Add(overlayOnlyInGame);
            bar.Controls.Add(loginState);
            updateBtn.Click += async (s, e) => await ApplyUpdate();
            bar.Controls.Add(updateBtn);
            Shown += async (s, e) => await CheckForUpdate();
            // Keep checking while the app stays open (every 30 min; GitHub allows 60 unauthenticated calls an hour).
            updateTimer.Tick += async (s, e) => await CheckForUpdate();
            updateTimer.Start();
            // While idle, reopen the trade page every 10 minutes so the site session/checks stay fresh and the
            // first buy after a long pause does not hit a stale page.
            keepWarmTimer.Tick += async (s, e) =>
            {
                if (!ready || busy) return;
                try { await GoToTrade(); } catch { }
            };
            keepWarmTimer.Start();
            overlayOnlyInGame.CheckedChanged += (s, e) => SaveData();
            overlayTimer.Tick += (s, e) => OverlayVisibilityTick();
            overlayTimer.Start();
            Shown += (s, e) => RefreshOverlays();

            SetupGrid();

            Controls.Add(grid);
            Controls.Add(status);
            Controls.Add(bar);
            Controls.Add(top);
            workerHost.Controls.Add(worker);
            FormClosed += (s, e) => { tray.Visible = false; tray.Dispose(); workerHost.Close(); };
            SetupTray();

            LoadData();
            onTop.CheckedChanged += (s, e) => { TopMost = onTop.Checked; SaveData(); };
            SetStatus("Paleidžiama naršyklė...", Color.DimGray);
            Shown += async (s, e) => await InitBrowser();
        }

        // The X button hides the window to the notification area (next to the clock); the overlays and the
        // buying keep working. "Išeiti" in the tray menu really quits.
        readonly NotifyIcon tray = new();
        bool reallyExit, trayTipShown;

        void SetupTray()
        {
            Icon appIcon = null;
            try { appIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            tray.Icon = appIcon ?? SystemIcons.Application;
            if (appIcon != null) Icon = appIcon;
            tray.Text = "PoE Quick Buy";
            var menu = new ContextMenuStrip();
            menu.Items.Add("Atidaryti", null, (s, e) => RestoreFromTray());
            menu.Items.Add("Išeiti", null, (s, e) => { reallyExit = true; Close(); });
            tray.ContextMenuStrip = menu;
            tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) RestoreFromTray(); };
            tray.BalloonTipClicked += (s, e) => RestoreFromTray();
            tray.Visible = true;
            FormClosing += (s, e) =>
            {
                if (reallyExit || e.CloseReason != CloseReason.UserClosing) return;
                e.Cancel = true;
                Hide();
                if (!trayTipShown)
                {
                    trayTipShown = true;
                    tray.ShowBalloonTip(4000, "PoE Quick Buy veikia fone",
                        "Atidaryti – spustelk ikoną prie laikrodžio. Išjungti – dešiniu pelės klavišu → Išeiti.", ToolTipIcon.Info);
                }
            };
        }

        // ---- Self-update from GitHub releases ----
        const string ReleaseApi = "https://api.github.com/repos/nerijuskesylis/poe-quick-buy/releases/latest";
        readonly Button updateBtn = new() { AutoSize = true, Visible = false, BackColor = Color.FromArgb(255, 220, 120), Margin = new Padding(8, 3, 3, 3) };
        string updateUrl, updateTag;
        readonly System.Windows.Forms.Timer updateTimer = new() { Interval = 30 * 60 * 1000 };
        readonly System.Windows.Forms.Timer keepWarmTimer = new() { Interval = 10 * 60 * 1000 };

        static Version CurrentVersion => typeof(Program).Assembly.GetName().Version ?? new Version(0, 0);

        static Version ParseTag(string tag)
        {
            var m = Regex.Match(tag ?? "", @"(\d+)(?:\.(\d+))?(?:\.(\d+))?");
            if (!m.Success) return null;
            int P(int i) => m.Groups[i].Success ? int.Parse(m.Groups[i].Value) : 0;
            return new Version(P(1), P(2), P(3));
        }

        async Task CheckForUpdate()
        {
            try
            {
                // Remove the previous exe left behind by the last update.
                try { var old = Application.ExecutablePath + ".old"; if (File.Exists(old)) File.Delete(old); } catch { }
                using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(15) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("PoeQuickBuy-updater");
                using var doc = JsonDocument.Parse(await http.GetStringAsync(ReleaseApi));
                string tag = doc.RootElement.GetProperty("tag_name").GetString();
                var latest = ParseTag(tag);
                var cur = CurrentVersion;
                if (latest == null || latest <= new Version(cur.Major, cur.Minor, Math.Max(cur.Build, 0))) return;
                if (tag == updateTag) return;   // already offered this version
                string url = null;
                foreach (var a in doc.RootElement.GetProperty("assets").EnumerateArray())
                    if (a.GetProperty("name").GetString().EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        url = a.GetProperty("browser_download_url").GetString();
                if (url == null) return;
                updateUrl = url;
                updateTag = tag;
                updateBtn.Text = $"Atnaujinti į {tag}";
                updateBtn.Visible = true;
                tray.ShowBalloonTip(4000, "PoE Quick Buy", $"Yra nauja versija {tag}. Spausk „Atnaujinti“ programos lange.", ToolTipIcon.Info);
            }
            catch { }   // offline or GitHub limit: just no button
        }

        async Task ApplyUpdate()
        {
            if (updateUrl == null) return;
            if (busy) { SetStatus("Palauk, kol baigsis pirkimas.", Color.DimGray); return; }
            updateBtn.Enabled = false;
            SetStatus($"Atsisiunčiu {updateTag}...", Color.DimGray);
            string exe = Application.ExecutablePath, tmp = exe + ".new", old = exe + ".old";
            try
            {
                using (var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMinutes(5) })
                {
                    http.DefaultRequestHeaders.UserAgent.ParseAdd("PoeQuickBuy-updater");
                    var bytes = await http.GetByteArrayAsync(updateUrl);
                    if (bytes.Length < 100_000 || bytes[0] != 'M' || bytes[1] != 'Z') throw new Exception("atsisiųstas failas netinkamas");
                    await File.WriteAllBytesAsync(tmp, bytes);
                }
                // A running exe cannot be overwritten, but it can be renamed: swap the files, start the new one, quit.
                if (File.Exists(old)) File.Delete(old);
                File.Move(exe, old);
                File.Move(tmp, exe);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = true });
                reallyExit = true;
                Close();
            }
            catch (Exception ex)
            {
                try { if (!File.Exists(exe) && File.Exists(old)) File.Move(old, exe); } catch { }
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                SetStatus("Atnaujinti nepavyko: " + ex.Message, Color.Firebrick);
                updateBtn.Enabled = true;
            }
        }

        void RestoreFromTray()
        {
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
        }

        void SetupGrid()
        {
            grid.Dock = DockStyle.Fill;
            grid.AutoGenerateColumns = false;
            grid.AllowUserToAddRows = false;
            grid.AllowUserToResizeRows = false;
            grid.RowHeadersVisible = false;
            grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            grid.MultiSelect = false;
            grid.BackgroundColor = SystemColors.Window;
            grid.BorderStyle = BorderStyle.None;
            grid.RowTemplate.Height = 30;
            grid.EditMode = DataGridViewEditMode.EditOnKeystrokeOrF2;

            grid.Columns.Add(new DataGridViewTextBoxColumn
            {
                DataPropertyName = nameof(SavedSearch.Name), HeaderText = "Pavadinimas (dukart spustelk – pervadinti)",
                AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill
            });
            grid.Columns.Add(new DataGridViewTextBoxColumn
            {
                DataPropertyName = nameof(SavedSearch.MaxPrice), HeaderText = "Maks. (ex)", Width = 80,
                ToolTipText = "Didžiausia kaina Exalted ekvivalentu. 0 = be ribos."
            });
            grid.Columns.Add(new DataGridViewButtonColumn
            {
                HeaderText = "", Text = "Pirkti pigiausią", UseColumnTextForButtonValue = true, Width = 120
            });
            grid.Columns.Add(new DataGridViewCheckBoxColumn
            {
                DataPropertyName = nameof(SavedSearch.ShowOverlay), HeaderText = "Overlay", Width = 60,
                ToolTipText = "Rodyti šią paiešką kaip mygtuką virš žaidimo (tempti – dešiniu pelės mygtuku)"
            });
            grid.DataSource = searches;

            grid.CellDoubleClick += (s, e) => { if (e.RowIndex >= 0 && e.ColumnIndex != BuyColumn && e.ColumnIndex != OverlayColumn) grid.BeginEdit(true); };
            grid.CellEndEdit += (s, e) => { SaveData(); RefreshOverlays(); };
            grid.CurrentCellDirtyStateChanged += (s, e) =>
            {
                if (grid.CurrentCell?.ColumnIndex == OverlayColumn && grid.IsCurrentCellDirty)
                    grid.CommitEdit(DataGridViewDataErrorContexts.Commit);
            };
            grid.CellValueChanged += (s, e) => { if (e.RowIndex >= 0 && e.ColumnIndex == OverlayColumn) { SaveData(); RefreshOverlays(); } };
            grid.DataError += (s, e) => { e.ThrowException = false; SetStatus("Kaina turi būti skaičius.", Color.Firebrick); };
            grid.CellContentClick += async (s, e) =>
            {
                if (e.RowIndex >= 0 && e.ColumnIndex == BuyColumn)
                    await Buy(searches[e.RowIndex]);
            };
            grid.KeyDown += (s, e) => { if (e.KeyCode == Keys.Delete && !grid.IsCurrentCellInEditMode) DeleteSelected(); };
        }

        void AddSearch()
        {
            string url = urlBox.Text.Trim();
            if (!TryParseUrl(url, out string league, out string id))
            {
                SetStatus("Tai nepanašu į PoE2 trade paieškos nuorodą (…/trade2/search/poe2/<lyga>/<paieška>).", Color.Firebrick);
                return;
            }
            string name = "Paieška " + (searches.Count + 1);
            string q = DecodeQuery(id);
            if (q != null)
            {
                try
                {
                    using var doc = JsonDocument.Parse(q);
                    var r = doc.RootElement;
                    if (r.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String) name = n.GetString();
                    else if (r.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String) name = t.GetString();
                    else if (r.TryGetProperty("term", out var tm) && tm.ValueKind == JsonValueKind.String) name = tm.GetString();
                }
                catch { }
            }
            searches.Add(new SavedSearch { Name = name, Url = url });
            urlBox.Clear();
            SaveData();
            SetStatus($"Pridėta: {name}. Dukart spustelk pavadinimą, jei nori pervadinti.", Color.DarkGreen);
        }

        void DeleteSelected()
        {
            if (grid.CurrentRow == null || grid.CurrentRow.Index < 0) return;
            var s = searches[grid.CurrentRow.Index];
            if (MessageBox.Show(this, $"Ištrinti „{s.Name}“?", "PoE Quick Buy", MessageBoxButtons.YesNo) != DialogResult.Yes) return;
            searches.Remove(s);
            SaveData();
            RefreshOverlays();
        }

        static bool TryParseUrl(string url, out string league, out string id)
        {
            league = id = null;
            var m = Regex.Match(url ?? "", @"/trade2/search/poe2/([^/?#]+)/([^/?#]+)", RegexOptions.IgnoreCase);
            if (!m.Success) return false;
            league = Uri.UnescapeDataString(m.Groups[1].Value);
            id = m.Groups[2].Value;
            return true;
        }

        // Shared links carry the whole query as gzip + base64url ("H4sI..."); short ids are resolved by the site.
        static string DecodeQuery(string id)
        {
            if (!id.StartsWith("H4sI", StringComparison.Ordinal)) return null;
            try
            {
                string b = id.Replace('-', '+').Replace('_', '/');
                while (b.Length % 4 != 0) b += "=";
                using var ms = new MemoryStream(Convert.FromBase64String(b));
                using var gz = new GZipStream(ms, CompressionMode.Decompress);
                using var sr = new StreamReader(gz, Encoding.UTF8);
                return sr.ReadToEnd();
            }
            catch { return null; }
        }

        async Task InitBrowser()
        {
            try
            {
                Directory.CreateDirectory(Paths.BrowserData);
                // The worker window is off-screen; stop Chromium from pausing its timers as a "background" page.
                env = await CoreWebView2Environment.CreateAsync(null, Paths.BrowserData, new CoreWebView2EnvironmentOptions(
                    "--disable-background-timer-throttling --disable-renderer-backgrounding --disable-backgrounding-occluded-windows"));
                workerHost.Show();
                await worker.EnsureCoreWebView2Async(env);
                // Watch the site's own "Travel to Hideout" request and keep a copy of the exchange for diagnosis.
                TravelLog.Attach(worker.CoreWebView2, "automatinis", (code, body) => whisperTcs?.TrySetResult((code, body)));
                worker.CoreWebView2.WebMessageReceived += (s, e) =>
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(e.TryGetWebMessageAsString());
                        var el = doc.RootElement.Clone();
                        if (el.TryGetProperty("rid", out var rid) && rid.GetInt32() == requestId)
                            pending?.TrySetResult(el);
                    }
                    catch { }
                };
                // The hidden page only needs its DOM and scripts: skip item pictures, fonts and media so the
                // results list (and its "Travel to Hideout" buttons) appears much sooner.
                worker.CoreWebView2.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.Image);
                worker.CoreWebView2.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.Font);
                worker.CoreWebView2.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.Media);
                worker.CoreWebView2.WebResourceRequested += (s, e) =>
                {
                    try { e.Response = env.CreateWebResourceResponse(null, 204, "No Content", ""); } catch { }
                };
                // Continue as soon as the DOM is ready instead of waiting for every resource of the page.
                worker.CoreWebView2.DOMContentLoaded += (s, e) => { navDone?.TrySetResult(true); docChanged.TrySetResult(true); };
                worker.CoreWebView2.NavigationCompleted += (s, e) => navDone?.TrySetResult(e.IsSuccess);
                await GoToTrade();
                ready = true;
                await RefreshLoginState();
                SetStatus("Paruošta. Paspausk „Pirkti pigiausią“ prie paieškos.", Color.DimGray);
            }
            catch (Exception ex)
            {
                SetStatus("Nepavyko paleisti WebView2: " + ex.Message, Color.Firebrick);
            }
        }

        async Task GoToTrade()
        {
            navDone = new TaskCompletionSource<bool>();
            worker.CoreWebView2.Navigate(SiteUrl + "/trade2");
            await Task.WhenAny(navDone.Task, Task.Delay(20000));
        }

        async Task RefreshLoginState()
        {
            try
            {
                var cookies = await worker.CoreWebView2.CookieManager.GetCookiesAsync(SiteUrl);
                bool loggedIn = cookies.Exists(c => c.Name == "POESESSID" && !string.IsNullOrEmpty(c.Value));
                loginState.Text = loggedIn ? "● Prisijungta" : "● Neprisijungta";
                loginState.ForeColor = loggedIn ? Color.DarkGreen : Color.Firebrick;
            }
            catch { }
        }

        void OpenLogin()
        {
            if (env == null) { SetStatus("Naršyklė dar kraunasi, palauk.", Color.DimGray); return; }
            using (var f = new LoginForm(env)) f.ShowDialog(this);
            _ = AfterLogin();
        }

        async Task AfterLogin()
        {
            await GoToTrade();
            await RefreshLoginState();
        }

        const int MaxBuyRounds = 30;

        async Task Buy(SavedSearch s)
        {
            if (!ready) { SetStatus("Naršyklė dar kraunasi, palauk.", Color.DimGray); return; }
            if (busy) { StopBuy(); return; }   // a second click while buying = stop
            if (!TryParseUrl(s.Url, out string league, out string id))
            {
                SetStatus("Bloga nuoroda šiai paieškai.", Color.Firebrick);
                return;
            }
            busy = true;
            stopBuy = false;
            SetStatus($"{s.Name}: ieškau pigiausio...", Color.DimGray);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var timing = new StringBuilder();
            void Mark(string what) => timing.Append($"{what} {sw.ElapsedMilliseconds} ms; ");
            try
            {
                var src = worker.CoreWebView2.Source ?? "";
                if (!src.StartsWith(SiteUrl, StringComparison.OrdinalIgnoreCase)) await GoToTrade();

                var tried = new List<string>();
                int totalGone = 0, totalFailed = 0;
                JsonElement r = default;
                for (int round = 1; ; round++)
                {
                    string roundTxt = round > 1 ? $" [paieška {round}]" : "";
                    string queryJson = DecodeQuery(id);
                    var prm = new Dictionary<string, object>
                    {
                        ["rid"] = ++requestId,
                        ["league"] = league,
                        ["max"] = s.MaxPrice,
                        ["pageUrl"] = s.Url,
                    };
                    string paramsJson = JsonSerializer.Serialize(prm);
                    // Insert the decoded query as raw JSON (or null so the script reads it from the page).
                    paramsJson = paramsJson.TrimEnd('}') + ",\"query\":" + (queryJson ?? "null") + "}";

                    // Phase 1: run the search from the trade page to get a search id sorted by price.
                    r = await RunScript(SearchScript, paramsJson);
                    Mark("paieška");
                    if (r.ValueKind == JsonValueKind.Undefined) { SetStatus($"{s.Name}: neatsakė per 30 s.", Color.Firebrick); return; }
                    bool exhausted = false;

                    if (r.GetProperty("ok").GetBoolean())
                    {
                        // Phase 2: the server only accepts "Travel to Hideout" from a loaded results page,
                        // so open that page (hidden) and travel from there, like the site's own button.
                        string searchId = r.GetProperty("id").GetString();
                        SetStatus($"{s.Name}: atidarau rezultatų puslapį...", Color.DimGray);
                        navDone = new TaskCompletionSource<bool>();
                        worker.CoreWebView2.Navigate($"{SiteUrl}/trade2/search/poe2/{Uri.EscapeDataString(league)}/{searchId}");
                        await Task.WhenAny(navDone.Task, Task.Delay(20000));
                        Mark("puslapis");

                        // Press the site's own "Travel to Hideout" button on the cheapest row. If that seller's item
                        // is already gone, move to the next row (up to 5).
                        int gone = 0, failed = 0;
                        for (int index = 0; index < 5; index++)
                        {
                            if (stopBuy) { exhausted = true; break; }
                            SetStatus($"{s.Name}: spaudžiu „Travel to Hideout“ ({index + 1}){roundTxt}...", Color.DimGray);
                            long logPos = ClientLogLength();
                            whisperTcs = new TaskCompletionSource<(int, string)>();
                            var c = await RunScript(ClickScript, JsonSerializer.Serialize(new Dictionary<string, object> { ["rid"] = ++requestId, ["index"] = index, ["skip"] = tried }));
                            if (c.ValueKind == JsonValueKind.Undefined)
                            {
                                // The page was probably still loading and replaced the script's context. Reload once and retry.
                                SetStatus($"{s.Name}: puslapis neatsakė, kraunu iš naujo...", Color.DimGray);
                                navDone = new TaskCompletionSource<bool>();
                                worker.CoreWebView2.Navigate($"{SiteUrl}/trade2/search/poe2/{Uri.EscapeDataString(league)}/{searchId}");
                                await Task.WhenAny(navDone.Task, Task.Delay(20000));
                                await Task.Delay(1000);
                                whisperTcs = new TaskCompletionSource<(int, string)>();
                                c = await RunScript(ClickScript, JsonSerializer.Serialize(new Dictionary<string, object> { ["rid"] = ++requestId, ["index"] = index, ["skip"] = tried }));
                            }
                            if (c.ValueKind == JsonValueKind.Undefined) { SetStatus($"{s.Name}: puslapis neatsakė (rezultatų puslapis neužsikrovė).", Color.Firebrick); return; }
                            if (!c.GetProperty("ok").GetBoolean() && (index > 0 || c.TryGetProperty("allTried", out _)))
                            {
                                exhausted = true;
                                break;
                            }
                            if (!c.GetProperty("ok").GetBoolean())
                            {
                                if (c.TryGetProperty("diag", out var dg)) LogNote("nerasta Travel to Hideout: " + dg.GetRawText());
                                r = c; break;
                            }
                            string desc = c.GetProperty("desc").GetString();
                            if (c.TryGetProperty("id", out var lid) && lid.ValueKind == JsonValueKind.String) tried.Add(lid.GetString());
                            Mark($"paspausta({index + 1})");

                            var w = await Task.WhenAny(whisperTcs.Task, Task.Delay(8000));
                            if (w != whisperTcs.Task && logPos >= 0 && await WaitForInstanceChange(logPos, 1000))
                            {
                                SetStatus($"{s.Name}: Nukeliavau: {desc}", Color.DarkGreen);
                                return;
                            }
                            if (w != whisperTcs.Task)
                            {
                                SetStatus($"{s.Name}: paspaudžiau mygtuką, bet svetainė užklausos nesiuntė. {desc}", Color.Firebrick);
                                return;
                            }
                            var (code, body) = whisperTcs.Task.Result;
                            Mark($"atsakymas {code}");
                            int retries5xx = 0;
                        handleCode:
                            if (code >= 200 && code < 300)
                            {
                                // The site only starts the trip; whether the game actually got there shows up in
                                // Client.txt as a new instance connection. If none comes, someone else bought it first.
                                string skipped = (gone + failed) > 0 ? $"  (praleista {gone + failed}: jau nupirkti)" : "";
                                if (logPos < 0)
                                {
                                    SetStatus($"{s.Name}: Keliauju: {desc}{skipped}  (Client.txt nerastas – kelionės patikrinti negaliu)", Color.DarkGreen);
                                    return;
                                }
                                SetStatus($"{s.Name}: žaidimas keliauja, tikrinu ar pavyko...", Color.DimGray);
                                if (await WaitForInstanceChange(logPos, 4000) || await PressInDemand(s, logPos))
                                {
                                    SetStatus($"{s.Name}: Nukeliavau: {desc}{skipped}", Color.DarkGreen);
                                    return;
                                }
                                failed++;
                                continue;
                            }
                            // 404 = that listing is gone, unless the page says it is "in demand" (then press again).
                            if (code == 404)
                            {
                                if (logPos >= 0 && await PressInDemand(s, logPos))
                                {
                                    string skipped = (gone + failed) > 0 ? $"  (praleista {gone + failed}: jau nupirkti)" : "";
                                    SetStatus($"{s.Name}: Nukeliavau (po „in demand“): {desc}{skipped}", Color.DarkGreen);
                                    return;
                                }
                                gone++;
                                await Task.Delay(400);
                                continue;
                            }
                            // 5xx = the trade/travel server is busy or down for a moment: press the same listing again a few times.
                            if (code >= 500 && retries5xx < 4 && !stopBuy)
                            {
                                retries5xx++;
                                SetStatus($"{s.Name}: PoE serveris laikinai neatsako (HTTP {code}) – bandau dar kartą ({retries5xx}/4)...", Color.DimGray);
                                await Task.Delay(2000 * retries5xx);
                                whisperTcs = new TaskCompletionSource<(int, string)>();
                                var again = await RunScript(ClickScript, JsonSerializer.Serialize(new Dictionary<string, object> { ["rid"] = ++requestId, ["index"] = index, ["again"] = true }));
                                if (again.ValueKind != JsonValueKind.Undefined && again.GetProperty("ok").GetBoolean())
                                {
                                    var w2 = await Task.WhenAny(whisperTcs.Task, Task.Delay(8000));
                                    if (w2 == whisperTcs.Task) { (code, body) = whisperTcs.Task.Result; Mark($"pakartota {code}"); goto handleCode; }
                                }
                            }
                            if (code >= 500)
                            {
                                SetStatus($"{s.Name}: PoE trade serveris neatsako (HTTP {code}). Tai GGG pusėje – pabandyk po kelių minučių. | {desc}", Color.Firebrick);
                                return;
                            }
                            SetStatus($"{s.Name}: Kelionė: HTTP {code} {Short(body)} | {desc}", Color.Firebrick);
                            return;
                        }
                        if (gone + failed >= 5) exhausted = true;
                        totalGone += gone; totalFailed += failed;
                    }
                    // Nothing left to try (all sold / in demand, or nothing listed yet): search again until found.
                    bool nothingFound = r.ValueKind != JsonValueKind.Undefined && !r.GetProperty("ok").GetBoolean()
                                        && r.TryGetProperty("msg", out var nm) && nm.GetString().StartsWith("Nieko nerasta");
                    if ((exhausted || nothingFound) && !stopBuy && round < MaxBuyRounds)
                    {
                        SetStatus($"{s.Name}: {(exhausted ? "visi pigiausi jau nupirkti" : "nieko nerasta")} – ieškau iš naujo ({round + 1}/{MaxBuyRounds}, spausk dar kartą – stabdyti)...", Color.DimGray);
                        for (int k = 0; k < 6 && !stopBuy; k++) await Task.Delay(500);   // keeps the search rate low
                        if (!stopBuy) continue;
                    }
                    if (exhausted)
                    {
                        SetStatus($"{s.Name}: {(stopBuy ? "sustabdyta" : $"po {round} paieškų nieko nepavyko")} – visi pigiausi skelbimai nupirkti arba „in demand“ (parduoti: {totalGone}, nepavyko nukeliauti: {totalFailed}).", Color.Firebrick);
                        return;
                    }
                    if (stopBuy && nothingFound) { SetStatus($"{s.Name}: sustabdyta – nieko nerasta.", Color.Firebrick); return; }
                    break;

                }

                bool ok = r.GetProperty("ok").GetBoolean();
                string msg = r.GetProperty("msg").GetString();
                if (!ok && (msg.Contains("HTTP 401") || msg.Contains("HTTP 403")))
                    msg += "  →  paspausk „Prisijungti“.";
                if (!ok && msg.Contains("HTTP 429"))
                    msg += "  →  per daug užklausų, palauk minutę.";
                SetStatus($"{s.Name}: {msg}", ok ? Color.DarkGreen : Color.Firebrick);
            }
            catch (Exception ex)
            {
                SetStatus($"{s.Name}: klaida – {ex.Message}", Color.Firebrick);
            }
            finally
            {
                Mark("pabaiga");
                LogNote($"{s.Name} laikai: {timing}");
                await Task.Delay(1500);   // small cooldown, keeps well inside the trade API rate limits
                busy = false;
            }
        }

        // The last travel attempt did not take. If the trade page shows the listing as "in demand", press the
        // site's retry (up to 3 times) and check Client.txt again. True = the game actually travelled.
        async Task<bool> PressInDemand(SavedSearch s, long logPos)
        {
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                whisperTcs = new TaskCompletionSource<(int, string)>();
                var d = await RunScript(DemandScript, JsonSerializer.Serialize(new Dictionary<string, object> { ["rid"] = ++requestId }));
                if (d.ValueKind == JsonValueKind.Undefined) return false;
                bool clicked = d.GetProperty("ok").GetBoolean();
                bool demand = d.TryGetProperty("demand", out var dm) && dm.ValueKind == JsonValueKind.True;
                LogNote($"in-demand patikra #{attempt}: paspausta={clicked}, demand={demand}, " +
                        (d.TryGetProperty("clicked", out var cl) ? $"mygtukas=\"{cl.GetString()}\", " : "") +
                        $"info={(d.TryGetProperty("info", out var inf) ? inf.GetRawText() : "")}");
                if (!clicked) return false;

                SetStatus($"{s.Name}: „in demand“ – spaudžiu dar kartą ({attempt})...", Color.DimGray);
                var w = await Task.WhenAny(whisperTcs.Task, Task.Delay(8000));
                if (w == whisperTcs.Task)
                {
                    var (code, _) = whisperTcs.Task.Result;
                    if (code >= 200 && code < 300 && await WaitForInstanceChange(logPos, 8000)) return true;
                }
                else if (await WaitForInstanceChange(logPos, 3000)) return true;
                await Task.Delay(500);
            }
            return false;
        }

        static void LogNote(string text)
        {
            try
            {
                Directory.CreateDirectory(Paths.Local);
                File.AppendAllText(Path.Combine(Paths.Local, "last_travel.txt"), $"--- {DateTime.Now:yyyy-MM-dd HH:mm:ss} [pastaba]\n{text}\n");
            }
            catch { }
        }

        // Set whenever the hidden page gets a new document (navigation, reload, site redirect/check).
        TaskCompletionSource<bool> docChanged = new();

        async Task<JsonElement> RunScript(string script, string paramsJson)
        {
            // If the page replaces its document while the script runs, the script dies with it and would never
            // answer. Run it again on the new document right away instead of waiting out the 30 s timeout.
            var deadline = DateTime.Now.AddSeconds(30);
            for (int attempt = 0; attempt < 4; attempt++)
            {
                pending = new TaskCompletionSource<JsonElement>();
                var dc = docChanged = new TaskCompletionSource<bool>();
                await worker.CoreWebView2.ExecuteScriptAsync(script.Replace("__PARAMS__", paramsJson));
                var left = deadline - DateTime.Now;
                if (left <= TimeSpan.Zero) break;
                var done = await Task.WhenAny(pending.Task, dc.Task, Task.Delay(left));
                if (done == pending.Task) return pending.Task.Result;
                if (done != dc.Task) break;
                LogNote($"puslapis persikrovė vykdant skriptą, kartoju ({attempt + 1}): {worker.CoreWebView2.Source} | {worker.CoreWebView2.DocumentTitle}");
                await Task.Delay(300);
                if (pending.Task.IsCompleted) return pending.Task.Result;
            }
            return pending.Task.IsCompleted ? pending.Task.Result : default;
        }

        static readonly string[] ClientLogCandidates =
        {
            @"C:\Program Files (x86)\Grinding Gear Games\Path of Exile 2 - poe2_production\logs\Client.txt",
            @"C:\Program Files (x86)\Grinding Gear Games\Path of Exile 2\logs\Client.txt",
            @"C:\Program Files (x86)\Steam\steamapps\common\Path of Exile 2\logs\Client.txt",
        };

        static string ClientLogPath()
        {
            foreach (var p in ClientLogCandidates) if (File.Exists(p)) return p;
            return null;
        }

        static long ClientLogLength()
        {
            var p = ClientLogPath();
            try { return p == null ? -1 : new FileInfo(p).Length; } catch { return -1; }
        }

        // True if the game connects to a new instance (the seller's hideout) after the given log offset.
        static async Task<bool> WaitForInstanceChange(long fromPos, int timeoutMs)
        {
            var p = ClientLogPath();
            if (p == null) return false;
            var end = DateTime.Now.AddMilliseconds(timeoutMs);
            while (DateTime.Now < end)
            {
                await Task.Delay(500);
                try
                {
                    using var fs = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    if (fs.Length <= fromPos) continue;
                    fs.Seek(fromPos, SeekOrigin.Begin);
                    using var sr = new StreamReader(fs, Encoding.UTF8);
                    string text = await sr.ReadToEndAsync();
                    if (text.Contains("Connecting to instance server") || text.Contains("[SCENE] Set Source"))
                        return true;
                }
                catch { }
            }
            return false;
        }

        static string Short(string s) => s == null ? "" : (s.Length > 200 ? s.Substring(0, 200) : s);

        void SetStatus(string text, Color color)
        {
            status.Text = text;
            status.ForeColor = color;
        }

        void LoadData()
        {
            try
            {
                if (File.Exists(Paths.DataFile))
                {
                    var d = JsonSerializer.Deserialize<AppData>(File.ReadAllText(Paths.DataFile));
                    if (d != null)
                    {
                        foreach (var s in d.Searches) searches.Add(s);
                        onTop.Checked = d.TopMost;
                        TopMost = d.TopMost;
                        overlayOnlyInGame.Checked = d.OverlayOnlyInGame;
                    }
                }
            }
            catch { }
        }

        void SaveData()
        {
            try
            {
                Directory.CreateDirectory(Paths.Roaming);
                var d = new AppData { Searches = new List<SavedSearch>(searches), TopMost = onTop.Checked, OverlayOnlyInGame = overlayOnlyInGame.Checked };
                File.WriteAllText(Paths.DataFile, JsonSerializer.Serialize(d, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { }
        }

        const string SearchScript = @"
(async () => {
  const P = __PARAMS__;
  const post = o => window.chrome.webview.postMessage(JSON.stringify(Object.assign({ rid: P.rid }, o)));
  try {
    const H = { 'Content-Type': 'application/json', 'X-Requested-With': 'XMLHttpRequest' };
    let query = P.query;
    if (!query) {
      const html = await (await fetch(P.pageUrl, { credentials: 'include' })).text();
      const i = html.indexOf('""state"":');
      if (i < 0) return post({ ok: false, msg: 'Nepavyko perskaityti paieškos iš nuorodos' });
      const j = html.indexOf('{', i);
      let depth = 0, k = j, inStr = false, esc = false;
      for (; k < html.length; k++) {
        const c = html[k];
        if (inStr) { if (esc) esc = false; else if (c === '\\') esc = true; else if (c === '""') inStr = false; continue; }
        if (c === '""') inStr = true;
        else if (c === '{') depth++;
        else if (c === '}') { depth--; if (depth === 0) break; }
      }
      query = JSON.parse(html.substring(j, k + 1));
    }
    query.status = { option: 'securable' };
    if (P.max > 0) {
      query.filters = query.filters || {};
      const tf = query.filters.trade_filters = query.filters.trade_filters || {};
      tf.filters = tf.filters || {};
      const old = tf.filters.price || {};
      tf.filters.price = { max: P.max };
      if (old.min != null) tf.filters.price.min = old.min;
    }
    const sr = await fetch('/api/trade2/search/poe2/' + encodeURIComponent(P.league),
      { method: 'POST', headers: H, credentials: 'include', body: JSON.stringify({ query, sort: { price: 'asc' } }) });
    const st = await sr.text();
    if (!sr.ok) return post({ ok: false, msg: 'Paieška: HTTP ' + sr.status + ' ' + st.slice(0, 200) });
    const s = JSON.parse(st);
    if (!s.result || s.result.length === 0)
      return post({ ok: false, msg: 'Nieko nerasta' + (P.max > 0 ? ' iki ' + P.max + ' ex' : '') });
    post({ ok: true, id: s.id, result: s.result.slice(0, 10) });
  } catch (e) {
    post({ ok: false, msg: 'Klaida: ' + e });
  }
})();";

        const string ClickScript = @"
(async () => {
  const P = __PARAMS__;
  const post = o => window.chrome.webview.postMessage(JSON.stringify(Object.assign({ rid: P.rid }, o)));
  try {
    const find = () => [...document.querySelectorAll('button, a')]
      .filter(b => /travel to hideout/i.test(b.textContent || '') && b.offsetParent !== null && !b.disabled && !b.hasAttribute('data-qb-tried')
        && !(P.skip || []).includes((b.closest('[data-id]') || { getAttribute: () => '' }).getAttribute('data-id')));
    // Buttons of listings already tried are skipped (the site may hide or change them after a failed travel).
    // The first attempt waits for the page to load; later ones only briefly, the list is already there.
    if (P.again) {
      const prev = document.querySelector('[data-qb-clicked]');
      if (prev && prev.offsetParent !== null && !prev.disabled) {
        window.__qbWhisper = '';
        prev.click();
        return post({ ok: true, desc: '' });
      }
      return post({ ok: false, msg: 'Ankstesnio mygtuko nebėra' });
    }
    let btns = find();
    const tries = P.index > 0 ? 12 : 100;
    for (let t = 0; t < tries && btns.length === 0; t++) { await new Promise(r => setTimeout(r, 250)); btns = find(); }
    if (btns.length === 0) {
      if (P.index > 0) return post({ ok: false, msg: 'Daugiau skelbimų nėra' });
      if ((P.skip || []).length && document.querySelectorAll('[data-id]').length > 0) return post({ ok: false, allTried: true, msg: 'Visi skelbimai jau bandyti' });
      // Say what the hidden page actually shows, so the cause (challenge page, login, language, empty) is visible.
      const body = (document.body ? document.body.innerText : '').replace(/\s+/g, ' ');
      const labels = [...document.querySelectorAll('button')].filter(b => b.offsetParent !== null)
        .map(b => (b.innerText || '').replace(/\s+/g, ' ').trim()).filter(Boolean).slice(0, 12);
      const rows = document.querySelectorAll('.resultset .row, [data-id]').length;
      let why = '';
      if (/verify you are human|just a moment|checking your browser|cloudflare/i.test(body + document.title)) why = 'svetainė rodo „patvirtink, kad esi žmogus“ patikrą – spausk „Atidaryti naršyklėje“ ir praeik ją';
      else if (/log ?in|sign ?in/i.test(location.pathname)) why = 'puslapis nukreipė į prisijungimą – spausk „Prisijungti“';
      else if (rows > 0) why = rows + ' skelbimų matau, bet be „Travel to Hideout“ mygtuko (mygtukai: ' + labels.join(' | ') + ')';
      else why = 'skelbimų sąrašas neužsikrovė';
      return post({ ok: false, msg: 'Rezultatų puslapyje nerasta „Travel to Hideout“: ' + why,
        diag: { url: location.href, title: document.title, rows, labels, body: body.slice(0, 600) } });
    }
    const b = btns[0];
    b.setAttribute('data-qb-tried', '1');
    const row = b.closest('[data-id]') || b.closest('.row') || b.parentElement;
    const pick = sel => { const e = row && row.querySelector(sel); return e ? e.innerText.replace(/\s+/g, ' ').trim() : ''; };
    const name = pick('.itemName') || pick('.itemHeader') || pick('[class*=""itemName""]') || pick('[class*=""typeLine""]');
    const price = (pick('.price') || '').replace(/Asking Price:\s*/i, '').replace(/Fee:.*$/i, '').trim();
    let desc = [name, price].filter(Boolean).join(' – ');
    if (!desc && row) desc = row.innerText.replace(/\s+/g, ' ').slice(0, 120);
    // Record the whisper response text inside the page: WebView2 often cannot hand it to the app.
    if (!window.__qbHook) {
      window.__qbHook = 1;
      const isW = u => /\/api\/trade2\/whisper/.test(String(u || ''));
      const of = window.fetch;
      window.fetch = async function (...a) {
        const r = await of.apply(this, a);
        try { const u = a[0] && a[0].url ? a[0].url : a[0]; if (isW(u)) r.clone().text().then(t => window.__qbWhisper = r.status + ' ' + t); } catch (e) {}
        return r;
      };
      const oo = XMLHttpRequest.prototype.open, os = XMLHttpRequest.prototype.send;
      XMLHttpRequest.prototype.open = function (m, u) { this.__qbu = u; return oo.apply(this, arguments); };
      XMLHttpRequest.prototype.send = function () {
        if (isW(this.__qbu)) this.addEventListener('loadend', () => { window.__qbWhisper = this.status + ' ' + this.responseText; });
        return os.apply(this, arguments);
      };
    }
    window.__qbWhisper = '';
    document.querySelectorAll('[data-qb-clicked]').forEach(e => e.removeAttribute('data-qb-clicked'));
    b.setAttribute('data-qb-clicked', '1');
    b.scrollIntoView({ block: 'center' });
    b.click();
    const lr = b.closest('[data-id]');
    post({ ok: true, desc, id: lr ? lr.getAttribute('data-id') : null });
  } catch (e) {
    post({ ok: false, msg: 'Klaida: ' + e });
  }
})();";

        // After a travel attempt that did not take: if the listing is "in demand", press whatever the site
        // offers to try again (a new prompt button in that row or a dialog, or the same button once more).
        const string DemandScript = @"
(async () => {
  const P = __PARAMS__;
  const post = o => window.chrome.webview.postMessage(JSON.stringify(Object.assign({ rid: P.rid }, o)));
  try {
    const sleep = ms => new Promise(r => setTimeout(r, ms));
    for (let t = 0; t < 8 && !window.__qbWhisper; t++) await sleep(250);
    const orig = document.querySelector('[data-qb-clicked]');
    const row = orig ? (orig.closest('[data-id]') || orig.closest('.row') || orig.parentElement) : null;
    const vis = e => e.offsetParent !== null && !e.disabled;
    const re = /demand|anyway|again|continue|confirm|teleport|retry/i;
    const whisper = window.__qbWhisper || '';
    let cand = null, texts = [];
    for (let t = 0; t < 8 && !cand; t++) {
      texts = [];
      const scopes = [row, ...document.querySelectorAll('.modal, [role=dialog], .popover, .notice, .alert')].filter(Boolean);
      for (const sc of scopes) for (const e of sc.querySelectorAll('button, a, .btn')) {
        if (!vis(e)) continue;
        const tx = (e.innerText || '').replace(/\s+/g, ' ').trim();
        if (tx) texts.push(tx);
        if (!cand && re.test(tx) && !/^travel to hideout$/i.test(tx)) cand = e;
      }
      if (!cand) await sleep(250);
    }
    const rowText = row ? row.innerText.replace(/\s+/g, ' ').slice(0, 400) : '';
    const demand = /demand/i.test(whisper) || /demand/i.test(rowText) || (cand && /demand/i.test(cand.innerText || ''));
    const info = { whisper: whisper.slice(0, 300), rowText, buttons: texts.slice(0, 15) };
    // Only press something when the page really says the item is in demand (or offers 'anyway').
    if (cand && !demand && !/anyway/i.test(cand.innerText || '')) cand = null;
    if (!cand && demand && orig && vis(orig)) cand = orig;
    if (!cand) return post({ ok: false, demand, info });
    const label = (cand.innerText || '').replace(/\s+/g, ' ').trim();
    window.__qbWhisper = '';
    cand.scrollIntoView({ block: 'center' });
    cand.click();
    post({ ok: true, demand, clicked: label, info });
  } catch (e) {
    post({ ok: false, demand: false, info: { error: String(e) } });
  }
})();";

        const string TravelScript = @"
(async () => {
  const P = __PARAMS__;
  const post = o => window.chrome.webview.postMessage(JSON.stringify(Object.assign({ rid: P.rid }, o)));
  try {
    const H = { 'Content-Type': 'application/json', 'X-Requested-With': 'XMLHttpRequest' };
    const fr = await fetch('/api/trade2/fetch/' + P.result.join(',') + '?query=' + P.id + '&realm=poe2',
      { headers: { 'X-Requested-With': 'XMLHttpRequest' }, credentials: 'include' });
    const ft = await fr.text();
    if (!fr.ok) return post({ ok: false, msg: 'Skelbimai: HTTP ' + fr.status + ' ' + ft.slice(0, 200) });
    const items = (JSON.parse(ft).result || []).filter(x => x && x.listing && x.listing.hideout_token);
    if (!items.length) return post({ ok: false, msg: 'Pigiausi skelbimai neturi „Travel to Hideout“' });
    // The cheapest listings are often already sold but still indexed ('Item no longer available').
    // Walk down the price list until one seller accepts the visit; stop on any other error.
    let gone = 0, lastErr = '';
    for (const it of items.slice(0, 5)) {
      const pr = it.listing.price || {}, acc = it.listing.account || {};
      const name = [it.item && it.item.name, it.item && it.item.typeLine].filter(Boolean).join(' ');
      const desc = name + ' – ' + pr.amount + ' ' + pr.currency + ' (' + (acc.lastCharacterName || acc.name || '?') + ')';
      if (P.max > 0 && pr.currency === 'exalted' && pr.amount > P.max) return post({ ok: false, msg: 'Per brangu: ' + desc });
      const wr = await fetch('/api/trade2/whisper',
        { method: 'POST', headers: H, credentials: 'include', body: JSON.stringify({ token: it.listing.hideout_token }) });
      const wt = await wr.text();
      if (wr.ok) return post({ ok: true, msg: 'Keliauju: ' + desc + (gone ? '  (' + gone + ' pigesni jau parduoti)' : '') + '  | serveris: ' + wt.slice(0, 150) });
      lastErr = 'Kelionė: HTTP ' + wr.status + ' ' + wt.slice(0, 200) + ' | ' + desc;
      if (wr.status !== 404 || !/no longer available/i.test(wt)) return post({ ok: false, msg: lastErr });
      gone++;
      await new Promise(r => setTimeout(r, 400));
    }
    post({ ok: false, msg: gone + ' pigiausi skelbimai jau parduoti. ' + lastErr });
  } catch (e) {
    post({ ok: false, msg: 'Klaida: ' + e });
  }
})();";
    }

    class LoginForm : Form
    {
        public LoginForm(CoreWebView2Environment env, string url = "https://www.pathofexile.com/login",
            string title = "Prisijunk prie pathofexile.com, tada uždaryk šį langą")
        {
            Text = title;
            Size = new Size(1200, 850);
            StartPosition = FormStartPosition.CenterParent;
            var wv = new WebView2 { Dock = DockStyle.Fill };
            Controls.Add(wv);
            Load += async (s, e) =>
            {
                await wv.EnsureCoreWebView2Async(env);
                TravelLog.Attach(wv.CoreWebView2, "rankinis", null);
                wv.CoreWebView2.Navigate(url);
            };
        }
    }

    static class TravelLog
    {
        // Records every "Travel to Hideout" exchange (request body, status, response) to last_travel.txt.
        public static void Attach(CoreWebView2 core, string tag, Action<int, string> onResult)
        {
            core.WebResourceResponseReceived += async (s, e) =>
            {
                if (e.Request.Uri.IndexOf("/api/trade2/whisper", StringComparison.OrdinalIgnoreCase) < 0) return;
                string req = "", body = "";
                try { if (e.Request.Content != null) using (var sr = new StreamReader(e.Request.Content)) req = await sr.ReadToEndAsync(); } catch { }
                int code = e.Response.StatusCode;
                // Report success/404 at once: GetContentAsync can hang for a long time before failing,
                // which used to hold the app at "spaudžiu..." while the game had already travelled.
                bool early = (code >= 200 && code < 300) || code == 404;
                if (early) onResult?.Invoke(code, "");
                try
                {
                    var contentTask = e.Response.GetContentAsync();
                    if (await Task.WhenAny(contentTask, Task.Delay(3000)) == contentTask)
                    {
                        var st = await contentTask;
                        if (st != null) using (var sr = new StreamReader(st)) body = await sr.ReadToEndAsync();
                    }
                    else body = "(atsakymo turinys neatėjo per 3 s)";
                }
                catch (Exception ex) { body = "(nepavyko perskaityti: " + ex.Message + ")"; }
                try
                {
                    Directory.CreateDirectory(Paths.Local);
                    File.AppendAllText(Path.Combine(Paths.Local, "last_travel.txt"),
                        $"--- {DateTime.Now:yyyy-MM-dd HH:mm:ss} [{tag}]\n{e.Request.Method} {e.Request.Uri}\nrequest: {req}\nstatus: {e.Response.StatusCode} {e.Response.ReasonPhrase}\nresponse: {body}\n");
                }
                catch { }
                if (!early) onResult?.Invoke(code, body);
            };
        }
    }
}
