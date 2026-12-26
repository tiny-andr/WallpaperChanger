using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace WallpaperChanger
{
    public partial class MainForm : Form, IMotionHost
    {
        // ---- shell ---------------------------------------------------------
        private TitleBar bar;
        private NavRail rail;
        private StatusBar footer;
        private Panel content;
        private readonly List<PageStack> pages = new List<PageStack>();
        private PageReveal pageVeil;
        private int currentPage = -1;
        private bool syncingPage;

        // Print-change direction shared by the hero preview and history strip
        // for the current wallpaper action: +1 next/forward, -1 previous.
        private int sweepDir = 1;
        private bool historySweep;
        // Whole-window palette crossfade (light <-> dark room).
        private ThemeState themeFrom;
        private ThemeState themeTo;
        private readonly MotionValue themeT = new MotionValue(1f);

        // ---- overview page -------------------------------------------------
        private PreviewBox nowPreview;
        private FlatButton btnPrev;
        private FlatButton btnNext;
        private KitLabel lblNowSource;
        private KitLabel lblKeyHint;
        // The overview settings row: the three rotation knobs as editable
        // dropdowns, so changing them needs no separate page.
        private KitDropdown cmbStyle;
        private KitDropdown cmbInterval;
        private KitDropdown cmbOrder;
        private HistoryList histList;
        private CardPanel histCard;
        private PageStack histPage;
        private readonly KitLabel[] factVal = new KitLabel[3];
        private readonly KitLabel[] factLab = new KitLabel[3];

        // ---- sources page --------------------------------------------------
        private CardPanel cardSrc;
        private SourceList srcList;
        private KitLabel lblSrcListNote;
        private FlatButton btnAddFolder;
        private FlatButton btnManualPick;
        // "On · 368 wallpapers" / "Off" next to the button: manual mode has no
        // switch of its own, so this is the only place that states it.
        private KitLabel lblManualBadge;
        private FlatButton btnAllOn;
        private FlatButton btnAllOff;
        private FlatButton btnRecount;
        // Bumped on every recount so a scan that is still running when the
        // list changes cannot write stale counts into the new rows.
        private int countGeneration;

        // ---- hotkeys (live on the general page) ----------------------------
        private KitLabel lblHkNextName;
        private KitLabel lblHkPrevName;
        private KitLabel lblHkNext;
        private KitLabel lblHkPrev;
        private KeyCapButton keyNext;
        private KeyCapButton keyPrev;

        // ---- general page --------------------------------------------------
        private ToggleSwitch swAutoStart;
        // Dependent on swAutoStart: greyed out while Start with Windows is off.
        private ToggleSwitch swStartTray;
        private KitLabel lblStartTrayTitle;
        private KitLabel lblStartTrayNote;
        private SegmentedControl segTheme;
        private KitDropdown cmbLang;
        private KitLabel lblCfgPath;
        private KitLabel lblAbout;
        private FlatButton btnOpenFolder;

        // ---- general page: software update ---------------------------------
        // The card is a small state machine: idle -> checking -> up to date /
        // available -> downloading -> launching. Nothing is installed without
        // the user choosing "Install update" in the startup prompt or on this
        // card; the startup check only reads the static release manifest.
        private enum UpdateState { Idle, Checking, UpToDate, Available, Downloading, Launching, Failed }

        private CardPanel cardUpdate;
        private KitLabel lblUpdateCurrent;
        private KitLabel lblUpdateStatus;
        private KitLabel lblUpdateAuto;
        private FlatButton btnUpdateCheck;
        private FlatButton btnUpdatePrimary;
        private FlatButton btnUpdateLink;
        private ToggleSwitch swUpdateCheck;
        private ProgressBar barUpdate;
        private UpdateInfo pendingUpdate;
        private CancellationTokenSource updateCts;
        private UpdateState updateState = UpdateState.Idle;
        private string updateError = "";
        private long updateDone;
        private long updateTotal;
        private int updatePercent;
        private int installedCopy = -1;   // -1 unknown, 0 portable, 1 installed
        private bool testForceInstalled;  // /updatewindow only
        private bool updatePromptOpen;    // modal startup prompt is on screen

        private NotifyIcon notifyIcon;
        private ContextMenuStrip trayMenu;
        private ToolStripMenuItem miPause;
        private ToolStripMenuItem miNext;
        private ToolStripMenuItem miPrev;
        private ToolStripMenuItem miManual;
        private ToolStripMenuItem miOpen;
        private ToolStripMenuItem miExit;
        private readonly HotkeyManager hotkeyManager;

        private System.Windows.Forms.Timer rotateTimer;
        private System.Windows.Forms.Timer uiTick;
        private System.Windows.Forms.Timer noticeTimer;

        // When the running timer will fire next. A fixed point in time, so the
        // displayed countdown counts DOWN to it instead of drifting every time
        // the status line repaints.
        private DateTime nextSwitchAt = DateTime.MinValue;
        private bool busy;
        private bool reallyExit;
        private bool trayNotified;
        private readonly Random rng = new Random();

        private List<string> workList = new List<string>();
        private int workIndex;
        private string lastApplied;
        private bool loadingUi;   // suppress change handlers while the UI is being initialized
        private bool dirty;       // unsaved changes present

        // Wallpapers actually applied by this program since startup, newest
        // last. The first entry is the wallpaper that was up when the program
        // started, so "previous" can step all the way back to it.
        private readonly List<string> history = new List<string>();
        private const int HistoryLimit = 300;

        // "Forward" stack for redo (browser-style back/forward): whenever
        // "previous" steps away from a wallpaper, that wallpaper is pushed
        // here, and the next "next" pops it and re-applies it instead of
        // picking a fresh random one. This keeps Next -> Prev -> Next
        // returning to the exact same image the user just stepped back from.
        private readonly List<string> forward = new List<string>();
        private int lastTotal;   // image count of the most recent scan, for the redo status line

        // The last Normal-state rectangle, kept so a maximised window can be
        // checked against the monitor the window actually came from. Screen
        // .FromControl would happily confirm the wrong monitor, because by then
        // the window is sitting on it.
        private Rectangle normalBounds;
        private FormWindowState lastState = FormWindowState.Normal;
        private bool unmaximizeQueued;

        // Set when the process was launched by the Startup shortcut: the
        // window stays in the tray so booting the machine does not drop a
        // dialog in the middle of the screen.
        private readonly bool startHidden;
        private bool allowVisible;

        // Width of the single right-hand control column on the general page
        // (theme segments / language dropdown). Both controls pin to the same
        // right edge with the same width, so their left edges line up.
        private const int LangColW = 200;

        public MainForm() : this(false)
        {
        }

        public MainForm(bool startHidden)
        {
            this.startHidden = startHidden;
            Text = "WallpaperChanger v" + Application.ProductVersion;
            StartPosition = FormStartPosition.CenterScreen;
            // Borderless, but the system frame style is kept alive so DWM
            // still hands over the shadow, Aero snap and native maximise.
            // WM_NCCALCSIZE answers 0, so the client area covers the whole
            // window and the custom title bar owns the top 46px.
            FormBorderStyle = FormBorderStyle.None;
            // The layout is a fixed 680px-wide design; maximising it just
            // stretches empty space and exposes every layout weakness. The
            // one window that benefits from being big - the wallpaper picker
            // - is its own dialog and stays resizable.
            MaximizeBox = false;
            MinimizeBox = true;
            // High-DPI: the DPI-aware app scales its own layout. Do NOT let
            // WinForms scale it as well.
            //
            // Every custom control and every layout call in this project
            // converts design pixels through Gfx.S(), which is DeviceDpi/96.
            // AutoScaleMode.Dpi multiplies by the same factor a second time, so
            // on a 150% monitor the shell was sized 1.5x while the content
            // boxes were scaled 1.5x *and* placed against the unscaled client
            // rectangle: the content panel came out wider than its own window
            // and the overview's two buttons collapsed to 32x24 and 0x24. Both
            // factors were 1.0 at 100%, which is why every 96-DPI machine
            // looked perfect and the 4K machine did not.
            //
            // AutoScaleMode.None leaves exactly one scaling mechanism - Gfx.S()
            // - and WindowW/WindowH stay design pixels whose physical size is
            // decided by the DPI the window lands on.
            AutoScaleMode = AutoScaleMode.None;
            // Size, not ClientSize: the window keeps WS_THICKFRAME for DWM's
            // shadow and snap, while WM_NCCALCSIZE suppresses the frame that
            // WinForms measures. Its idea of the client is 14px smaller than
            // the area that actually gets painted, so asking for a 980 client
            // produced a 994 window. Sizing the window itself is what makes
            // WindowW mean the pixels on screen.
            //
            // This is a DESIGN size; at runtime the window is scaled by the DPI
            // it lands on (see Theme.WindowW and Gfx.S).
            Size = new Size(Theme.WindowW, Theme.WindowH);
            // MinimumSize is in physical pixels, the constants are design pixels,
            // so it has to go through the same scale as everything else. Passing
            // the design number raw made the floor 653x413 design pixels at 150%,
            // which is why a window that had been clamped on a small screen could
            // never grow back.
            MinimumSize = ScaledMinimumSize();
            // No Padding: the shell has to start at (0,0) like the design's, or
            // the whole window sits 6px in from its own edge. Edge resizing does
            // not need a reserved band either - WM_NCHITTEST hands the outer
            // few pixels back as resize borders on its own.
            Font = new Font("Microsoft YaHei UI", 9F);
            BackColor = Theme.FormBack;

            // Suppress all "changed -> save" handlers from the very first
            // control creation (ApplyTexts also touches combo selections).
            loadingUi = true;
            hotkeyManager = new HotkeyManager(this);
            // The owner-drawn controls ask InputMode before painting a focus
            // ring, so it has to start watching before the window takes input.
            InputMode.Install();
            BuildUi();
            BuildTray();

            rotateTimer = new System.Windows.Forms.Timer();
            // Automatic rotation always advances to a fresh wallpaper (never
            // "redo"s a manual previous/next step).
            rotateTimer.Tick += delegate
            {
                nextSwitchAt = DateTime.Now + TimeSpan.FromMinutes(Config.IntervalMinutes);
                AutoRotate();
            };

            // A one-second UI pulse. The "next switch at" readout is a point
            // in time (nextSwitchAt), not "now + interval" - recomputing it
            // from now on every repaint made the countdown freeze at whatever
            // the last repaint happened to be, and any unrelated status
            // change silently pushed the target into the future.
            uiTick = new System.Windows.Forms.Timer();
            uiTick.Interval = 1000;
            uiTick.Tick += delegate { RefreshCountdown(); };
            uiTick.Start();

            // Footer notices are transient: long enough to read a sentence,
            // short enough that a stale "no pictures" cannot greet the user
            // ten minutes later.
            noticeTimer = new System.Windows.Forms.Timer();
            noticeTimer.Interval = 8000;
            noticeTimer.Tick += delegate { ClearNotice(); };

            Config.Load();
            // Resume the time-ordered walk where the last session stopped.
            // Leaving this null made every restart replay the pool from the
            // top, which reads as "the order was reset".
            lastApplied = InitialLastApplied();
            Theme.Set(Config.ThemeMode);
            ApplyTheme();
            Log.Write("config: hotkey=" + Config.Hotkey + ", folders=" + Config.Folders.Count
                + ", disabled=" + Config.DisabledFolders.Count);

            // Populate the controls without letting any "changed -> save"
            // handler run half-initialized, then persist once with the real
            // values. This keeps hotkey= from being clobbered to -1 on startup.
            loadingUi = true;
            try
            {
                LoadSettingsIntoUi();
                SyncAutoStartCheckbox();
            }
            finally
            {
                loadingUi = false;
            }
            SaveFromUi();
            dirty = false;
            RefreshDirty();
            RefreshStrip();
            SyncRailState();
            // Register the system-wide hotkeys now that the config has been
            // read. OnHandleCreated runs during construction - before
            // Config.Load() - so it registered the defaults (-1/-1, i.e.
            // nothing) and no other path ever did it again: the keys were
            // bound, shown and saved, and never registered with Windows.
            // The handle check inside ApplyHotkey keeps this safe when the
            // window has not been created yet; OnHandleCreated re-runs it.
            ApplyHotkey();
            // The source rows show a live wallpaper count, so the first scan
            // starts as soon as the list exists rather than when the user
            // happens to open the sources page.
            StartSourceCounts(false);

            // Never from a diagnostic run: those read the ini next to the exe,
            // and acting on it would repoint the user's autostart shortcut at a
            // test build (see Program.DiagnosticRun).
            if (Config.AutoStart && !Program.DiagnosticRun)
                AutoStartHelper.SetAutoStart(true, Config.AutoStartMinimized);

            // Remember the wallpaper that was up at startup as the oldest
            // "previous" target, so going back can reach it. Test mode never
            // reads the real desktop.
            if (!Program.TestMode)
            {
                try
                {
                    List<string> startWalls = WallpaperEngine.GetCurrentWallpaperPaths();
                    foreach (string p in startWalls)
                    {
                        if (!string.IsNullOrEmpty(p) && File.Exists(p))
                        {
                            PushHistory(p);
                            break;
                        }
                    }
                }
                catch
                {
                }
            }

            // If the current desktop wallpaper is already one from the configured
            // sources, don't immediately swap it - just start the timer.
            // A session the user paused stays hands-off from launch: neither the
            // start-up swap below nor the timer in RestartTimer may fire.
            // Diagnostic runs never swap the live wallpaper: a seeded sandbox
            // form is for layout inspection only.
            if (!Program.DiagnosticRun && !Config.RotationPaused
                && HasValidFolders() && !CurrentWallpaperInSource())
            {
                NextWallpaper();
            }
            RestartTimer();

            // The startup update check only reads the fixed release manifest
            // and waits a few seconds so it never competes with the first
            // wallpaper apply. Diagnostics are excluded: they must not touch
            // the network.
            if (Config.CheckUpdates && !Program.DiagnosticRun) StartUpdateAutoCheck();
        }

        private void BuildUi()
        {
            BuildShell();
            BuildOverviewPage();
            BuildSourcesPage();
            BuildGeneralPage();
            pageVeil = new PageReveal();
            content.Controls.Add(pageVeil);
            ShowPage(0);
        }

        // ---- shell ---------------------------------------------------------

        // The four chrome regions are laid out by hand against the REAL client
        // rectangle, not docked. With WS_THICKFRAME kept alive (for the DWM
        // shadow and snap) WinForms believes the client is 14px smaller than
        // the area WM_NCCALCSIZE actually hands back, so a docked layout
        // leaves an unpainted black strip along the right and bottom edges.
        private void LayoutChrome()
        {
            // Handle creation itself fires WM_SIZE (WmCreate -> UpdateBounds ->
            // OnResize) while bar/rail/footer/content are still null, so this
            // guard has to cover both conditions, not just the handle.
            if (!IsHandleCreated || bar == null || rail == null || footer == null || content == null) return;
            RECT c;
            GetClientRect(Handle, out c);
            int w = c.Right - c.Left;
            int h = c.Bottom - c.Top;
            int barH = Gfx.S(this, Theme.TitleBarH);
            int footH = Gfx.S(this, Theme.StatusBarH);
            int railW = Gfx.S(this, Theme.RailW);
            bar.SetBounds(0, 0, w, barH);
            rail.SetBounds(0, barH, railW, Math.Max(0, h - barH - footH));
            footer.SetBounds(0, Math.Max(barH, h - footH), w, Math.Min(footH, Math.Max(0, h - barH)));
            content.SetBounds(railW, barH, Math.Max(0, w - railW), Math.Max(0, h - barH - footH));
        }

        private void BuildShell()
        {
            content = new Panel();
            content.BackColor = Theme.FormBack;

            rail = new NavRail();
            rail.Width = Theme.RailW;
            rail.SelectedIndexChanged += delegate { if (!syncingPage) ShowPage(rail.SelectedIndex); };
            rail.PauseClicked += delegate { TogglePause(); };

            footer = new StatusBar();
            footer.Height = Theme.StatusBarH;
            footer.SaveClicked += delegate { SaveFromFooter(); };

            bar = new TitleBar();
            bar.Height = Theme.TitleBarH;
            bar.AppIcon = AppIconImage();
            bar.HasMaxButton = false;
            // No help button and no help window: the app has neither any more.

            // Dock order is the reverse of the add order: the content host
            // takes whatever is left once the three edges are claimed.
            Controls.Add(content);
            Controls.Add(rail);
            Controls.Add(footer);
            Controls.Add(bar);

            // The handle may already exist by now (it did once the crash log
            // showed WM_SIZE arriving during WmCreate), so the first chrome
            // layout has to happen here, not only in OnLoad/OnResize.
            LayoutChrome();
        }

        private static Image AppIconImage()
        {
            try
            {
                using (Icon ico = Icon.ExtractAssociatedIcon(Application.ExecutablePath))
                {
                    return ico == null ? null : ico.ToBitmap();
                }
            }
            catch
            {
                return null;
            }
        }

        // Page headers and card captions are resolved from Loc once, when the
        // page is built, and nothing re-reads them afterwards - so switching
        // the language used to leave every page title, page note and card
        // caption in the language the window was built in, while the controls
        // around them changed. The keys are kept here (never the resolved
        // strings) and replayed by ApplyTexts.
        private readonly List<string[]> pageTextKeys = new List<string[]>();
        private readonly List<CardPanel> cardTextRefs = new List<CardPanel>();
        private readonly List<string[]> cardTextKeys = new List<string[]>();

        // A page is a card stack whose header doubles as the page title.
        // Passing no keys gives a page that opens straight into its first
        // card, which is what the overview pane does.
        private PageStack NewPage(string titleKey, string noteKey)
        {
            PageStack p = new PageStack();
            p.Visible = false;
            pageTextKeys.Add(new string[] { titleKey, noteKey });
            if (titleKey != null)
            {
                p.Head.Title = Loc.T(titleKey);
                p.Head.Note = Loc.T(noteKey);
            }
            content.Controls.Add(p);
            pages.Add(p);
            return p;
        }

        // A card's caption and note, registered so a language switch reaches
        // them too. Either key may be null when the card carries no caption,
        // or when its note is filled in from live data instead (see
        // RefreshSourceSummary).
        private CardPanel CardText(CardPanel card, string titleKey, string noteKey)
        {
            cardTextRefs.Add(card);
            cardTextKeys.Add(new string[] { titleKey, noteKey });
            if (titleKey != null) card.Title = Loc.T(titleKey);
            if (noteKey != null) card.Note = Loc.T(noteKey);
            return card;
        }

        private void ShowPage(int index)
        {
            if (index < 0 || index >= pages.Count) return;
            int previous = currentPage;
            currentPage = index;
            for (int i = 0; i < pages.Count; i++) pages[i].Visible = i == index;
            if (rail.SelectedIndex != index)
            {
                // Setting the rail from here must not re-enter ShowPage and
                // restart the arrival twice.
                syncingPage = true;
                try { rail.SelectedIndex = index; }
                finally { syncingPage = false; }
            }
            // Lay the page out now that it is actually visible. A card's
            // ContentHeight skips children whose Control.Visible is false, and
            // a hidden page reports false for all of them - so any pass that
            // ran while this page was hidden (the deferred DPI pass in
            // SyncToCurrentDpi, or the construction-time one) left its cards
            // collapsed to their design height. The source list card came back
            // as a 80px strip with the list cut out of it.
            pages[index].RefreshLayout();
            // A real page switch arrives through a quick veil over the page
            // host; the rail's selected fill is gliding at the same time, so
            // the two read as one movement. The initial page and programmatic
            // same-page passes are already settled.
            if (pageVeil != null && previous >= 0 && previous != index
                && IsHandleCreated && Visible && !Motion.Reduced)
            {
                int w = content.ClientSize.Width > 0 ? content.ClientSize.Width : content.Width;
                int h = content.ClientSize.Height > 0 ? content.ClientSize.Height : content.Height;
                pageVeil.SetBounds(0, 0, w, h);
                pageVeil.Play(200);
            }
        }

        private static KitLabel Txt(LabelStyle style)
        {
            return Txt(style, false);
        }

        private static KitLabel Txt(LabelStyle style, bool muted)
        {
            KitLabel l = new KitLabel();
            l.Style = style;
            l.Muted = muted;
            return l;
        }

        // ---- overview ------------------------------------------------------

        private void BuildOverviewPage()
        {
            PageStack page = NewPage(null, null);

            // Hero: the print on the left (384x216 = 16:9), the facts and the
            // two switching actions on the right. Card height 258 leaves a
            // 222px body: the preview runs nearly edge to edge so the picture
            // is the first thing the eye lands on.
            CardPanel hero = page.AddCard(258);
            nowPreview = hero.AddChild(new PreviewBox(), 0, 3, 384, 216);
            nowPreview.EmptyText = Loc.T("ov.preview.none");

            const int rx = 408, rw = 276;
            // Three facts across the top of the right column. The mode is a
            // word ("All sources" / "Manual pick"), so it uses the 13px
            // semibold body face while the two counts use the larger stat
            // face; both sit centred in the same 30px box.
            string[] factKeys = { "ov.fact.pool", "ov.fact.total", "ov.fact.mode" };
            int[] factX = { 0, 86, 178 };
            int[] factW = { 86, 92, 98 };
            for (int i = 0; i < 3; i++)
            {
                LabelStyle vStyle = i == 2 ? LabelStyle.BodyBold : LabelStyle.StatNum;
                factVal[i] = hero.AddChild(Txt(vStyle), rx + factX[i], 4, factW[i], 30);
                factVal[i].Text = "0";
                factLab[i] = hero.AddChild(Txt(LabelStyle.Cap, true), rx + factX[i], 36, factW[i], 16);
                factLab[i].Text = Loc.T(factKeys[i]);
            }

            hero.AddChild(new Rule(), rx, 62, rw, 1);

            // Two equal switching buttons; Next is the single filled primary
            // action of the page, 44px tall so it reads as the main gesture.
            int btnW = (rw - Theme.GapCtl) / 2;
            btnPrev = hero.AddChild(new FlatButton(), rx, 82, btnW, 44);
            btnPrev.Kind = BtnKind.Secondary;
            btnPrev.Icon = IconKind.ArrowLeft;
            btnPrev.Click += delegate { PrevWallpaper(); };

            btnNext = hero.AddChild(new FlatButton(), rx + btnW + Theme.GapCtl, 82, btnW, 44);
            btnNext.Kind = BtnKind.Primary;
            btnNext.Icon = IconKind.ArrowRight;
            btnNext.IconTrailing = true;
            btnNext.Click += delegate { NextWallpaper(); };

            // Which source the current picture comes from, then the two
            // hotkeys as a quiet reminder under the buttons.
            lblNowSource = hero.AddChild(Txt(LabelStyle.Cap, true), rx, 142, rw, 18);
            lblKeyHint = hero.AddChild(Txt(LabelStyle.Cap, true), rx, 180, rw, 20);

            // Rotation rules: the three knobs that decide what "Next" and the
            // timer do. Editing one writes the config immediately.
            stripRow = page.AddCard(86);
            stripRow.Pad = 13;
            stripRow.PadX = 16;
            BuildStripCombo(out cmbStyle, "ov.strip.style");
            cmbStyle.Items = Loc.StyleNames();
            cmbStyle.SelectedIndexChanged += delegate
            {
                if (loadingUi) return;
                ApplyLive(false);
            };

            BuildStripCombo(out cmbInterval, "ov.strip.interval");
            cmbInterval.Items = Loc.IntervalNames();
            cmbInterval.SelectedIndexChanged += delegate
            {
                if (loadingUi) return;
                ApplyLive(true);
            };

            BuildStripCombo(out cmbOrder, "ov.strip.order");
            cmbOrder.Items = OrderNames();
            cmbOrder.SelectedIndexChanged += delegate
            {
                if (loadingUi) return;
                ApplyLive(false);
            };
            stripRow.LaidOut += delegate { LayoutStrip(); };

            // History: the last five prints in a filmstrip. The current one
            // carries the safelight ring; clicking any tile walks the timeline.
            histCard = CardText(page.AddCard(172), "hist.title", null);
            histPage = page;
            histList = histCard.AddChild(new HistoryList(), 0, 0, 684, 106);
            histList.EmptyText = Loc.T("hist.empty");
            histList.Caption = Loc.F("hist.recent", 5);
            histList.ItemClicked += delegate { OnHistoryRowClicked(); };
        }

        // ".k" caption above a dropdown, one column per knob.
        private CardPanel stripRow;
        private readonly List<KitLabel> stripKeys = new List<KitLabel>();
        private readonly List<KitDropdown> stripCombos = new List<KitDropdown>();

        // The rotation orders, in dropdown order: index 0 random, 1 newest
        // modified first, 2 oldest modified first - the same encoding as
        // Config.RotateOrder. One place, so the dropdown, the language reload
        // and the config index can never drift apart.
        private static string[] OrderNames()
        {
            return new string[] {
                Loc.T("ov.order.random"),
                Loc.T("ov.order.newest"),
                Loc.T("ov.order.oldest") };
        }

        private void BuildStripCombo(out KitDropdown box, string captionKey)
        {
            KitLabel k = stripRow.AddChild(Txt(LabelStyle.Cap, true), 0, 2, 180, 17);
            k.Text = Loc.T(captionKey);
            stripKeys.Add(k);
            box = stripRow.AddChild(new KitDropdown(), 0, 21, 180, Theme.InputH);
            stripCombos.Add(box);
        }

        // Three equal columns separated by equal gaps - the prototype's flex
        // row, with each column holding one caption + one dropdown.
        private void LayoutStrip()
        {
            if (stripRow == null || stripCombos.Count < 3) return;
            Rectangle b = stripRow.Body;
            if (b.Width <= 0) return;

            int gap = Gfx.S(this, 16);
            int colW = Math.Max(Gfx.S(this, 120), (b.Width - gap * 2) / 3);
            int x = b.Left;
            for (int i = 0; i < 3; i++)
            {
                int w = Math.Min(colW, Math.Max(0, b.Right - x));
                stripKeys[i].SetBounds(x, stripKeys[i].Top, w, stripKeys[i].Height);
                stripCombos[i].SetBounds(x, stripCombos[i].Top, w, stripCombos[i].Height);
                x += colW + gap;
            }
        }

        // ---- sources -------------------------------------------------------

        private void BuildSourcesPage()
        {
            PageStack page = NewPage("nav.sources", "src.page.note");

            btnAddFolder = page.Head.AddAction(new FlatButton(), 150);
            btnAddFolder.Kind = BtnKind.Secondary;
            btnAddFolder.Icon = IconKind.Plus;
            btnAddFolder.Click += delegate { AddSourceFolder(); };

            // The list card carries no height of its own worth speaking of: the
            // list reports what it needs and CardPanel.ContentHeight grows the
            // card to match, so adding a source makes the card taller instead
            // of hiding the last row.
            cardSrc = CardText(page.AddCard(80), "src.list.title", null);

            srcList = cardSrc.AddChild(new SourceList(), 0, 0, 684, 120);
            srcList.Changed += delegate { OnSourcesEdited(); };

            // Bulk actions act on the list, so they live in the list card's
            // header - right-aligned next to the title - instead of on the note
            // card underneath it. AddHeaderControl lays them out right to left,
            // so they are added rightmost first.
            btnRecount = cardSrc.AddHeaderControl(new FlatButton(), 128, Theme.BtnSmallH);
            btnRecount.Kind = BtnKind.Ghost;
            btnRecount.Compact = true;
            btnRecount.Icon = IconKind.Rotate;
            btnRecount.Click += delegate { StartSourceCounts(true); };

            btnAllOff = cardSrc.AddHeaderControl(new FlatButton(), 120, Theme.BtnSmallH);
            btnAllOff.Kind = BtnKind.Ghost;
            btnAllOff.Compact = true;
            btnAllOff.Click += delegate { srcList.SetAll(false); OnSourcesEdited(); };

            btnAllOn = cardSrc.AddHeaderControl(new FlatButton(), 120, Theme.BtnSmallH);
            btnAllOn.Kind = BtnKind.Ghost;
            btnAllOn.Compact = true;
            btnAllOn.Click += delegate { srcList.SetAll(true); OnSourcesEdited(); };

            // 120 + 120 + 128 + two 12px gaps + 12px of air before the title.
            cardSrc.HeaderReservedWidth = 404;

            // What the counts mean, plus the way into the manual picker. The
            // bulk buttons that used to share this row moved into the card
            // above.
            CardPanel acts = page.AddCard(120);
            lblSrcListNote = acts.AddChild(Txt(LabelStyle.CardNote, true), 0, 0, 684, 36);
            lblSrcListNote.Wrap = true;
            lblSrcListNote.Text = Loc.T("src.footnote");
            acts.AddChild(new Rule(), 0, 46, 684, 1);

            btnManualPick = acts.AddChild(new FlatButton(), 0, 62, 210, Theme.BtnH);
            btnManualPick.Kind = BtnKind.Secondary;
            btnManualPick.Icon = IconKind.Grid;
            btnManualPick.Click += delegate { OpenManualPicker(); };

            // Manual mode is on exactly when at least one wallpaper is checked,
            // so the state has to be readable without opening the picker.
            lblManualBadge = acts.AddChild(Txt(LabelStyle.Body, false), 222, 62, 440, Theme.BtnH);
            RefreshManualBadge();
        }

        // ---- general -------------------------------------------------------

        private void BuildGeneralPage()
        {
            PageStack page = NewPage("nav.general", "gen.page.note");

            // Each concern gets its own card: startup, appearance, language,
            // hotkeys, config & logs, updates. Appearance used to live inside
            // the startup card, which made two unrelated switches read as one.
            // Two rows, one concern: the master autostart switch on the header
            // line, then the dependent launch mode below a hairline. The
            // dependent row stays greyed (and keeps its stored value) while
            // autostart is off, so re-enabling autostart restores the choice.
            // Its switch is pinned right like the header one, and the text
            // columns stop short of it so nothing runs underneath.
            CardPanel cardStart = CardText(page.AddCard(132), "gen.startup.title", "gen.startup.note");
            cardStart.HeaderReservedWidth = 64;
            swAutoStart = cardStart.AddHeaderControl(new ToggleSwitch(), Theme.SwitchW, Theme.SwitchH);
            swAutoStart.CheckedChanged += delegate
            {
                if (loadingUi) return;
                ApplyLive(false);
                AutoStartHelper.SetAutoStart(Config.AutoStart, Config.AutoStartMinimized);
                SyncStartTrayEnabled();
            };

            cardStart.AddChild(new Rule(), 0, 0, 684, 1);
            lblStartTrayTitle = cardStart.AddChild(Txt(LabelStyle.BodyBold), 0, 10, 620, 20);
            lblStartTrayNote = cardStart.AddChild(Txt(LabelStyle.Cap, true), 0, 30, 620, 18);
            swStartTray = cardStart.AddRightChild(new ToggleSwitch(), 9, Theme.SwitchW, Theme.SwitchH);
            swStartTray.CheckedChanged += delegate
            {
                if (loadingUi) return;
                ApplyLive(false);
                // Written by ApplyLive; the shortcut's arguments are what the
                // next sign-in launch actually follows, so rewrite it now.
                if (Config.AutoStart) AutoStartHelper.SetAutoStart(true, Config.AutoStartMinimized);
            };

            CardPanel cardLook = CardText(page.AddCard(84), "gen.appearance", "gen.appearance.note");
            cardLook.HeaderReservedWidth = LangColW + 16;
            SegmentedControl segTh = new SegmentedControl();
            segTh.Items = new string[] { Loc.T("gen.light"), Loc.T("gen.dark") };
            segTheme = cardLook.AddHeaderControl(segTh, LangColW, 34);
            segTheme.SelectedIndexChanged += delegate
            {
                if (loadingUi) return;
                AppTheme want = segTheme.SelectedIndex == 1 ? AppTheme.Dark : AppTheme.Light;
                if (want == Theme.Current) return;
                SetThemeMode(want);
            };

            CardPanel cardLang = CardText(page.AddCard(84), "gen.language.title", "gen.language.note");
            cardLang.HeaderReservedWidth = LangColW + 16;

            cmbLang = cardLang.AddHeaderControl(new KitDropdown(), LangColW, Theme.InputH);
            cmbLang.Items = Loc.LanguageDisplayNames;
            // Leave "no selection": the real index comes from the saved
            // language in SyncLanguageCombo(). Selecting 0 unconditionally
            // made the box read 中文 even when the UI started up in English.
            cmbLang.SelectedIndexChanged += delegate
            {
                if (loadingUi) return;
                int i = cmbLang.SelectedIndex;
                if (i < 0 || i >= Loc.LanguageCodes.Length) return;
                ChangeLanguage(Loc.LanguageCodes[i]);
            };

            CardPanel cardHk = CardText(page.AddCard(184), "rot.hotkeys.title", "rot.hotkeys.note");

            lblHkNextName = cardHk.AddChild(Txt(LabelStyle.BodyBold), 0, 6, 320, 20);
            lblHkNext = cardHk.AddChild(Txt(LabelStyle.Cap, true), 0, 26, 320, 16);
            keyNext = cardHk.AddChild(new KeyCapButton(), 554, 6, 130, Theme.KbdH);
            keyNext.NoneText = Loc.T("main.hotkey.none");
            keyNext.CaptureText = Loc.T("rot.keycap.capture");
            keyNext.Captured += delegate
            {
                // Register first, persist only if Windows accepted it (see
                // CommitHotkey): saving first meant an unusable binding was
                // written to the ini and replayed on every launch.
                CommitHotkey(keyNext.Value, Config.HotkeyPrev);
            };

            cardHk.AddChild(new Rule(), 0, 50, 684, 1);

            lblHkPrevName = cardHk.AddChild(Txt(LabelStyle.BodyBold), 0, 60, 320, 20);
            lblHkPrev = cardHk.AddChild(Txt(LabelStyle.Cap, true), 0, 80, 320, 16);
            keyPrev = cardHk.AddChild(new KeyCapButton(), 554, 60, 130, Theme.KbdH);
            keyPrev.NoneText = Loc.T("main.hotkey.none");
            keyPrev.CaptureText = Loc.T("rot.keycap.capture");
            keyPrev.Captured += delegate
            {
                CommitHotkey(Config.Hotkey, keyPrev.Value);
            };

            CardPanel cardCfg = CardText(page.AddCard(156), "gen.config.title", null);

            btnOpenFolder = cardCfg.AddHeaderControl(new FlatButton(), 160, Theme.BtnSmallH);
            btnOpenFolder.Kind = BtnKind.Secondary;
            btnOpenFolder.Compact = true;
            btnOpenFolder.Click += delegate { OpenConfigFolder(); };

            lblCfgPath = cardCfg.AddChild(Txt(LabelStyle.MonoSm, true), 0, 4, 684, 18);
            cardCfg.AddChild(new Rule(), 0, 44, 684, 1);
            lblAbout = cardCfg.AddChild(Txt(LabelStyle.CardNote, true), 0, 58, 684, 18);

            BuildUpdateCard(page);
        }

        // "Software update": one card that owns the whole check/download/
        // install flow. It lives on the General page next to the other
        // application-level switches, not in a separate dialog - a modal
        // window for this would be a second self-painted dialog to maintain.
        //
        // Layout (design coordinates inside the 684px card body):
        //   row 0   current version (left)  +  "check at startup" + switch (right)
        //   rule
        //   status line (2 lines of wrap: the download percentage lives here)
        //   progress bar (visible while downloading only)
        //   action buttons (visible per state)
        private void BuildUpdateCard(PageStack page)
        {
            cardUpdate = CardText(page.AddCard(216), "update.title", "update.note");

            btnUpdateCheck = cardUpdate.AddHeaderControl(new FlatButton(), 120, Theme.BtnSmallH);
            btnUpdateCheck.Kind = BtnKind.Ghost;
            btnUpdateCheck.Compact = true;
            btnUpdateCheck.Icon = IconKind.Rotate;
            btnUpdateCheck.Click += delegate { StartUpdateCheck(true); };
            // The note must wrap before it reaches the Check button. Without
            // this the Japanese note ran underneath it and was clipped.
            cardUpdate.HeaderReservedWidth = 136;

            lblUpdateCurrent = cardUpdate.AddChild(Txt(LabelStyle.Sub), 0, 1, 360, 20);
            lblUpdateAuto = cardUpdate.AddChild(Txt(LabelStyle.Cap, true), 446, 1, 190, 20);
            lblUpdateAuto.Align = ContentAlignment.MiddleRight;
            swUpdateCheck = cardUpdate.AddRightChild(new ToggleSwitch(), 0, Theme.SwitchW, Theme.SwitchH);
            swUpdateCheck.CheckedChanged += delegate
            {
                if (loadingUi) return;
                ApplyLive(false);
            };

            cardUpdate.AddChild(new Rule(), 0, 30, 684, 1);

            lblUpdateStatus = cardUpdate.AddChild(Txt(LabelStyle.Sub, true), 0, 40, 684, 36);
            lblUpdateStatus.Wrap = true;

            barUpdate = cardUpdate.AddChild(new ProgressBar(), 0, 82, 684, 6);
            barUpdate.Visible = false;

            btnUpdatePrimary = cardUpdate.AddChild(new FlatButton(), 0, 96, 150, Theme.BtnH);
            btnUpdatePrimary.Kind = BtnKind.Primary;
            btnUpdatePrimary.Click += delegate { OnUpdatePrimary(); };
            btnUpdatePrimary.Visible = false;

            btnUpdateLink = cardUpdate.AddChild(new FlatButton(), 160, 96, 160, Theme.BtnH);
            btnUpdateLink.Kind = BtnKind.Secondary;
            btnUpdateLink.Click += delegate { OpenReleasesPage(); };
            btnUpdateLink.Visible = false;
        }

        // ---- update flow ---------------------------------------------------

        private bool UpdateBusy
        {
            get
            {
                return updateState == UpdateState.Checking ||
                       updateState == UpdateState.Downloading ||
                       updateState == UpdateState.Launching;
            }
        }

        private bool InstalledCopy
        {
            get
            {
                if (installedCopy < 0) installedCopy = Updater.IsInstalledCopy() ? 1 : 0;
                return installedCopy == 1;
            }
        }

        // The installer path is only offered when all of these hold: the
        // release publishes an installer, it publishes a SHA256 digest to verify
        // it, and this exe was installed by WallpaperChanger.iss. A portable
        // copy is sent to the download page instead - running the installer
        // would relocate it to Program Files, which is not an "update".
        private bool CanAutoInstall()
        {
            if (pendingUpdate == null) return false;
            if (string.IsNullOrEmpty(pendingUpdate.AssetUrl)) return false;
            if (pendingUpdate.AssetSize <= 0) return false;
            if (Updater.DigestHex(pendingUpdate.Sha256).Length != 64) return false;
            return (testForceInstalled || InstalledCopy);
        }

        private void RenderUpdateCard()
        {
            if (cardUpdate == null || lblUpdateStatus == null) return;
            string current = Application.ProductVersion;

            bool busy = UpdateBusy;
            btnUpdateCheck.Enabled = !busy;
            btnUpdateCheck.Text = Loc.T("update.check");
            btnUpdateCheck.Busy = updateState == UpdateState.Checking;
            lblUpdateCurrent.Text = Loc.F("update.current", current);
            lblUpdateAuto.Text = Loc.T("update.auto");
            // Not "hide everything, then let the switch re-show what it needs":
            // the download path calls this every 150 ms to move the percentage,
            // and toggling Visible that often made the bar and the button blink
            // about six times a second. The switch below now only assigns what
            // each state actually wants, and SetShown() skips the assignment
            // (and the WM_SHOWWINDOW round trip) when nothing changed.
            bool wantPrimary = false, wantLink = false, wantBar = false;

            switch (updateState)
            {
                case UpdateState.Idle:
                    lblUpdateStatus.Text = Loc.F("update.status.idle", current);
                    break;
                case UpdateState.Checking:
                    lblUpdateStatus.Text = Loc.F("update.status.checking", current);
                    break;
                case UpdateState.UpToDate:
                    lblUpdateStatus.Text = Loc.F("update.status.uptodate", current);
                    break;
                case UpdateState.Available:
                    if (pendingUpdate != null && !InstalledCopy && !testForceInstalled)
                    {
                        lblUpdateStatus.Text = Loc.F("update.status.available.portable",
                            pendingUpdate.Version, current);
                    }
                    else
                    {
                        lblUpdateStatus.Text = Loc.F("update.status.available",
                            pendingUpdate != null ? pendingUpdate.Version : "?", current);
                    }
                    if (CanAutoInstall())
                    {
                        btnUpdatePrimary.Text = Loc.T("update.install");
                        btnUpdatePrimary.Kind = BtnKind.Primary;
                        wantPrimary = true;
                        btnUpdateLink.Text = Loc.T("update.openpage");
                        wantLink = true;
                    }
                    else
                    {
                        btnUpdatePrimary.Text = Loc.T("update.openpage");
                        btnUpdatePrimary.Kind = BtnKind.Primary;
                        wantPrimary = true;
                    }
                    break;
                case UpdateState.Downloading:
                    lblUpdateStatus.Text = updateTotal > 0
                        ? Loc.F("update.status.downloading", updatePercent,
                            MbText(updateDone), MbText(updateTotal))
                        : Loc.F("update.status.downloading.nolen", updatePercent,
                            MbText(updateDone));
                    wantBar = true;
                    barUpdate.Value = updatePercent * 10;
                    btnUpdatePrimary.Text = Loc.T("update.cancel");
                    btnUpdatePrimary.Kind = BtnKind.Secondary;
                    wantPrimary = true;
                    break;
                case UpdateState.Launching:
                    lblUpdateStatus.Text = Loc.T("update.status.launching");
                    break;
                case UpdateState.Failed:
                    lblUpdateStatus.Text = Loc.F("update.status.failed", updateError);
                    btnUpdatePrimary.Text = Loc.T("update.retry");
                    btnUpdatePrimary.Kind = BtnKind.Secondary;
                    wantPrimary = true;
                    btnUpdateLink.Text = Loc.T("update.openpage");
                    wantLink = true;
                    break;
            }
            SetShown(btnUpdatePrimary, wantPrimary);
            SetShown(btnUpdateLink, wantLink);
            SetShown(barUpdate, wantBar);
        }

        // Assigns Visible only when it actually changes. Setting it to the value
        // it already has still runs through SetVisibleCore and sends
        // WM_SHOWWINDOW, and the download path re-renders this card every 150 ms
        // to move the percentage - which used to make the bar and the button
        // visibly blink for the whole download.
        private static void SetShown(Control c, bool show)
        {
            if (c == null) return;
            if (c.Visible == show) return;
            c.Visible = show;
        }

        private static string MbText(long bytes)
        {
            if (bytes <= 0) return "0.0";
            return (bytes / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture);
        }

        private void StartUpdateCheck(bool manual)
        {
            if (UpdateBusy) return;
            if (updateCts != null)
            {
                try { updateCts.Dispose(); } catch { }
                updateCts = null;
            }
            pendingUpdate = null;
            updateError = "";
            updateState = UpdateState.Checking;
            RenderUpdateCard();

            Task.Run(delegate
            {
                UpdateInfo info = null;
                string err = null;
                try
                {
                    info = Updater.QueryLatest(CancellationToken.None);
                }
                catch (Exception ex)
                {
                    err = ex.Message;
                    Log.Write("update: check failed: " + ex);
                }
                SafeUi(delegate
                {
                    if (err != null)
                    {
                        updateState = UpdateState.Failed;
                        updateError = err;
                        RenderUpdateCard();
                        if (manual) SetStatus(delegate { return Loc.F("update.status.failed", err); }, true);
                        return;
                    }
                    string current = Application.ProductVersion;
                    bool newer = Updater.IsNewer(info, current);
                    Log.Write("update: check current=" + current + " latest="
                        + (info != null ? info.Version : "<null>") + " newer=" + newer
                        + (newer ? " asset=" + info.AssetName + " size=" + info.AssetSize : ""));
                    if (newer)
                    {
                        pendingUpdate = info;
                        updateState = UpdateState.Available;
                        RenderUpdateCard();
                        bool skipped = Updater.IsVersionSkipped(info, Config.SkipVersion);
                        if (!skipped)
                        {
                            SetStatus(delegate { return Loc.F("update.notice.available", info.Version); });
                            if (!Program.DiagnosticRun)
                            {
                                ShowUpdatePrompt(info);
                            }
                            else if (!Visible && notifyIcon != null)
                            {
                                NotifyBalloon(3000, "WallpaperChanger",
                                    Loc.F("update.notice.available", info.Version), ToolTipIcon.Info);
                            }
                        }
                        else if (manual)
                        {
                            // Skipped versions stay silent on startup; a manual
                            // check still reports the result on the card.
                            SetStatus(delegate { return Loc.F("update.notice.available", info.Version); });
                        }
                    }
                    else
                    {
                        updateState = UpdateState.UpToDate;
                        RenderUpdateCard();
                        if (manual) SetStatus(delegate { return Loc.T("update.notice.uptodate"); });
                    }
                });
            });
        }

        // The first check happens a few seconds after startup: it must not
        // compete with the initial wallpaper apply, and a tray start should not
        // show network activity before the app has settled.
        private void StartUpdateAutoCheck()
        {
            Task.Run(delegate
            {
                try { Thread.Sleep(4000); } catch { return; }
                SafeUi(delegate
                {
                    if (!UpdateBusy) StartUpdateCheck(false);
                });
            });
        }

        // Modal prompt for a newer manifest version. "Later" leaves the card
        // in Available; "Skip this version" writes skip_version= so the next
        // startup check stays quiet until a newer release appears; "Install
        // update" closes the prompt, surfaces the General page so the progress
        // card is visible, and starts the verified download-and-install flow.
        private void ShowUpdatePrompt(UpdateInfo info)
        {
            if (updatePromptOpen || info == null) return;
            UpdatePromptResult choice = UpdatePromptResult.Later;
            updatePromptOpen = true;
            try
            {
                bool installed = InstalledCopy;
                bool autoInstall = CanAutoInstall();
                using (UpdatePromptForm dlg = new UpdatePromptForm(info,
                    Application.ProductVersion, installed, autoInstall))
                {
                    dlg.ShowDialog(this);
                    choice = dlg.Result;
                }
            }
            catch (Exception ex)
            {
                Log.Write("update: prompt failed: " + ex);
                return;
            }
            finally
            {
                updatePromptOpen = false;
            }

            if (choice == UpdatePromptResult.Update)
            {
                if (CanAutoInstall())
                {
                    ShowWindow();
                    ShowPage(2);
                    pages[2].RefreshLayout();
                    pages[2].ScrollTo(1000000);
                    StartDownload();
                }
                else
                {
                    OpenReleasesPage();
                }
            }
            else if (choice == UpdatePromptResult.OpenPage)
            {
                OpenReleasesPage();
            }
            else if (choice == UpdatePromptResult.Skip)
            {
                Config.SkipVersion = info.Version;
                bool ok = Config.Save();
                if (!ok) SetStatus(delegate { return Loc.T("status.savefail"); }, true);
                else SetStatus(delegate { return Loc.F("update.notice.skipped", info.Version); });
            }
        }

        private void StartDownload()
        {
            if (pendingUpdate == null || UpdateBusy) return;
            if (updateCts != null)
            {
                try { updateCts.Cancel(); updateCts.Dispose(); } catch { }
            }
            updateCts = new CancellationTokenSource();
            CancellationToken ct = updateCts.Token;
            updateDone = 0;
            updateTotal = pendingUpdate.AssetSize;
            updatePercent = 0;
            updateState = UpdateState.Downloading;
            RenderUpdateCard();
            SetStatus(delegate { return Loc.T("update.notice.downloading"); });

            UpdateInfo info = pendingUpdate;
            string dir = Updater.UpdatesDir();
            Task.Run(delegate
            {
                string path = null;
                string err = null;
                DateTime last = DateTime.MinValue;
                try
                {
                    path = Updater.Download(info, dir, delegate (long done, long total)
                    {
                        if (DateTime.UtcNow - last < TimeSpan.FromMilliseconds(150)) return;
                        last = DateTime.UtcNow;
                        SafeUi(delegate { OnUpdateProgress(done, total); });
                    }, ct);
                }
                catch (OperationCanceledException)
                {
                    SafeUi(OnUpdateCancelled);
                    return;
                }
                catch (Exception ex)
                {
                    err = ex.Message;
                    Log.Write("update: download failed: " + ex);
                }
                if (err != null)
                {
                    string e = err;
                    SafeUi(delegate
                    {
                        updateState = UpdateState.Failed;
                        updateError = e;
                        updatePercent = 0;
                        RenderUpdateCard();
                        SetStatus(delegate { return Loc.F("update.status.failed", e); }, true);
                    });
                    return;
                }
                string final = path;
                SafeUi(delegate { OnUpdateDownloaded(final); });
            });
        }

        private void OnUpdateProgress(long done, long total)
        {
            updateDone = done;
            if (total > 0) updateTotal = total;
            if (updateTotal > 0) updatePercent = (int)Math.Min(100, done * 100 / updateTotal);
            if (updateState == UpdateState.Downloading) RenderUpdateCard();
        }

        private void OnUpdateCancelled()
        {
            if (updateState != UpdateState.Downloading) return;
            updateState = pendingUpdate != null ? UpdateState.Available : UpdateState.Idle;
            updatePercent = 0;
            RenderUpdateCard();
            SetStatus(delegate { return Loc.T("update.notice.cancelled"); });
        }

        private void OnUpdateDownloaded(string installerPath)
        {
            if (string.IsNullOrEmpty(installerPath)) return;
            updateState = UpdateState.Launching;
            RenderUpdateCard();
            try
            {
                Updater.LaunchInstaller(installerPath);
            }
            catch (Exception ex)
            {
                // A cancelled UAC prompt lands here (Win32 error 1223): keep
                // the app running instead of leaving the user with nothing.
                Log.Write("update: installer launch failed: " + ex);
                updateState = UpdateState.Failed;
                updateError = ex.Message;
                RenderUpdateCard();
                SetStatus(delegate { return Loc.F("update.status.failed", ex.Message); }, true);
                return;
            }
            // Setup needs the exe to be gone. Its [Run] entry starts the new
            // build once the install finishes.
            BeginInvoke(new Action(delegate
            {
                reallyExit = true;
                if (notifyIcon != null) notifyIcon.Visible = false;
                Application.Exit();
            }));
        }

        private void OnUpdatePrimary()
        {
            switch (updateState)
            {
                case UpdateState.Available:
                    if (CanAutoInstall()) StartDownload();
                    else OpenReleasesPage();
                    break;
                case UpdateState.Downloading:
                    if (updateCts != null)
                    {
                        try { updateCts.Cancel(); } catch { }
                    }
                    break;
                case UpdateState.Failed:
                    // pendingUpdate is set when the download failed; otherwise
                    // it was the check itself that failed.
                    if (pendingUpdate != null) StartDownload();
                    else StartUpdateCheck(true);
                    break;
            }
        }

        private void OpenReleasesPage()
        {
            try
            {
                Updater.OpenReleasesPage();
            }
            catch (Exception ex)
            {
                SetStatus(delegate { return Loc.F("update.status.failed", ex.Message); }, true);
            }
        }

        // Re-apply every user-visible string of this form (and the tray) in
        // the active language. Called once after the controls exist and
        // again whenever the user switches the language, so no restart is
        // needed. Combo selections survive the item rebuilds.
        private void ApplyTexts()
        {
            // ---- shell
            rail.Items = new string[] {
                Loc.T("nav.overview"), Loc.T("nav.sources"),
                Loc.T("nav.general") };
            rail.Icons = new IconKind[] {
                IconKind.Grid, IconKind.Folder, IconKind.Gear };
            // Captions on the rotation card are not decided here:
            // ApplyTexts runs before the rotate timer exists, so a local
            // "is the timer enabled" test answers false and would stamp the
            // paused caption onto the card. SyncRailState owns the card.
            SyncRailState();
            bar.TitleText = Loc.T("app.name");
            bar.VersionText = "v" + Application.ProductVersion;
            bar.HelpText = Loc.T("win.help");
            footer.DirtyText = Loc.T("sb.dirty");
            footer.SaveText = Loc.T("main.btn.save");
            footer.AutoSavedText = Loc.T("sb.autosaved");

            // ---- page headers and card captions
            // These are resolved from Loc once, when the page is built, so
            // without this replay a language switch left them in the old
            // language while every control around them changed. Keys, never
            // resolved strings, are what the registration lists hold.
            for (int i = 0; i < pages.Count && i < pageTextKeys.Count; i++)
            {
                string[] k = pageTextKeys[i];
                if (k[0] == null) continue;
                pages[i].Head.Title = Loc.T(k[0]);
                pages[i].Head.Note = Loc.T(k[1]);
            }
            for (int i = 0; i < cardTextRefs.Count; i++)
            {
                string[] k = cardTextKeys[i];
                if (k[0] != null) cardTextRefs[i].Title = Loc.T(k[0]);
                if (k[1] != null) cardTextRefs[i].Note = Loc.T(k[1]);
            }

            // ---- overview
            nowPreview.Pill = Loc.T("ov.now.showing");
            nowPreview.EmptyText = Loc.T("ov.preview.none");
            btnPrev.Text = Loc.T("ov.prev");
            btnNext.Text = Loc.T("ov.next");
            string[] factKeys = { "ov.fact.pool", "ov.fact.total", "ov.fact.mode" };
            for (int i = 0; i < 3; i++) factLab[i].Text = Loc.T(factKeys[i]);
            histList.CurrentTag = Loc.T("hist.cur");
            histList.UndoableTag = Loc.T("hist.undoable");
            histList.BackTag = Loc.T("hist.back");
            histList.EmptyText = Loc.T("hist.empty");
            histList.Caption = Loc.F("hist.recent", 5);
            RebuildHistory();
            RefreshNowLabels();
            RefreshStrip();

            // ---- sources
            btnAddFolder.Text = Loc.T("src.add.folder");
            btnManualPick.Text = Loc.T("src.manual");
            RefreshManualBadge();
            btnAllOn.Text = Loc.T("src.allon");
            btnAllOff.Text = Loc.T("src.alloff");
            btnRecount.Text = Loc.T("src.refresh");
            lblSrcListNote.Text = Loc.T("src.footnote");
            srcList.EmptyText = Loc.T("src.empty");
            srcList.PendingText = Loc.T("src.count.pending");
            srcList.UnavailableText = Loc.T("src.count.unavailable");
            RefreshSourceSummary();

            // ---- overview settings row (language may have just changed)
            ReloadComboItems(cmbStyle, Loc.StyleNames());
            ReloadComboItems(cmbInterval, Loc.IntervalNames());
            ReloadComboItems(cmbOrder, OrderNames());
            RefreshStripCaptions();
            RefreshStrip();

            // ---- hotkeys
            lblHkNextName.Text = Loc.T("main.btn.next");
            lblHkPrevName.Text = Loc.T("main.btn.prev");
            lblHkNext.Text = Loc.T("rot.hk.note.next");
            lblHkPrev.Text = Loc.T("rot.hk.note.prev");
            keyNext.NoneText = Loc.T("main.hotkey.none");
            keyPrev.NoneText = Loc.T("main.hotkey.none");
            keyNext.CaptureText = Loc.T("rot.keycap.capture");
            keyPrev.CaptureText = Loc.T("rot.keycap.capture");

            // ---- general
            lblStartTrayTitle.Text = Loc.T("gen.startup.minimize");
            lblStartTrayNote.Text = Loc.T("gen.startup.minimize.note");
            SetSegItems(segTheme, new string[] { Loc.T("gen.light"), Loc.T("gen.dark") });
            btnOpenFolder.Text = Loc.T("gen.open.folder");
            lblCfgPath.Text = ConfigPathText();
            lblAbout.Text = Loc.F("gen.about.line", Application.ProductVersion, SupportedFormats());
            RenderUpdateCard();

            miNext.Text = Loc.T("tray.next");
            miPrev.Text = Loc.T("tray.prev");
            SyncPauseMenuText();
            miManual.Text = Loc.T("tray.manual");
            miOpen.Text = Loc.T("tray.open");
            miExit.Text = Loc.T("tray.exit");
            notifyIcon.Text = Loc.T("tray.tip");

            // Refresh only the countdown line; the first status line (if any)
            // is left to the next status event, which writes in the new
            // language. Avoids seeding a bogus "paused" line during
            // construction, when the rotate timer does not exist yet.
            RefreshStatusLine();

            // ---- accessible names (same localized captions painted beside
            // each self-drawn switch/dropdown, kept live across language changes)
            if (rail != null)
            {
                rail.AccessibleName = Loc.T("a11y.nav");
                rail.PauseAccessibleName = Loc.T("a11y.rotation");
            }
            if (cmbStyle != null) cmbStyle.AccessibleName = Loc.T("ov.strip.style");
            if (cmbInterval != null) cmbInterval.AccessibleName = Loc.T("ov.strip.interval");
            if (cmbOrder != null) cmbOrder.AccessibleName = Loc.T("ov.strip.order");
            if (histList != null) histList.AccessibleName = Loc.T("hist.title");
            if (srcList != null) srcList.AccessibleName = Loc.T("src.list.title");
            if (swAutoStart != null) swAutoStart.AccessibleName = Loc.T("gen.startup.title");
            if (swStartTray != null) swStartTray.AccessibleName = Loc.T("gen.startup.minimize");
            if (swUpdateCheck != null) swUpdateCheck.AccessibleName = Loc.T("update.auto");
            if (segTheme != null) segTheme.AccessibleName = Loc.T("gen.appearance");
            if (cmbLang != null) cmbLang.AccessibleName = Loc.T("gen.language.title");
            if (keyNext != null) keyNext.AccessibleName = Loc.T("a11y.hotkey.next");
            if (keyPrev != null) keyPrev.AccessibleName = Loc.T("a11y.hotkey.prev");
            if (barUpdate != null) barUpdate.AccessibleName = Loc.T("update.title");
        }

        // The bindings are not shown on the overview any more: they are edited
        // on the general page, which is where a person looks for them, and the
        // hint line under the two buttons was noise on a card that exists to
        // show what is on the screen right now.
        private string KbdHintText()
        {
            return Loc.F("ov.kbd.hint",
                KeyName(Config.Hotkey, 9), KeyName(Config.HotkeyPrev, 8));
        }

        private static string KeyName(int digit, int fallback)
        {
            int d = digit >= 0 ? digit : fallback;
            return "Ctrl+" + d;
        }

        // Replace a SegmentedControl's items while keeping the selection.
        // The control can change row count when its labels change language,
        // so the caller is expected to re-measure afterwards.
        private static void SetSegItems(SegmentedControl seg, string[] items)
        {
            if (seg == null) return;
            int sel = seg.SelectedIndex;
            seg.Items = items;
            if (sel >= 0 && sel < items.Length) seg.SelectedIndex = sel;
        }

        private static string ConfigPathText()
        {
            try
            {
                return Path.Combine(AppPaths.DataDir, "WallpaperChanger.ini");
            }
            catch
            {
                return "";
            }
        }

        private static string SupportedFormats()
        {
            return "jpg / png / jfif / bmp / webp / gif / tiff";
        }

        // Switch the whole UI language at runtime: update Loc, remember it
        // in the config and persist right away (a language choice is an
        // unambiguous one-click decision, no separate "save" needed).
        // Point the language box at the language that is actually in effect.
        // Guarded so the resulting SelectedIndexChanged does not re-enter
        // ChangeLanguage (which would re-save the config on startup).
        private void SyncLanguageCombo()
        {
            if (cmbLang == null) return;
            int want = 0;
            for (int i = 0; i < Loc.LanguageCodes.Length; i++)
            {
                if (string.Equals(Loc.LanguageCodes[i], Loc.Language, StringComparison.OrdinalIgnoreCase))
                {
                    want = i;
                    break;
                }
            }
            if (cmbLang.SelectedIndex == want) return;
            bool prev = loadingUi;
            loadingUi = true;
            try { cmbLang.SelectedIndex = want; }
            finally { loadingUi = prev; }
        }

        private void ChangeLanguage(string lang)
        {
            Loc.SetLanguage(lang);
            Config.Language = lang;
            Config.Save();
            // A notice is a finished sentence in whatever language was active
            // when it appeared; there is no renderer to re-run, so it would
            // keep sitting there in the old language. Dropping it beats a
            // half-translated footer.
            ClearNotice();
            SyncLanguageCombo();
            ApplyTexts();
        }

        // Set the colour scheme and remember it right away - like the
        // language, a theme click is an unambiguous one-click decision, so it
        // does not wait for the save button.
        private void SetThemeMode(AppTheme next)
        {
            bool animate = Motion.CanAnimate(this);
            ThemeState from = Theme.CaptureState();
            Theme.Set(next);
            Config.ThemeMode = next;
            Config.Save();
            if (animate)
            {
                ThemeState to = Theme.CaptureState();
                // Theme.Set resolved the target palette; put the old room back
                // and cross over to the new one on each animation tick.
                Theme.ApplyState(from);
                themeFrom = from;
                themeTo = to;
                themeT.Snap(0f);
                themeT.To(1f, 320f, MotionEase.OutCubic);
                Motion.Pump(this);
                ApplyTheme();
                SyncThemeSeg();
            }
            else
            {
                themeFrom = null;
                themeTo = null;
                themeT.Snap(1f);
                ApplyTheme();
                SyncThemeSeg();
            }
        }

        // Whole-window theme crossfade (see SetThemeMode). Every self-painted
        // control reads Theme.* live, so blending the palette and asking the
        // form to re-theme repaints the entire window in step - including
        // native controls, whose BackColor follows the same tokens.
        public bool StepMotion(double now)
        {
            if (themeFrom == null || themeTo == null) return false;
            bool live = themeT.Step(now);
            if (live)
            {
                Theme.ApplyBlend(themeFrom, themeTo, themeT.Value);
                ApplyTheme();
            }
            if (!themeT.Active && !live)
            {
                themeFrom = null;
                themeTo = null;
            }
            return live;
        }

        // Point the appearance segments at the theme actually in effect
        // without re-entering the change handler.
        private void SyncThemeSeg()
        {
            if (segTheme == null) return;
            int want = Theme.IsDark ? 1 : 0;
            if (segTheme.SelectedIndex == want) return;
            bool prev = loadingUi;
            loadingUi = true;
            try { segTheme.SelectedIndex = want; }
            finally { loadingUi = prev; }
        }

        // Repaint this window (and the tray menu) from the current palette.
        private void ApplyTheme()
        {
            Theme.ApplyTo(this);
            // The badge's ink comes from the palette, so it has to be re-picked
            // after ApplyTo rather than just repainted.
            RefreshManualBadge();
            Theme.ApplyMenuStrip(trayMenu);
            Theme.SetTitleBar(this);
            // The frame line follows the palette, so a theme switch repaints it
            // too instead of leaving a light-theme line on a dark window.
            if (IsHandleCreated) ApplyFrameBorderColor();
            Invalidate(true);
        }

        private void BuildTray()
        {
            trayMenu = new ContextMenuStrip();

            miNext = new ToolStripMenuItem();
            miNext.Click += delegate { NextWallpaper(); };
            trayMenu.Items.Add(miNext);

            miPrev = new ToolStripMenuItem();
            miPrev.Click += delegate { PrevWallpaper(); };
            trayMenu.Items.Add(miPrev);

            miPause = new ToolStripMenuItem();
            miPause.Click += delegate { TogglePause(); };
            trayMenu.Items.Add(miPause);

            miManual = new ToolStripMenuItem();
            miManual.Click += delegate { OpenManualPicker(); };
            trayMenu.Items.Add(miManual);

            miOpen = new ToolStripMenuItem();
            miOpen.Click += delegate { ShowWindow(); };
            trayMenu.Items.Add(miOpen);

            trayMenu.Items.Add(new ToolStripSeparator());

            miExit = new ToolStripMenuItem();
            miExit.Click += delegate
            {
                if (dirty)
                {
                    DialogResult r = MessageBox.Show(Loc.T("tray.exit.confirm"),
                        "WallpaperChanger", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                    if (r == DialogResult.Cancel) return;
                    if (r == DialogResult.Yes) SaveFromUi();
                }
                reallyExit = true;
                notifyIcon.Visible = false;
                Application.Exit();
            };
            trayMenu.Items.Add(miExit);

            notifyIcon = new NotifyIcon();
            notifyIcon.Icon = LoadAppIcon();
            notifyIcon.ContextMenuStrip = trayMenu;
            notifyIcon.DoubleClick += delegate { ShowWindow(); };
            // Test mode never adds a tray icon; the menu still exists so the
            // pause caption state can be read back from the real MainForm.
            notifyIcon.Visible = !Program.TestMode;

            // Fill every caption (controls + tray) in the active language.
            ApplyTexts();
        }

        // All tray balloons go through here so test mode can suppress them
        // without touching any production call site behaviour.
        private void NotifyBalloon(int timeout, string title, string text, ToolTipIcon icon)
        {
            if (Program.TestMode || notifyIcon == null) return;
            try { notifyIcon.ShowBalloonTip(timeout, title, text, icon); }
            catch { }
        }

        // Use the exe's own icon (the nice one embedded via ApplicationIcon)
        // so the tray and the window agree. Fall back to default if anything fails.
        private Icon LoadAppIcon()
        {
            try
            {
                return Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;
            }
            catch
            {
                return SystemIcons.Application;
            }
        }

        // "Add folder" straight from the sources page. Adding writes the list
        // straight away (ApplyLive) and starts counting the new folder.
        private void AddSourceFolder()
        {
            using (FolderBrowserDialog dlg = new FolderBrowserDialog())
            {
                dlg.Description = Loc.T("dialog.pickfolder");
                foreach (string f in srcList.Sources)
                {
                    if (Directory.Exists(f)) { dlg.SelectedPath = f; break; }
                }
                if (dlg.ShowDialog(this) != DialogResult.OK) return;

                string folder = dlg.SelectedPath;
                if (!srcList.AddSource(folder))
                {
                    SetStatus(delegate { return Loc.T("status.folder.dup"); }, true);
                    return;
                }
                OnSourcesEdited();
                StartSourceCounts(false);
                SetStatus(delegate { return Loc.F("status.folder.added", folder); });
            }
        }

        // A row was toggled, removed or added. Sources apply immediately like
        // every other setting: collect the working list into Config, write it,
        // and restart the timer if the enabled pool changed.
        private void OnSourcesEdited()
        {
            if (loadingUi) return;
            ApplyLive(true);
        }

        // Count the wallpapers in every source that does not have a count yet,
        // one folder at a time on a background thread. force clears the known
        // counts first, so the "recount" button re-reads the folders that were
        // scanned when the window opened.
        private void StartSourceCounts(bool force)
        {
            if (srcList == null) return;
            if (force) srcList.ClearCounts();

            List<string> todo = new List<string>();
            foreach (string f in srcList.Sources)
            {
                if (srcList.IsPending(f)) todo.Add(f);
            }
            RefreshSourceSummary();
            if (todo.Count == 0) return;

            if (btnRecount != null) btnRecount.Busy = true;
            bool recursive = Config.Recursive;
            int gen = ++countGeneration;
            Task.Run(delegate
            {
                // While counting, also work out how many wallpapers can actually
                // be rotated: the scan needed for the count has already read
                // every file, so intersecting it with the checked set costs
                // nothing extra. Without this the "in rotation" figure on the
                // overview card had no source until the first switch and fell
                // back to the number of STORED CHECKS, which disagrees with
                // "images scanned" as soon as a check points at a deleted file
                // (80 checks, 754 scanned, 68 actually rotatable).
                //
                // Counted over every configured source, not just the pending
                // ones in todo: a refresh only re-scans some of them, and a pool
                // built from that subset would be wrong.
                List<string> all = new List<string>();
                int scannedEnabled = 0;
                foreach (string f in todo)
                {
                    int n;
                    try
                    {
                        List<string> found = Directory.Exists(f)
                            ? ImageScanner.Scan(f, recursive) : null;
                        n = found == null ? -1 : found.Count;
                        // Only enabled sources rotate, so only their images can
                        // be part of the pool. Counting a disabled source's files
                        // into it would report images the user explicitly turned
                        // off.
                        if (found != null && Config.IsSourceEnabled(f))
                        {
                            all.AddRange(found);
                            scannedEnabled++;
                        }
                    }
                    catch
                    {
                        n = -1;
                    }
                    int val = n;
                    SafeUi(delegate
                    {
                        if (gen != countGeneration || srcList == null) return;
                        srcList.SetCount(f, val);
                        RefreshSourceSummary();
                    });
                }

                // All pending rows have reported; the recount spinner can stop
                // even when this is a partial refresh.
                SafeUi(delegate
                {
                    if (gen != countGeneration) return;
                    if (btnRecount != null) btnRecount.Busy = false;
                });

                // The pool is only meaningful when the checked set is in play;
                // otherwise every scanned image rotates and there is nothing to
                // intersect.
                if (Config.ManualPicked.Count == 0) return;
                // A partial refresh (only the pending rows) would build the pool
                // from a subset and report it as the whole thing.
                if (scannedEnabled != Config.EnabledFolders().Count) return;
                if (all.Count == 0) return;
                int poolCount;
                try { poolCount = RestrictToPicked(all).Count; }
                catch { return; }
                SafeUi(delegate
                {
                    if (gen != countGeneration) return;
                    // RefreshNowCard falls back to the stored check count on 0,
                    // so a legitimately empty pool keeps looking like "N checked".
                    if (poolCount > 0) lastTotal = poolCount;
                    RefreshNowCard();
                    SyncOverviewFacts();
                });
            });
        }

        // Reveal the folder holding the ini and the logs.
        private void OpenConfigFolder()
        {
            try
            {
                string dir = AppPaths.DataDir;
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                System.Diagnostics.Process.Start("explorer.exe", "\"" + dir + "\"");
            }
            catch (Exception ex)
            {
                SetStatus(delegate { return Loc.F("status.error", ex.Message); }, true);
            }
        }

        // Every setting applies the moment its control changes: collect the
        // controls into Config, write the ini, and tell the user only when the
        // write failed (then the footer's Save button appears as a retry).
        // restartTimer is true for changes that alter which picture comes next
        // or when: interval and the source list.
        private bool ApplyLive(bool restartTimer)
        {
            if (loadingUi) return false;
            ApplyFromUi();
            bool ok = Config.Save();
            dirty = !ok;
            RefreshDirty();
            if (!ok)
            {
                SetStatus(delegate { return Loc.T("status.savefail"); }, true);
                return false;
            }
            if (restartTimer) RestartTimer();
            RefreshSourceSummary();
            SyncOverviewFacts();
            RefreshNowCard();
            return true;
        }

        // Save from the status bar. Settings save themselves now, so this is
        // the retry after a failed write and the tray's exit path.
        private void SaveFromFooter()
        {
            bool hadValid = HasValidFolders();
            bool written = SaveFromUi();
            if (!written)
            {
                // Never claim success for a write that did not happen: the data
                // directory can be read-only or the disk full, and the old
                // version showed "已保存" anyway.
                SetStatus(delegate { return Loc.T("status.savefail"); }, true);
                RefreshDirty();
                return;
            }
            dirty = false;
            RefreshDirty();
            SetStatus(delegate { return Loc.T("status.saved"); });
            // A source may have been added or switched back on, and the list on
            // the sources page is only collected at save time - so this is
            // where a new pool starts being used. Counts are re-read for the
            // rows that have never been scanned.
            RestartTimer();
            StartSourceCounts(false);
            RefreshSourceSummary();
            // Gaining a first usable source normally starts the rotation with
            // one wallpaper, but not while the user has paused it.
            if (!hadValid && HasValidFolders() && !Config.RotationPaused) NextWallpaper();
            NotifyBalloon(1200, "WallpaperChanger", Loc.T("status.saved"), ToolTipIcon.Info);
        }

        // With settings saving themselves, the footer's save button is only a
        // retry affordance after a write failure; it stays hidden otherwise and
        // "changes save automatically" is printed in its place.
        private void RefreshDirty()
        {
            if (footer != null)
            {
                footer.DirtyText = Loc.T("sb.dirty");
                footer.SaveText = Loc.T("main.btn.save");
                footer.Dirty = dirty;
            }
        }

        // The overview echo of the three rotation settings.
        // Push the current config into the three overview dropdowns. Called
        // on load and after the language changes; the loadingUi guard keeps
        // the SelectedIndexChanged handlers from writing back mid-sync.
        private void RefreshStrip()
        {
            if (cmbStyle == null || cmbInterval == null || cmbOrder == null) return;
            string[] names = Loc.StyleNames();
            int si = Math.Min(Math.Max((int)Config.Style, 0), names.Length - 1);
            if (cmbStyle.SelectedIndex != si) cmbStyle.SelectedIndex = si;

            int ii = IndexOfInterval(Config.IntervalMinutes);
            if (ii < 0) ii = 2;
            if (cmbInterval.SelectedIndex != ii) cmbInterval.SelectedIndex = ii;

            int oi = Math.Min(Math.Max(Config.RotateOrder, 0), 2);
            if (cmbOrder.SelectedIndex != oi) cmbOrder.SelectedIndex = oi;
        }

        // Rebuild a dropdown's items for a new language, keeping whichever
        // item was selected (by index) selected.
        private void ReloadComboItems(KitDropdown box, string[] items)
        {
            if (box == null) return;
            int sel = box.SelectedIndex;
            box.Items = items;
            if (items.Length == 0) return;
            if (sel < 0 || sel >= items.Length) sel = 0;
            if (box.SelectedIndex != sel) box.SelectedIndex = sel;
        }

        // The three captions above the dropdowns, re-read in the new language.
        private void RefreshStripCaptions()
        {
            if (stripKeys.Count < 3) return;
            stripKeys[0].Text = Loc.T("ov.strip.style");
            stripKeys[1].Text = Loc.T("ov.strip.interval");
            stripKeys[2].Text = Loc.T("ov.strip.order");
            stripRow?.Relayout();
        }

        // ---- "now showing" card ---------------------------------------------

        // Path of the bitmap currently held by nowPreview, not merely the last
        // one asked for: a miss while its tile is still being generated must
        // not be mistaken for "already showing".
        private string lastPreviewPath;

        private void RefreshNowCard()
        {
            if (nowPreview == null) return;
            // A pending history sweep is consumed synchronously by the
            // RebuildHistory call that precedes this method; dropping it here
            // keeps a skipped/duplicate push from leaking into a later rebuild.
            historySweep = false;

            string cur = history.Count > 0 ? history[history.Count - 1] : null;
            bool has = !string.IsNullOrEmpty(cur);

            // The numbers on the hero come from the source list through
            // SyncOverviewFacts; this used to overwrite them with the last
            // switch's scan count, so "Images scanned" dropped back to 0 right
            // after a source count had reported the real total.
            SyncOverviewFacts();

            if (!has)
            {
                RefreshNowLabels();
                nowPreview.Image = null;
                lastPreviewPath = null;
                return;
            }
            if (string.Equals(cur, lastPreviewPath, StringComparison.OrdinalIgnoreCase))
            {
                // Same picture, new language or hotkey text around it.
                RefreshNowLabels();
                return;
            }

            Image ready = PreviewThumb(cur);
            if (ready == null)
            {
                // Never decode or wait for a thumbnail on the UI thread here.
                // A fresh wallpaper needs a new tile; the old code generated
                // it inline (and, after Generate learned to wait for an
                // in-flight key, parked the UI on it), which froze the window
                // and the mouse for the length of the decode. Leave the
                // outgoing print and its labels untouched until the
                // background request lands, then RefreshNowCard runs again
                // and plays the normal sweep into the new picture.
                RequestPreviewThumb(cur);
                return;
            }

            lastPreviewPath = cur;
            RefreshNowLabels();
            nowPreview.SweepDirection = sweepDir;
            nowPreview.Image = ready;
        }

        // Makes sure the current print's filmstrip tile is on its way without
        // blocking the caller. RequestMissingThumbs usually queued it moments
        // earlier (RebuildHistory runs before RefreshNowCard); this covers a
        // miss from any other refresh path. thumbRequested keeps a tile that
        // cannot be decoded from being retried on every tick.
        private void RequestPreviewThumb(string path)
        {
            if (thumbRequested.Contains(path)) return;
            thumbRequested.Add(path);
            Task.Run(delegate
            {
                try { ThumbCache.Generate(path, HistThumbW, HistThumbH); }
                catch { }
                SafeUi(delegate { RebuildHistory(); RefreshNowCard(); });
            });
        }

        // Text around the preview: the file name over the picture, the source
        // line under the buttons, and the hotkey reminder. Kept apart from the
        // thumbnail lookup because it changes on language / hotkey switches
        // where the picture itself stays the same.
        private void RefreshNowLabels()
        {
            if (nowPreview == null) return;
            string cur = history.Count > 0 ? history[history.Count - 1] : null;
            bool has = !string.IsNullOrEmpty(cur);
            nowPreview.Caption = has ? Path.GetFileName(cur) : "";
            if (lblNowSource != null)
            {
                lblNowSource.Text = has
                    ? Loc.T("ov.source") + " · " + SourceOf(cur)
                    : "";
            }
            if (lblKeyHint != null)
            {
                lblKeyHint.Text = Loc.F("ov.kbd.compact",
                    KeyName(Config.Hotkey, 9), KeyName(Config.HotkeyPrev, 8));
            }
        }

        // The preview needs a 16:9-ish thumbnail at the box's own size.
        //
        // Cache hits only: the preview size if it was cached, otherwise the
        // filmstrip's 264x148 tile, which is generated in the background and
        // shared with the history strip. A miss returns null immediately and
        // RequestPreviewThumb / RequestMissingThumbs fills it in later; this
        // method must never generate on the UI thread (a fresh /thumb child
        // measured up to ~0.4 s here, and the window does not repaint or
        // dispatch input meanwhile).
        private Image PreviewThumb(string path)
        {
            Bitmap exact = ThumbCache.Get(path, 374, 210);
            if (exact != null) return exact;
            return ThumbCache.Get(path, HistThumbW, HistThumbH);
        }

        // Live echo on the sources card header: how many sources exist, how
        // many are on, and how many images they hold in total. It reads the
        // list, not the config, because the list is what the user is editing
        // before the save button writes anything.
        private void RefreshSourceSummary()
        {
            if (cardSrc == null || srcList == null) return;
            int total = srcList.SourceCount;
            // Bulk actions act on rows, so they only exist while there are
            // rows; an empty list shows no dead buttons in its header.
            bool any = total > 0;
            if (btnAllOn != null) btnAllOn.Visible = any;
            if (btnAllOff != null) btnAllOff.Visible = any;
            if (btnRecount != null) btnRecount.Visible = any;
            int reserve = any ? 404 : 0;
            if (cardSrc.HeaderReservedWidth != reserve) cardSrc.HeaderReservedWidth = reserve;
            if (total == 0)
            {
                // The list body already carries the "no source yet" empty
                // state; repeating it as the card note said the same thing
                // twice in a row.
                cardSrc.Note = "";
                SyncOverviewFacts();
                return;
            }
            int off = 0;
            long sum = 0;
            bool pending = false;
            foreach (string f in srcList.Sources)
            {
                bool on = srcList.IsOn(f);
                if (!on) off++;
                if (srcList.IsPending(f)) { pending = true; continue; }
                int n = srcList.CountOf(f);
                if (n >= 0 && on) sum += n;
            }
            cardSrc.Note = Loc.F("src.summary", total, total - off, off,
                pending ? Loc.T("src.count.pending") : sum.ToString());
            // The overview's own numbers come from the same counts, so they are
            // real as soon as the folders have been scanned instead of staying
            // "0 / 0" until a wallpaper has actually been applied.
            SyncOverviewFacts();
        }

        // "参与轮换" / "扫描到图片" on the now-showing card, derived from the
        // source list rather than from the last rotation attempt. Zero was the
        // honest answer to "how many did the last pick scan" but a dishonest
        // answer to "how many pictures do I have", which is what the card is
        // read as - a folder with 193 images in it showed 0.
        private void SyncOverviewFacts()
        {
            if (srcList == null || factVal[0] == null) return;
            bool animate = IsHandleCreated && Visible;
            if (Config.ManualPicked.Count > 0)
            {
                // Same reasoning as RefreshNowCard: the pool that can actually be
                // rotated is the scanned count, and the stored check count is
                // only a stand-in until the first scan finishes.
                factVal[0].SetCount(lastTotal > 0 ? lastTotal : Config.ManualPicked.Count, animate);
                factVal[1].SetCount(SourceTotals(), animate);
                factVal[2].Text = Loc.T("ov.mode.manual");
                return;
            }
            long enabled = 0, all = 0;
            SourceTotals(out enabled, out all);
            factVal[0].SetCount(enabled, animate);
            factVal[1].SetCount(all, animate);
            factVal[2].Text = Loc.T("ov.mode.all");
        }

        private long SourceTotals()
        {
            long enabled = 0, all = 0;
            SourceTotals(out enabled, out all);
            return all;
        }

        private void SourceTotals(out long enabled, out long all)
        {
            enabled = 0;
            all = 0;
            if (srcList == null) return;
            foreach (string f in srcList.Sources)
            {
                if (srcList.IsPending(f)) continue;
                int n = srcList.CountOf(f);
                if (n < 0) continue;
                all += n;
                if (srcList.IsOn(f)) enabled += n;
            }
        }

        private static string SourceName(string folder)
        {
            try
            {
                string n = Path.GetFileName(folder.TrimEnd('\\', '/'));
                if (!string.IsNullOrEmpty(n)) return n;
            }
            catch
            {
            }
            return folder;
        }

        // Which configured source a wallpaper came from, for the history
        // rows. Falls back to a neutral label rather than showing a path.
        private string SourceOf(string file)
        {
            try
            {
                string full = Path.GetFullPath(file);
                string best = null;
                foreach (string f in Config.Folders)
                {
                    string root;
                    try { root = Path.GetFullPath(f); }
                    catch { continue; }
                    if (full.StartsWith(root.TrimEnd('\\', '/') + Path.DirectorySeparatorChar,
                        StringComparison.OrdinalIgnoreCase))
                    {
                        if (best == null || root.Length > best.Length) best = f;
                    }
                }
                if (best != null) return SourceName(best);
            }
            catch
            {
            }
            return Loc.T("hist.unknown.src");
        }

        private void LoadSettingsIntoUi()
        {
            HashSet<string> off = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string d in Config.DisabledFolders)
            {
                if (d != null) off.Add(d.Trim());
            }
            srcList.SetSources(new List<string>(Config.Folders), off);
            RefreshSourceSummary();
            SyncLanguageCombo();
            RefreshStrip();
            swAutoStart.Checked = Config.AutoStart;
            swStartTray.Checked = Config.AutoStartMinimized;
            if (swUpdateCheck != null) swUpdateCheck.Checked = Config.CheckUpdates;
            keyNext.Value = (Config.Hotkey >= 0 && Config.Hotkey <= 9) ? Config.Hotkey : -1;
            keyPrev.Value = (Config.HotkeyPrev >= 0 && Config.HotkeyPrev <= 9) ? Config.HotkeyPrev : -1;
            SyncThemeSeg();
        }

        private int IndexOfInterval(int minutes)
        {
            int[] vals = { 1, 5, 10, 30, 60, 360, 720, 1440 };
            for (int i = 0; i < vals.Length; i++) if (vals[i] == minutes) return i;
            return -1;
        }

        private int IntervalFromIndex(int idx)
        {
            int[] vals = { 1, 5, 10, 30, 60, 360, 720, 1440 };
            if (idx < 0 || idx >= vals.Length) return 10;
            return vals[idx];
        }

        // Read the controls into the in-memory Config (no disk write).
        private void ApplyFromUi()
        {
            // The source list is edited in place on its page; collecting it
            // here is what makes the save button the single write point.
            List<string> folders = new List<string>();
            foreach (string f in srcList.Sources) folders.Add(f);
            Config.Folders = folders;
            Config.DisabledFolders = srcList.DisabledList();

            Config.Style = (WallpaperStyle)Math.Max(0, cmbStyle.SelectedIndex);
            Config.IntervalMinutes = IntervalFromIndex(cmbInterval.SelectedIndex);
            // The dropdown and Config.RotateOrder share one encoding
            // (0 random, 1 newest first, 2 oldest first), clamped here so a
            // never-populated dropdown cannot write a bogus index.
            Config.RotateOrder = Math.Max(0, Math.Min(2, cmbOrder.SelectedIndex));
            Config.AutoStart = swAutoStart.Checked;
            // Kept even while the switch is greyed: it is the remembered
            // choice autostart will use again once switched back on.
            Config.AutoStartMinimized = swStartTray.Checked;
            if (swUpdateCheck != null) Config.CheckUpdates = swUpdateCheck.Checked;
            // Hotkeys are written straight to Config by the key caps on
            // commit, so there is nothing to collect for them here.
        }

        // Apply controls to memory AND persist to disk (save button / exit).
        private bool SaveFromUi()
        {
            ApplyFromUi();
            return Config.Save();
        }

        // At least one ENABLED source must exist on disk. Disabled sources
        // are ignored, so turning every source off also stops the timer.
        private bool HasValidFolders()
        {
            foreach (string f in Config.EnabledFolders())
            {
                if (Directory.Exists(f)) return true;
            }
            return false;
        }

        private void SyncAutoStartCheckbox()
        {
            swAutoStart.Checked = AutoStartHelper.AutoStartPointsHere();
            SyncStartTrayEnabled();
        }

        // "Minimize to tray on startup" only has a meaning while Windows
        // autostart is on: with autostart off the option is visibly disabled
        // (text ink and switch both use the disabled palette) and ignores the
        // pointer and keyboard. Its checked state is deliberately untouched.
        private void SyncStartTrayEnabled()
        {
            bool on = swAutoStart.Checked;
            if (swStartTray != null) swStartTray.Enabled = on;
            if (lblStartTrayTitle != null) lblStartTrayTitle.Enabled = on;
            if (lblStartTrayNote != null) lblStartTrayNote.Enabled = on;
        }

        // (Re)register the system-wide hotkeys (next + previous) from config.
        //
        // The guard's silent return is why "the keys do nothing" went unnoticed:
        // nothing in the log distinguished "registration failed" from "nobody
        // ever asked". The line below makes the request itself visible.
        private void ApplyHotkey()
        {
            Log.Write("hotkey: apply " + Config.Hotkey + "/" + Config.HotkeyPrev
                + " (manager=" + (hotkeyManager != null) + ", handle=" + IsHandleCreated + ")");
            if (hotkeyManager == null || !IsHandleCreated) return;
            string problem = hotkeyManager.Set(Config.Hotkey, Config.HotkeyPrev);
            if (problem != null) SetStatus(problem, true);
        }

        // Register the pair the user just picked, and only then remember it.
        // The old flow saved first and registered after, so a binding Windows
        // refused (already owned by another program, or the same digit used for
        // both actions) was persisted anyway: the failure showed for eight
        // seconds in the footer and every later launch reproduced it, with the
        // working binding already gone. On failure the previous digits are put
        // back in the config and in the ini, so the click is a no-op.
        private bool CommitHotkey(int next, int prev)
        {
            int oldNext = Config.Hotkey;
            int oldPrev = Config.HotkeyPrev;
            Config.Hotkey = next;
            Config.HotkeyPrev = prev;
            string problem = hotkeyManager == null || !IsHandleCreated
                ? null
                : hotkeyManager.Set(next, prev);
            if (problem == null)
            {
                Config.Save();
                RefreshHotkeyButtons();
                RefreshNowLabels();
                return true;
            }
            Config.Hotkey = oldNext;
            Config.HotkeyPrev = oldPrev;
            hotkeyManager.Set(oldNext, oldPrev);
            Config.Save();
            RefreshHotkeyButtons();
            RefreshNowLabels();
            SetStatus(problem, true);
            return false;
        }

        // The key buttons read their label from Config, so a rejected change has
        // to be reflected back into them or they keep showing the digit that was
        // never bound.
        private void RefreshHotkeyButtons()
        {
            if (keyNext != null)
            {
                keyNext.Value = Config.Hotkey;
                keyNext.Invalidate();
            }
            if (keyPrev != null)
            {
                keyPrev.Value = Config.HotkeyPrev;
                keyPrev.Invalidate();
            }
        }

        private void RestartTimer()
        {
            rotateTimer.Stop();
            // RestartTimer runs on launch and after every settings save. A
            // pause is a user decision that outlives both, so it is checked
            // here rather than only being represented by the timer being off.
            if (!Config.RotationPaused && Config.IntervalMinutes > 0 && HasValidFolders())
            {
                rotateTimer.Interval = Config.IntervalMinutes * 60000;
                nextSwitchAt = DateTime.Now + TimeSpan.FromMilliseconds(rotateTimer.Interval);
                rotateTimer.Start();
            }
            SyncPauseMenuText();
            RefreshStatusLine();
        }

        // The tray caption follows the timer: "pause" while rotation is live,
        // "resume" while it is stopped. ApplyTexts also runs while the form is
        // still being built and rotateTimer is null; treating that as live
        // keeps construction from stamping a bogus "resume" on the menu.
        private void SyncPauseMenuText()
        {
            if (miPause == null) return;
            bool running = rotateTimer == null || rotateTimer.Enabled;
            miPause.Text = running ? Loc.T("tray.pause") : Loc.T("tray.resume");
        }

        private void TogglePause()
        {
            if (rotateTimer.Enabled)
            {
                rotateTimer.Stop();
                // Pausing is a one-click decision like the theme or language:
                // save it straight away so quitting from the tray or closing
                // the app never loses it, and the next launch stays paused.
                Config.RotationPaused = true;
                Config.Save();
                SetStatus(delegate { return Loc.T("status.rotate.paused"); });
                NotifyBalloon(1200, "WallpaperChanger", Loc.T("status.paused"), ToolTipIcon.Info);
            }
            else
            {
                Config.RotationPaused = false;
                Config.Save();
                if (Config.IntervalMinutes > 0 && HasValidFolders())
                {
                    // Resuming starts a fresh full interval - the time spent
                    // paused should not count towards the next switch.
                    rotateTimer.Interval = Config.IntervalMinutes * 60000;
                    nextSwitchAt = DateTime.Now + TimeSpan.FromMilliseconds(rotateTimer.Interval);
                    rotateTimer.Start();
                    SetStatus(delegate { return Loc.T("status.rotate.resumed"); });
                    NotifyBalloon(1200, "WallpaperChanger", Loc.T("status.rotate.resumed"), ToolTipIcon.Info);
                }
                else
                {
                    // Stopped because there is nothing to rotate over (no
                    // enabled source on disk). Say so instead of claiming
                    // rotation resumed when the timer could not start.
                    SetStatus(delegate { return Loc.T("status.novalidfolder"); }, true);
                }
            }
            SyncPauseMenuText();
            RenderStatus();
        }

        // The rail's status card mirrors the rotate timer: dot colour, the
        // caption next to it, the pause button and its own countdown.
        private void SyncRailState()
        {
            if (rail == null || rotateTimer == null) return;
            bool on = rotateTimer.Enabled;
            // Everything about the card is set in this one method: the button's
            // label and its colour. The card has no other content - the old
            // dot + caption + countdown + caption stack said the same thing
            // three ways and could disagree with itself; the two properties
            // below are still kept in step for the footer's sake.
            rail.Rotating = on;
            rail.Countdown = on ? CountdownText() : "";
            rail.DotCaption = on ? Loc.T("rail.rotating") : Loc.T("rail.paused");
            // The card's second line names what a click will do; the state
            // itself is the first line next to the dot.
            rail.PauseText = on ? Loc.T("rail.rotating") : Loc.T("rail.paused");
            rail.CountdownCaption = on ? Loc.T("rail.click.pause") : Loc.T("rail.click.resume");
            rail.ButtonKind = on ? BtnKind.Primary : BtnKind.Secondary;
            rail.Invalidate();
        }

        private void ShowWindow()
        {
            allowVisible = true;
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
            BringToFront();
        }

        // A second launch of the exe asks the running copy to surface through
        // a named event; this is what that request ends up calling.
        public void ShowFromTray()
        {
            ShowWindow();
        }

        // Launched from the Startup shortcut: swallow the initial show request
        // and live in the tray instead. The handle is still created so the
        // timers, hotkeys and the show-request listener all work normally.
        protected override void SetVisibleCore(bool value)
        {
            if (startHidden && !allowVisible)
            {
                if (!IsHandleCreated) CreateHandle();
                base.SetVisibleCore(false);
                return;
            }
            base.SetVisibleCore(value);
        }

        // Open the manual wallpaper picker (modal, on the main window's own
        // screen). The picker persists straight to Config on its own 保存
        // button, so after it closes we only mirror a mode change.
        private void OpenManualPicker()
        {
            bool wasOn = Config.ManualPicked.Count > 0;
            using (ManualPickerForm dlg = new ManualPickerForm(this))
            {
                dlg.ShowDialog(this);
            }
            bool nowOn = Config.ManualPicked.Count > 0;
            RefreshStatusLine();
            RefreshManualBadge();
            if (wasOn != nowOn)
            {
                RefreshStatusLine();
                if (nowOn)
                    NotifyBalloon(1800, "WallpaperChanger",
                        Loc.F("balloon.manual.on", Config.ManualPicked.Count),
                        ToolTipIcon.Info);
                else
                    NotifyBalloon(1800, "WallpaperChanger",
                        Loc.T("balloon.manual.off"), ToolTipIcon.Info);
            }
        }

        // Manual "next" entry (hotkey / button / tray): redo-aware. If the
        // user pressed "previous" and is pressing "next" again, restore the
        // wallpaper they stepped away from instead of jumping to a new pick.
        private void NextWallpaper()
        {
            if (busy) { ReportBusy(); return; }
            if (!HasValidFolders())
            {
                SetStatus(delegate { return Loc.T("status.novalidfolder"); }, true);
                return;
            }

            busy = true;

            if (forward.Count > 0)
            {
                StartRedoTask();
                return;
            }

            StartFreshPickTask();
        }

        // Automatic rotation: always move to a fresh wallpaper and abandon
        // any pending redo (the user is effectively navigating anew), so a
        // stale "forward" entry can never pop back up later by surprise.
        private void AutoRotate()
        {
            if (busy) return;   // a tick during an in-flight switch is simply skipped
            if (Config.RotationPaused) return;   // a stray tick after pausing must not switch
            if (!HasValidFolders()) return;
            busy = true;
            StartFreshPickTask();
        }

        // Restore the most recent "previous"-departed wallpaper (redo).
        private void StartRedoTask()
        {
            string path = forward[forward.Count - 1];
            int total = lastTotal;
            string name = Path.GetFileName(path);
            // Pop only after the write lands. Removing it up front lost the
            // entry when Apply failed, so a retry could not restore that image.
            ApplyNavigation(path, delegate (bool ok)
            {
                if (ok)
                {
                    forward.RemoveAt(forward.Count - 1);
                    sweepDir = 1;
                    historySweep = true;
                    PushHistory(path);
                    RefreshNowCard();
                    Log.Write("next(redo): " + path);
                    string n1 = name; int t1 = total;
                    SetStatus(delegate { return Loc.F("status.current", n1, t1); });
                }
                else
                {
                    Log.Write("redo apply failed: " + path);
                    string n2 = name;
                    SetStatus(delegate { return Loc.F("status.applyfail", n2); }, true);
                }
            });
        }

        private void StartFreshPickTask()
        {
            forward.Clear();
            List<string> folders = Config.EnabledFolders();
            bool recursive = Config.Recursive;

            Task.Run(delegate
            {
                string picked = null;
                int count = 0;
                try
                {
                    List<string> imgs = ImageScanner.ScanMany(folders, recursive);
                    List<string> pool = RestrictToPicked(imgs);
                    count = pool.Count;
                    if (count == 0)
                    {
                        SafeUi(delegate
                        {
                            try
                            {
                                SetStatus(Config.ManualPicked.Count > 0
                                    ? Loc.T("status.manual.emptypool")
                                    : Loc.T("status.nopictures"));
                            }
                            finally { busy = false; }
                        });
                        return;
                    }
                    picked = PickNext(pool);
                }
                catch (Exception ex)
                {
                    Log.Write("scan error: " + ex.Message);
                    busy = false;
                    return;
                }

                if (picked != null)
                {
                    // Already on a worker thread: continue the write here and
                    // let the shared pipeline commit + return to the UI thread.
                    int pickedCount = count;
                    ApplyOnWorkerThen(picked, delegate (bool ok) { FinishApply(picked, pickedCount, ok); });
                }
                else
                {
                    // Nothing to switch to (a pool of one). Say so instead of
                    // resetting busy in silence: before this the timer tick just
                    // did nothing visible and "下一张" looked broken.
                    SafeUi(delegate
                    {
                        try { SetStatus(delegate { return Loc.T("status.nothingnext"); }, true); }
                        finally { busy = false; }
                    });
                }
            });
        }

        // Read every monitor's current wallpaper via IDesktopWallpaper and
        // return true only when ALL of them already belong to the source set.
        // Returns false on any error (so we err on the side of swapping).
        private bool CurrentWallpaperInSource()
        {
            try
            {
                List<string> current = WallpaperEngine.GetCurrentWallpaperPaths();
                if (current.Count == 0) return false;

                HashSet<string> currentSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string p in current)
                {
                    try { currentSet.Add(Path.GetFullPath(p)); }
                    catch { currentSet.Add(p); }
                }

                List<string> source = ImageScanner.ScanMany(Config.EnabledFolders(), Config.Recursive);
                if (source.Count == 0) return false;

                HashSet<string> sourceSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string s in source)
                {
                    try { sourceSet.Add(Path.GetFullPath(s)); }
                    catch { sourceSet.Add(s); }
                }

                foreach (string p in currentSet)
                {
                    if (!sourceSet.Contains(p)) return false;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        // The wallpaper write itself runs on a worker thread. Timed on the
        // reporting machine (/flowtest, 2026-10-17): 3.5-4.8 s per switch, of
        // which 1.5-2.8 s is the WM_SETTINGCHANGE broadcast and ~2 s is
        // SystemParametersInfo waiting for the shell to transcode the image.
        // On the UI thread that froze this window, the tray menu and the whole
        // desktop for the duration - Windows then reported "not responding",
        // and closing that dialog killed the app with no trace in the log.
        //
        // Every navigation path that lands a wallpaper ends here: fresh pick,
        // redo, previous and timeline jump. Applying and committing the resume
        // cursor are one operation, so a success path cannot forget to persist
        // last_applied. The write stays on the calling worker thread; only the
        // commit and the path-specific callback cross to the UI thread.
        private void ApplyOnWorkerThen(string path, Action<bool> onApplied)
        {
            bool ok = false;
            try { ok = WallpaperEngine.Apply(path, Config.Style); }
            catch { ok = false; }
            SafeUi(delegate
            {
                try
                {
                    if (ok) CommitApplied(path);
                    if (onApplied != null) onApplied(ok);
                }
                catch (Exception ex)
                {
                    Log.Write("apply error: " + ex.Message);
                    string em = ex.Message;
                    SetStatus(delegate { return Loc.F("status.error", em); }, true);
                }
                finally
                {
                    busy = false;
                }
            });
        }

        private void ApplyNavigation(string path, Action<bool> onApplied)
        {
            Task.Run(delegate { ApplyOnWorkerThen(path, onApplied); });
        }

        // The only place a landed wallpaper advances the resume cursor. Runs
        // on the UI thread and saves immediately so tray quit, upgrade or a
        // crash keeps the position the screen actually shows.
        private void CommitApplied(string path)
        {
            lastApplied = path;
            RememberApplied(path);
        }

        // Everything that has to touch the UI for a fresh pick once the shared
        // pipeline above reports the result. The cursor is already committed
        // on success; a failed pick never moves it.
        private void FinishApply(string path, int total, bool ok)
        {
            if (ok)
            {
                Log.Write("applied: " + path);
                sweepDir = 1;
                historySweep = true;
                PushHistory(path);
                lastTotal = total;
                // The overview's picture and caption must follow the switch
                // that just landed; before this the preview kept showing
                // the previous wallpaper until some unrelated status event.
                RefreshNowCard();
                string n3 = Path.GetFileName(path); int t3 = total;
                SetStatus(delegate { return Loc.F("status.current", n3, t3); });
            }
            else
            {
                Log.Write("apply failed: " + path);
                string n4 = Path.GetFileName(path);
                SetStatus(delegate { return Loc.F("status.applyfail", n4); }, true);
            }
        }

        // A click that lands while a switch is still running used to be dropped
        // with a bare "return": no status, no greying out, nothing. A switch
        // takes 2-5 s, and a slow/unreachable source stretches the scan in front
        // of it to tens of seconds, so users read the silence as "it froze" and
        // killed the process before the pending settings were ever saved.
        private void ReportBusy()
        {
            SetStatus(delegate { return Loc.T("status.busy"); });
        }

        private string PickNext(List<string> imgs)
        {
            if (Config.RandomOrder)
            {
                bool sameSet = workList.Count == imgs.Count;
                if (sameSet)
                {
                    for (int i = 0; i < imgs.Count; i++)
                    {
                        if (!string.Equals(workList[i], imgs[i], StringComparison.OrdinalIgnoreCase))
                        {
                            sameSet = false;
                            break;
                        }
                    }
                }
                if (!sameSet || workIndex >= workList.Count)
                {
                    workList = new List<string>(imgs);
                    ImageScanner.Shuffle(workList, rng);
                    workIndex = 0;
                    if (lastApplied != null && workList.Count > 1 &&
                        string.Equals(workList[0], lastApplied, StringComparison.OrdinalIgnoreCase))
                    {
                        string first = workList[0];
                        workList.RemoveAt(0);
                        workList.Add(first);
                    }
                }
                string p = workList[workIndex];
                workIndex = (workIndex + 1) % workList.Count;
                // Deliberately NOT writing lastApplied here: this runs on the
                // worker thread BEFORE the wallpaper is written, so a failed
                // apply would leave the cursor sitting on a picture that never
                // reached the screen (the order mode then "skips one" each time
                // it happens, and a restart resumes from the wrong place).
                // FinishApply commits it once the desktop really changed.
                return p;
            }
            else
            {
                // Newest / oldest modified first. The order is a property of
                // the pool, so it is rebuilt on every pick rather than carried
                // in workIndex: the pool changes whenever the checked set or
                // the source list does, and a stale index would then jump
                // around. Resume after whatever is on screen instead, and
                // start from the first entry when that wallpaper has left the
                // pool - or on the first pick after a restart.
                List<string> ordered = SortByModTime(imgs, Config.RotateOrder == 1);
                return NextInOrder(ordered, lastApplied);
            }
        }

        // Pool order for the two time-based modes. Ties (the same timestamp to
        // the tick, common for a batch of files written at once) fall back to
        // the natural path order, so the sequence stays deterministic instead
        // of depending on what List.Sort does with equal keys.
        //
        // internal static on purpose: /ordertest drives it with real files, so
        // the order is assertable headless - no window, no ini, no wallpaper.
        internal static List<string> SortByModTime(List<string> imgs, bool newestFirst)
        {
            Dictionary<string, long> ticks = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (string p in imgs)
            {
                long t = 0;
                try
                {
                    FileInfo fi = new FileInfo(p);
                    if (fi.Exists) t = fi.LastWriteTimeUtc.Ticks;
                }
                catch
                {
                }
                ticks[p] = t;
            }

            List<string> ordered = new List<string>(imgs);
            ordered.Sort(delegate (string a, string b)
            {
                long ta, tb;
                if (!ticks.TryGetValue(a, out ta)) ta = 0;
                if (!ticks.TryGetValue(b, out tb)) tb = 0;
                if (ta != tb)
                {
                    if (newestFirst) return ta > tb ? -1 : 1;
                    return ta < tb ? -1 : 1;
                }
                return ImageScanner.NaturalCompare(a, b);
            });
            return ordered;
        }

        // The pool entry that follows whatever is on screen; the first entry
        // when that wallpaper is not in the pool, or on the first pick after a
        // restart. Walking from lastApplied instead of a stored index is what
        // keeps the sequence sane when the checked set changes under it.
        internal static string NextInOrder(List<string> ordered, string lastApplied)
        {
            if (ordered == null || ordered.Count == 0) return null;
            // A pool of one has nowhere to go: (0 + 1) % 1 == 0 returned the same
            // file, so every timer tick re-applied the wallpaper that was already
            // on screen - a 2-5 s SPI write plus a full WM_SETTINGCHANGE broadcast
            // per interval, and the desktop visibly flashed. Nothing to do means
            // nothing to do.
            if (ordered.Count == 1) return null;
            if (lastApplied != null)
            {
                for (int i = 0; i < ordered.Count; i++)
                {
                    if (string.Equals(ordered[i], lastApplied, StringComparison.OrdinalIgnoreCase))
                    {
                        return ordered[(i + 1) % ordered.Count];
                    }
                }
            }
            return ordered[0];
        }

        // What a fresh session should treat as "on screen right now": the
        // wallpaper the ini says was applied last. Null when there is no
        // record (first run, or a config written before the key existed), and
        // the walk then starts at the front of the pool as it always did.
        internal static string InitialLastApplied()
        {
            string p = Config.LastApplied;
            return string.IsNullOrEmpty(p) ? null : p;
        }

        // Persist the wallpaper that just landed, so the next session resumes
        // after it. Written straight away rather than on the footer's save
        // button: it records where the sequence stopped, and a tray quit or a
        // kill - neither of which presses that button - must not lose it.
        private void RememberApplied(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            if (string.Equals(Config.LastApplied, path, StringComparison.OrdinalIgnoreCase)) return;
            Config.LastApplied = path;
            Config.Save();
        }

        // When any wallpaper is checked, narrow a fresh scan result down to
        // the checked set (unchecked files never enter rotation). Otherwise
        // the list is returned unchanged, so order/random modes keep working
        // on the full pool exactly as before.
        private List<string> RestrictToPicked(List<string> imgs)
        {
            if (Config.ManualPicked.Count == 0) return imgs;
            HashSet<string> pick = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string p in Config.ManualPicked)
            {
                try { pick.Add(Path.GetFullPath(p)); }
                catch { }
            }
            List<string> pool = new List<string>();
            foreach (string p in imgs)
            {
                bool ok = false;
                try { ok = pick.Contains(Path.GetFullPath(p)); }
                catch { }
                if (ok) pool.Add(p);
            }
            return pool;
        }

        // Remember an applied wallpaper (newest last). Called on the UI thread
        // only; duplicates of the current entry are ignored.
        private void PushHistory(string path)
        {
            try { path = Path.GetFullPath(path); }
            catch { }
            int n = history.Count;
            if (n > 0 && string.Equals(history[n - 1], path, StringComparison.OrdinalIgnoreCase)) return;
            history.Add(path);
            if (history.Count > HistoryLimit) history.RemoveRange(0, history.Count - HistoryLimit);
            RebuildHistory();
        }

        // Park a wallpaper that "previous" stepped away from (newest pushed
        // last). "Next" pops this stack to redo. Mirrors PushHistory's dedupe.
        private void PushForward(string path)
        {
            try { path = Path.GetFullPath(path); }
            catch { }
            int n = forward.Count;
            if (n > 0 && string.Equals(forward[n - 1], path, StringComparison.OrdinalIgnoreCase)) return;
            forward.Add(path);
            // Bounded like history: without a cap, stepping back through a long
            // session kept growing this stack, and every entry cost a 264x148
            // thumbnail written to disk for a tile the five-wide strip can never
            // show.
            if (forward.Count > HistoryLimit) forward.RemoveRange(0, forward.Count - HistoryLimit);
            RebuildHistory();
        }

        // ---- history timeline ----------------------------------------------

        // The design wants one list containing the whole trail, with the
        // current entry inside it. The model behind it is still history +
        // forward: history runs oldest -> newest and ends at the current
        // wallpaper, and forward (reversed) continues past it. So the
        // timeline is history ++ reverse(forward) and the current position is
        // always history.Count - 1.
        private List<string> Timeline()
        {
            List<string> t = new List<string>(history);
            for (int i = forward.Count - 1; i >= 0; i--) t.Add(forward[i]);
            return t;
        }

        private int histHi = -1;   // timeline index shown in the first tile

        private void RebuildHistory()
        {
            if (histList == null) return;
            int sweep = historySweep ? sweepDir : 0;
            historySweep = false;
            List<string> t = Timeline();
            int cur = history.Count - 1;

            if (t.Count == 0)
            {
                histHi = -1;
                histList.SetRows(null, null, null, -1);
                SizeHistoryCard(0);
                return;
            }

            // Newest first, up to five tiles: the current wallpaper and the four
            // before it. The old list reached two either side of the current
            // entry; a filmstrip reads backwards from "now".
            int n = Math.Min(5, t.Count);
            string[] names = new string[n];
            string[] metas = new string[n];
            Image[] thumbs = new Image[n];
            int dispCur = -1;

            for (int r = 0; r < n; r++)
            {
                int ti = t.Count - 1 - r;              // newest first
                string p = t[ti];
                names[r] = Path.GetFileName(p);
                metas[r] = ti == cur ? Loc.T("hist.cur") : Loc.T("hist.seen");
                thumbs[r] = ThumbCache.Get(p, 264, 148);
                if (ti == cur) dispCur = r;
            }

            histHi = t.Count - 1;
            histList.SetRows(names, metas, thumbs, dispCur, sweep);
            SizeHistoryCard(n);
            RequestMissingThumbs(t);
        }

        // The history card follows the strip's own height: one row of 16:9 tiles
        // plus its padding, and a shorter card when there is nothing to show.
        private void SizeHistoryCard(int tiles)
        {
            if (histCard == null || histPage == null) return;
            // Design pixels throughout: the strip reports its design height and
            // PageStack scales card heights by Gfx.S a second time.
            int listH = tiles > 0 ? histList.PreferredHeight : 34;
            histPage.SetCardHeight(histCard, Theme.CardPad * 2 + 30 + listH);
        }

        // Thumbnails are generated on a background thread; when one lands the
        // strip is rebuilt once. The set of already-requested paths keeps that
        // from becoming a rebuild loop when a file cannot be decoded.
        private readonly HashSet<string> thumbRequested =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // The filmstrip's tile size, which is also the size its thumbnails are
        // cached at. One constant so the two can never drift apart.
        private const int HistThumbW = 264;
        private const int HistThumbH = 148;

        private void RequestMissingThumbs(List<string> timeline)
        {
            // Only what the strip actually draws. The timeline also contains the
            // whole forward stack, whose entries are never rendered (the strip is
            // five tiles, newest first), so generating thumbnails for all of them
            // wrote 264x148 PNGs to disk that no one would ever see.
            List<string> missing = new List<string>();
            if (timeline != null)
            {
                int n = Math.Min(5, timeline.Count);
                for (int r = 0; r < n; r++)
                {
                    string p = timeline[timeline.Count - 1 - r];
                    if (thumbRequested.Contains(p)) continue;
                    if (ThumbCache.Exists(p, HistThumbW, HistThumbH)) continue;
                    thumbRequested.Add(p);
                    missing.Add(p);
                }
            }
            if (missing.Count == 0) return;

            Task.Run(delegate
            {
                foreach (string p in missing)
                {
                    try { ThumbCache.Generate(p, HistThumbW, HistThumbH); }
                    catch { }
                }
                // The strip and the overview preview both waited on these
                // tiles; repaint the tiles and let the preview sweep in.
                SafeUi(delegate { RebuildHistory(); RefreshNowCard(); });
            });
        }

        private void OnHistoryRowClicked()
        {
            if (histHi < 0) return;
            int row = histList.ClickedIndex;
            if (row < 0) return;
            JumpToTimeline(histHi - row);
        }

        // Walk the timeline to an arbitrary entry in one step. Going back
        // parks everything above the target on the forward stack (so "next"
        // still redo-restores it); going forward consumes that stack.
        private void JumpToTimeline(int target)
        {
            if (busy) { ReportBusy(); return; }
            List<string> t = Timeline();
            int cur = history.Count - 1;
            if (target < 0 || target >= t.Count || target == cur) return;
            string path = t[target];

            busy = true;
            string name = Path.GetFileName(path);
            ApplyNavigation(path, delegate (bool ok)
            {
                if (ok)
                {
                    if (target < cur)
                    {
                        // Walking back: the nearest departure has to
                        // end up on top of the stack, so push from
                        // the current end downwards.
                        for (int k = cur; k > target; k--) forward.Add(t[k]);
                        history.RemoveRange(target + 1, history.Count - (target + 1));
                    }
                    else
                    {
                        for (int k = cur + 1; k <= target; k++) history.Add(t[k]);
                        int drop = target - cur;
                        if (drop > 0 && forward.Count >= drop)
                            forward.RemoveRange(forward.Count - drop, drop);
                    }
                    sweepDir = target < cur ? -1 : 1;
                    historySweep = true;
                    RebuildHistory();
                    RefreshNowCard();
                    SetStatus(delegate { return Loc.F("status.current", name, lastTotal); });
                }
                else
                {
                    SetStatus(delegate { return Loc.F("status.applyfail", name); }, true);
                }
            });
        }

        // Step back to the wallpaper that was up before the current one.
        // Re-applies the file directly (no scan needed); each press walks one
        // step further back, and "next" afterwards redo-restores the departed
        // wallpaper. Once the forward stack is empty, "next" resumes normal
        // fresh picks.
        private void PrevWallpaper()
        {
            if (busy) { ReportBusy(); return; }
            if (history.Count < 2)
            {
                SetStatus(delegate { return Loc.T("status.noprev"); }, true);
                return;
            }

            // busy stays set until the UI-thread callback finishes (the
            // history pop and status update), so two quick presses can never
            // read the same pre-pop state twice.
            busy = true;
            string target = history[history.Count - 2];
            string name = Path.GetFileName(target);
            ApplyNavigation(target, delegate (bool ok)
            {
                if (ok)
                {
                    // Park the wallpaper we just stepped away from so a
                    // following "next" can return to it (redo).
                    string departed = history[history.Count - 1];
                    history.RemoveAt(history.Count - 1);   // drop the current entry
                    sweepDir = -1;
                    historySweep = true;
                    PushForward(departed);
                    RefreshNowCard();
                    Log.Write("previous: " + target);
                    string n5 = name;
                    SetStatus(delegate { return Loc.F("status.current.prev", n5); });
                }
                else
                {
                    string n6 = name;
                    SetStatus(delegate { return Loc.F("status.prevfail", n6); }, true);
                }
            });
        }

        // A one-shot message. It goes to the footer's notice slot rather than
        // into the status line, so what the user reads under the pages keeps
        // describing the app ("next switch: 22:40") and does not get replaced
        // for the rest of the session by whatever happened once.
        //
        // The caller knows whether this is a failure, so it says so. Severity
        // used to be inferred by substring-matching the finished text against a
        // list of words like "失败" / "failed" / "无法", which was wrong in both
        // directions: status.novalidfolder ("请先添加至少一个有效的图片文件夹")
        // matches none of them and was painted in the OK green, reading like a
        // success, while any localised message that happened to contain one of
        // the words was flagged as an error.
        private void SetStatus(string line)
        {
            SetStatus(line, false);
        }

        private void SetStatus(string line, bool isError)
        {
            if (string.IsNullOrEmpty(line)) return;
            ShowNotice(line, isError);
        }

        private void SetStatus(Func<string> render)
        {
            SetStatus(render, false);
        }

        private void SetStatus(Func<string> render, bool isError)
        {
            if (render == null) return;
            SetStatus(render() ?? "", isError);
        }

        // A message that is not the status: "no pictures in any folder",
        // "that hotkey is taken". It gets its own slot in the footer and
        // clears itself, so the line that carries the current wallpaper is
        // never overwritten by something that happened once.
        private void ShowNotice(string text, bool isError)
        {
            if (footer == null || string.IsNullOrEmpty(text)) return;
            footer.Notice = text;
            footer.NoticeIsError = isError;
            // The handle (and with it OnHandleCreated -> ApplyHotkey) can be
            // created halfway through BuildUi, before the notice timer exists.
            // A hotkey that is already taken must not crash the constructor.
            if (noticeTimer != null)
            {
                noticeTimer.Stop();
                noticeTimer.Start();
            }
        }

        private void ClearNotice()
        {
            if (noticeTimer != null) noticeTimer.Stop();
            if (footer == null) return;
            footer.Notice = "";
            // The status line was never replaced, so it only has to be redrawn
            // once the notice stops taking the space next to it.
            RenderStatus();
        }

        private void RenderStatus()
        {
            if (footer == null) return;

            string first = NextSwitchText();

            footer.MainText = first;
            footer.SubText = SubStatusText();
            footer.Healthy = rotateTimer != null && rotateTimer.Enabled;
            footer.Dirty = dirty;
            RefreshNowCard();

            // The rail follows the same state. It used to set `Rotating` here
            // on its own, without the caption that goes with it, so the card
            // could show a countdown under the paused caption.
            SyncRailState();
        }

        // The moment the next automatic switch fires. A 24h interval shows
        // tomorrow's time - that is genuinely when it fires. A bare "21:00"
        // reads as "now" when the clock says 21:00, so a target that is not
        // today carries its day with it.
        private string CountdownText()
        {
            DateTime at = nextSwitchAt == DateTime.MinValue
                ? DateTime.Now + TimeSpan.FromMilliseconds(rotateTimer.Interval)
                : nextSwitchAt;
            return DayPrefix(at) + at.ToString("HH:mm");
        }

        // "明天 " /  "tomorrow " / "明日 " when the target lands on another
        // day, "" while it is still today. Compared on dates, not on a
        // 24-hour delta, so a switch at 23:50 with a 20-minute interval does
        // not get tagged as tomorrow.
        private static string DayPrefix(DateTime at)
        {
            int days = (at.Date - DateTime.Now.Date).Days;
            if (days <= 0) return "";
            if (days == 1) return Loc.T("time.tomorrow") + " ";
            if (days == 2) return Loc.T("time.dayafter") + " ";
            return Loc.F("time.indays", days) + " ";
        }

        // One-second pulse: move the rail's big clock and the status line's
        // "next switch" readout towards the fixed target time.
        private void RefreshCountdown()
        {
            if (rail != null && rotateTimer != null && rotateTimer.Enabled)
            {
                rail.Countdown = CountdownText();
            }
            // Ungated: the footer also has to be able to say "rotation paused"
            // and to move from "22:40" to "tomorrow 22:40" while paused.
            if (footer != null && footer.Notice.Length == 0)
            {
                footer.MainText = NextSwitchText();
            }
        }

        // The second run in the status bar: which pool is being rotated.
        private string SubStatusText()
        {
            if (Config.ManualPicked.Count > 0) return Loc.F("sb.manual", Config.ManualPicked.Count);
            return Loc.T("sb.all");
        }

        // Re-render both lines, so the first one follows the current language.
        private void RefreshStatusLine()
        {
            RenderStatus();
        }

        // The badge beside 手动挑选壁纸. Manual mode has no switch of its own -
        // it is on exactly when at least one wallpaper is checked - so this is
        // the only place on the page that states the current state. Accent ink
        // when on, muted when off; re-run on language and theme changes.
        private void RefreshManualBadge()
        {
            if (lblManualBadge == null) return;
            int n = Config.ManualPicked.Count;
            lblManualBadge.Text = n > 0
                ? Loc.F("src.manual.badge.on", n)
                : Loc.T("src.manual.badge.off");
            lblManualBadge.Ink = n > 0 ? Theme.AccentText : Theme.MutedStrong;
            lblManualBadge.Invalidate();
        }

        // The focused key cap swallows this: Ctrl+9 has to be bindable
        // without also switching the wallpaper while it is being bound.
        private bool SuppressHotkeys
        {
            get { return KeyCapButton.AnyCapturing; }
        }

        private string NextSwitchText()
        {
            // rotateTimer is created after BuildUi/BuildTray, and ApplyTexts
            // runs inside BuildTray, so it can still be null here.
            if (rotateTimer != null && rotateTimer.Enabled)
            {
                DateTime at = nextSwitchAt == DateTime.MinValue
                    ? DateTime.Now + TimeSpan.FromMilliseconds(rotateTimer.Interval)
                    : nextSwitchAt;
                // Seconds tick every frame and would make the status bar the
                // loudest thing on screen; the rail's big clock is the one
                // that counts down. Same day prefix as the rail, so a 24h
                // interval does not read as "right now".
                return Loc.F("status.nextswitch", DayPrefix(at) + at.ToString("HH:mm"));
            }
            return Loc.T("status.paused");
        }

        private void SafeUi(Action a)
        {
            if (IsDisposed || Disposing) return;
            try
            {
                if (InvokeRequired) Invoke(a);
                else a();
            }
            catch
            {
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing && !reallyExit)
            {
                e.Cancel = true;
                Hide();
                if (!trayNotified)
                {
                    trayNotified = true;
                    NotifyBalloon(2000, "WallpaperChanger",
                        Loc.T("balloon.stillrunning"), ToolTipIcon.Info);
                }
                return;
            }
            // Closing for real: remember the window size the user settled on
            // so the next launch reopens the same way.
            CaptureWindowSize();
            Config.Save();
            base.OnFormClosing(e);
        }

        // Physical-pixel floor for the window.
        //
        // Theme.WindowMinW/H are already expressed in the same unit as
        // Theme.WindowW/H (WindowMinW == WindowW == 980), and those two are used
        // raw as the initial Size, so the floor must be used raw as well.
        // Scaling it by DPI while the design size was not made the floor LARGER
        // than the intended window at any scaling above 100%: at 150% the window
        // grew to 1470x930 instead of 980x668 and the overview card stretched
        // with it.
        private Size ScaledMinimumSize()
        {
            return new Size(Theme.WindowMinW, Theme.WindowMinH);
        }

        // Persist the size in 96-DPI logical units. The raw pixels of a 150%
        // monitor would reopen far too large on a 100% one. A maximised or
        // minimised window is not a size the user chose, so it is ignored and
        // the previously stored one survives.
        private void CaptureWindowSize()
        {
            if (WindowState != FormWindowState.Normal) return;
            int dpi = DeviceDpi > 0 ? DeviceDpi : 96;
            int w = (int)Math.Round(Width * 96.0 / dpi);
            int h = (int)Math.Round(Height * 96.0 / dpi);
            if (w <= 0 || h <= 0) return;
            // Only remember a size the user actually settled on. When the screen
            // was too small the window got clamped to the work area (see
            // ApplySavedWindowSize), and storing that clamp treated the limit of
            // a small monitor as a preference: run once on a 1366x768 laptop and
            // the window came back undersized on a 1920x1080 screen too, with no
            // way to undo it (the window is not resizable and has no "reset
            // size" command).
            Rectangle wa = Screen.FromControl(this).WorkingArea;
            int designH = (int)Math.Round(Theme.WindowH * dpi / 96.0);
            int designW = (int)Math.Round(Theme.WindowW * dpi / 96.0);
            if (designH > wa.Height || designW > wa.Width) return;
            // The window cannot be resized (CreateParams strips WS_THICKFRAME),
            // so the only size it can legitimately have is the design size scaled
            // by the current DPI. A value well away from that is a transient
            // reading - DeviceDpi and the window's real pixels were sampled at
            // different moments during a DPI migration - and storing it poisoned
            // the config: one such run wrote window_size=1470x930 into an ini
            // whose design size is 980x668, and from then on every launch opened
            // a window 1.5x as wide as the design, on every monitor. Keep the
            // previous value instead of a reading that cannot be real.
            if (Math.Abs(w - Theme.WindowW) > Theme.WindowW / 20) return;
            if (Math.Abs(h - Theme.WindowH) > Theme.WindowH / 20) return;
            Config.WindowWidth = w;
            Config.WindowHeight = h;
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            ApplySavedWindowSize();
            if (bar != null) bar.SyncWindowState(WindowState);
            LayoutChrome();
        }

        // Runs after the handle exists, so the auto-scaled Size is already in
        // physical pixels and DeviceDpi is known. Clamping against the work
        // area matters because the window can be taller than the design and a
        // config copied from a 4K machine would otherwise open off screen.
        private void ApplySavedWindowSize()
        {
            if (Config.WindowWidth <= 0 || Config.WindowHeight <= 0) return;
            double s = (DeviceDpi > 0 ? DeviceDpi : 96) / 96.0;
            int w = Math.Max(Theme.WindowMinW, Config.WindowWidth);
            int h = Math.Max(Theme.WindowMinH, Config.WindowHeight);
            Size wanted = new Size((int)Math.Round(w * s), (int)Math.Round(h * s));
            Rectangle wa = Screen.FromControl(this).WorkingArea;
            wanted.Width = Math.Max(Theme.WindowMinW, Math.Min(wanted.Width, wa.Width));
            wanted.Height = Math.Max(Theme.WindowMinH, Math.Min(wanted.Height, wa.Height));
            if (wanted == Size) return;
            Size = wanted;
            if (StartPosition == FormStartPosition.CenterScreen) CenterToScreen();
        }

        // Everything that only makes sense once the window has a DPI.
        //
        // Runs on handle creation AND on every DPI change: moving the window to
        // a monitor with different scaling sends WM_DPICHANGED, and without this
        // the window kept its 96-DPI size while the self-painted controls
        // redrew at the new scale - text ended up drawn at the old size on top
        // of boxes laid out at the new one, which is the overlapping mess in
        // the "dragged it to the 4K screen" screenshot.
        private void SyncToCurrentDpi()
        {
            int dpi = DeviceDpi > 0 ? DeviceDpi : 96;

            // The form's Font is what every control that does not paint itself
            // inherits. It was built once, in the constructor, from a hardcoded
            // 9pt - so it stayed 9pt physical and shrank relative to the layout
            // at 150%. Rebuild it from the live DPI, and drop the font cache so
            // the self-painted controls pick the new size up too.
            Theme.ClearFontCache();
            float pt = 9f * dpi / 96f;
            Font = new Font(UiFontFamily, pt, FontStyle.Regular, GraphicsUnit.Point);

            // Same reason: the window is a fixed design size whose physical
            // pixels depend on the DPI it is on.
            Size wanted = new Size(
                (int)Math.Round(Theme.WindowW * dpi / 96.0),
                (int)Math.Round(Theme.WindowH * dpi / 96.0));
            Rectangle wa = Screen.FromControl(this).WorkingArea;
            wanted.Width = Math.Min(wanted.Width, wa.Width);
            wanted.Height = Math.Min(wanted.Height, wa.Height);
            if (Size != wanted) Size = wanted;
            MinimumSize = ScaledMinimumSize();

            LayoutChrome();
            if (bar != null) bar.SyncWindowState(WindowState);
            Invalidate(true);

            // The cards laid themselves out while WM_DPICHANGED was still being
            // dispatched, when a child control could still report the previous
            // DeviceDpi: their fixed placements were scaled by the old factor
            // while the fonts had already been rebuilt for the new one, which
            // clipped labels on the 150% monitor. Run the sizing once more after
            // the window has settled. Deferred on purpose - a synchronous pass
            // still reads the stale DPI.
            if (!IsHandleCreated) return;
            BeginInvoke(new Action(delegate
            {
                if (IsDisposed || !IsHandleCreated) return;
                // Only the page on screen. Laying out a hidden page collapses
                // its cards: ContentHeight skips children whose Control.Visible
                // is false, and a hidden page makes every child report false, so
                // the source list card shrank back to its 80px design height with
                // the list cut out. Each page gets its pass from ShowPage once it
                // becomes visible instead.
                for (int i = 0; i < pages.Count; i++)
                {
                    if (pages[i].Visible) pages[i].RefreshLayout();
                }
                LayoutChrome();
            }));
        }

        private static string UiFontFamily
        {
            get { return Theme.UiFontFamilyName; }
        }

        // WM_DPICHANGED: the window moved to a monitor with other scaling.
        protected override void OnDpiChangedAfterParent(EventArgs e)
        {
            base.OnDpiChangedAfterParent(e);
            SyncToCurrentDpi();
            Log.Write("ui: dpi changed -> " + DeviceDpi + " client=" + ClientSize);
        }

        protected override void OnDpiChanged(DpiChangedEventArgs e)
        {
            base.OnDpiChanged(e);
            Log.Write("ui: WM_DPICHANGED " + e.DeviceDpiOld + " -> " + e.DeviceDpiNew);
            SyncToCurrentDpi();
        }

        // The handle is (re)created on show and on DPI changes - (re)register
        // the hotkey each time so it never goes stale.
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Log.Write("ui: dpi=" + DeviceDpi + " scale=" + (DeviceDpi / 96f).ToString("0.00")
                + " client=" + ClientSize.Width + "x" + ClientSize.Height);
            Theme.SetTitleBar(this);
            if (hotkeyManager != null) ApplyHotkey();
            try
            {
                // Rounded corners for the borderless frame; older Windows
                // simply ignores this.
                int round = DWMWCP_ROUND;
                DwmSetWindowAttribute(Handle, DWMWA_WINDOW_CORNER_PREFERENCE,
                    ref round, sizeof(int));
            }
            catch
            {
            }
            ApplyFrameBorderColor();
            UpdateMaximizedBounds();
            // Font, window size and chrome all follow the DPI the window landed
            // on. OnHandleCreated knows it for the first time here.
            SyncToCurrentDpi();
        }

        // Windows 11 draws a 1px frame line around a borderless window - the
        // outline that reads as "程序四周的黑边框/白边". DWMWA_BORDER_COLOR is
        // asked for no border at all; the builds that ignore the sentinel fall
        // back to painting the line in the theme's own background, which is
        // invisible against the window either way.
        private const int DWMWA_COLOR_NONE = unchecked((int)0xFFFFFFFE);

        private void ApplyFrameBorderColor()
        {
            try
            {
                int none = DWMWA_COLOR_NONE;
                DwmSetWindowAttribute(Handle, DWMWA_BORDER_COLOR, ref none, sizeof(int));
            }
            catch
            {
                try
                {
                    int rgb = Theme.FormBack.R | (Theme.FormBack.G << 8) | (Theme.FormBack.B << 16);
                    DwmSetWindowAttribute(Handle, DWMWA_BORDER_COLOR, ref rgb, sizeof(int));
                }
                catch
                {
                }
            }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            // The middle caption button shows a restore glyph once the window is
            // maximised, which is what every Windows title bar does.
            if (bar != null) bar.SyncWindowState(WindowState);
            // Belt and braces: nothing in the UI can request maximise any more
            // (no button, no WS_MAXIMIZEBOX, no snap), but a programmatic
            // WindowState=Maximized would still go through. Assigning Normal
            // from inside OnResize re-enters the same state the setter is
            // still holding, so queue it: the very next message-loop turn
            // restores the window.
            if (WindowState == FormWindowState.Maximized && !unmaximizeQueued)
            {
                unmaximizeQueued = true;
                BeginInvoke(new Action(delegate
                {
                    unmaximizeQueued = false;
                    if (WindowState == FormWindowState.Maximized)
                    {
                        WindowState = FormWindowState.Normal;
                        LayoutChrome();
                    }
                }));
            }
            // The chrome is laid out against the REAL client rectangle
            // (GetClientRect), which WinForms' ClientSize misreports by the
            // hidden frame on every resize - so re-derive it every time.
            LayoutChrome();

            if (WindowState == FormWindowState.Normal)
            {
                normalBounds = Bounds;
                // A borderless window owns its own maximised rectangle, so it
                // has to be re-derived from the monitor the window is actually
                // on. Left stale, pressing maximise throws the window back onto
                // the monitor it used to be on, which looks exactly like the
                // window disappearing.
                UpdateMaximizedBounds();
            }
            else if (WindowState == FormWindowState.Maximized)
            {
                KeepMaximizedOnScreen();
                // The client area just changed size behind WinForms' back
                // (WM_NCCALCSIZE answers 0), so ask for a full repaint instead
                // of trusting whatever happens to be on the surface.
                Invalidate(true);
            }

            if (lastState != WindowState)
            {
                lastState = WindowState;
                Log.Write("window: state=" + WindowState + " bounds=" + Bounds
                    + " dpi=" + DeviceDpi);
            }
        }

        protected override void OnLocationChanged(EventArgs e)
        {
            base.OnLocationChanged(e);
            if (WindowState != FormWindowState.Normal) return;
            normalBounds = Bounds;
            UpdateMaximizedBounds();
        }

        // With WM_NCCALCSIZE answering 0 the client area equals the window
        // rect, so a maximised window has to be pinned to the work area or
        // the frame inflation would push the content off screen.
        private void UpdateMaximizedBounds()
        {
            Screen s = Screen.FromControl(this);
            MaximizedBounds = s.WorkingArea;
        }

        // Last line of defence for "pressing maximise made the window go away".
        // If the maximised rectangle did not land on the monitor the window came
        // from, put it there: a maximised window parked off screen is
        // indistinguishable from a crash to the person using it.
        private void KeepMaximizedOnScreen()
        {
            Rectangle anchor = normalBounds.Width > 0 ? normalBounds : RestoreBounds;
            if (anchor.Width <= 0 || anchor.Height <= 0) return;
            Rectangle want = Screen.FromRectangle(anchor).WorkingArea;

            RECT r;
            if (!GetWindowRect(Handle, out r)) return;
            Rectangle got = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
            if (got == want) return;

            Log.Write("window: maximised to " + got + ", wanted " + want + " - correcting");
            MaximizedBounds = want;
            SetWindowPos(Handle, IntPtr.Zero, want.Left, want.Top, want.Width, want.Height,
                SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED | SWP_NOCOPYBITS);
        }

        [System.Runtime.InteropServices.StructLayout(
            System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        private const int SWP_NOZORDER = 0x0004;
        private const int SWP_NOACTIVATE = 0x0010;
        private const int SWP_NOCOPYBITS = 0x0100;
        private const int SWP_FRAMECHANGED = 0x0020;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hwnd, out RECT r);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr hwnd, out RECT r);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after,
            int x, int y, int cx, int cy, int flags);

        private int ResizeBorder
        {
            get { return (int)Math.Round(6.0 * DeviceDpi / 96.0); }
        }

        // NO WS_THICKFRAME. That was the source of the border the user kept
        // reporting: while the frame style is alive Windows draws a classic
        // non-client border around the window - measured at 5px on the top,
        // left and right edges, starting 2px in (outer highlight, white line,
        // then #B4B4B4) - and DWMWA_BORDER_COLOR does not suppress it on every
        // build. Dropping the frame style removes the non-client area
        // altogether, so there is nothing left to draw one.
        //
        // The trade is the resize edges, which this window does not need: the
        // layout is a fixed 980x668 design with a fixed-coordinate body. The
        // window that does benefit from being resized - the wallpaper picker -
        // is its own Sizable dialog and is unaffected.
        //
        // WS_MINIMIZEBOX stays: the title bar's own minimise button is wired to
        // WindowState, and that flag keeps the taskbar/Alt+Tab behaviour of a
        // minimisable window. WS_MAXIMIZEBOX is cleared so the window menu,
        // snap-to-top and any WM_SYSCOMMAND path agree with the missing button;
        // OnResize still un-maximises as a backstop.
        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.Style |= WS_MINIMIZEBOX;
                cp.Style &= ~(WS_MAXIMIZEBOX | WS_THICKFRAME);
                return cp;
            }
        }

        // System-wide hotkeys arrive as WM_HOTKEY regardless of focus.
        protected override void WndProc(ref Message m)
        {
            // The borderless frame needs these answered before anything else
            // looks at the message.
            HandleNcMessages(ref m);
            if (m.Msg == WM_NCCALCSIZE || m.Msg == WM_NCHITTEST) return;

            base.WndProc(ref m);
            if (hotkeyManager == null) return;
            // While a key cap is waiting for a combination, Ctrl+digit must
            // not also fire the wallpaper switch it is being bound away from.
            if (SuppressHotkeys) return;
            HotkeyAction action = hotkeyManager.Identify((uint)m.Msg, m.WParam);
            if (action == HotkeyAction.Next)
            {
                Log.Write("hotkey: next");
                NextWallpaper();
            }
            else if (action == HotkeyAction.Prev)
            {
                Log.Write("hotkey: prev");
                PrevWallpaper();
            }
        }

        // ---- borderless frame ----------------------------------------------

        // An inactive borderless window asks for its frame to be redrawn when
        // it is activated or deactivated, and with the title bar gone the
        // repaint is what the user sees as a strip along the edges. Both
        // WM_NCACTIVATE and WM_NCPAINT are answered in HandleNcMessages below.
        private const int WM_NCCALCSIZE = 0x0083;
        private const int WM_NCHITTEST = 0x0084;
        // Activation and non-client painting. The window no longer carries
        // WS_THICKFRAME (see CreateParams), so there should be no non-client
        // area at all; these handlers stay as belt and braces for the states
        // where Windows still asks - activation changes are the classic case,
        // and a frame painted there lands on top of our own pixels because
        // WM_NCCALCSIZE answers 0.
        private const int WM_NCACTIVATE = 0x0086;
        private const int WM_NCPAINT = 0x0085;
        private const int WM_SETTEXT = 0x000C;
        private const int WM_ACTIVATE = 0x0006;
        private const int WS_THICKFRAME = 0x00040000;
        private const int WS_MINIMIZEBOX = 0x00020000;
        private const int WS_MAXIMIZEBOX = 0x00010000;

        private const int HTCLIENT = 1;
        private const int HTLEFT = 10;
        private const int HTRIGHT = 11;
        private const int HTTOP = 12;
        private const int HTTOPLEFT = 13;
        private const int HTTOPRIGHT = 14;
        private const int HTBOTTOM = 15;
        private const int HTBOTTOMLEFT = 16;
        private const int HTBOTTOMRIGHT = 17;

        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const int DWMWA_BORDER_COLOR = 34;
        private const int DWMWCP_ROUND = 2;

        [System.Runtime.InteropServices.DllImport("dwmapi.dll", PreserveSig = false)]
        private static extern void DwmSetWindowAttribute(IntPtr hwnd, uint attr,
            ref int value, uint size);

        // Answer 0 so the client area covers the entire window; then hand the
        // outer few pixels back as resize borders, because the child controls
        // cover the whole client area and would otherwise eat the drag.
        private void HandleNcMessages(ref Message m)
        {
            if (m.Msg == WM_NCCALCSIZE && m.WParam != IntPtr.Zero)
            {
                m.Result = IntPtr.Zero;
                return;
            }
            // Let the form run its own activation bookkeeping, then claim the
            // message so the default handler cannot paint a non-client frame
            // over the client area. Returning 1 means "already handled".
            if (m.Msg == WM_NCACTIVATE)
            {
                base.WndProc(ref m);
                m.Result = new IntPtr(1);
                return;
            }
            // Nothing may be painted in the non-client area: every pixel of
            // this window belongs to a child control.
            if (m.Msg == WM_NCPAINT)
            {
                m.Result = IntPtr.Zero;
                return;
            }
            if (m.Msg == WM_NCHITTEST)
            {
                // No resize borders any more (the window has no frame style,
                // so Windows would not honour them anyway). Only the title
                // bar's own drag area matters, and TitleBar answers that with
                // WM_NCLBUTTONDOWN/HTCAPTION itself.
                base.WndProc(ref m);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Motion.Forget(this);
                if (hotkeyManager != null) hotkeyManager.Dispose();
                if (notifyIcon != null) notifyIcon.Dispose();
                // All three timers, not just the rotation one: uiTick and
                // noticeTimer hold `this` through their anonymous delegates, so
                // an undisposed one keeps firing into already-disposed controls
                // (ObjectDisposedException, swallowed into the log).
                if (rotateTimer != null) { rotateTimer.Stop(); rotateTimer.Dispose(); }
                if (uiTick != null) { uiTick.Stop(); uiTick.Dispose(); }
                if (noticeTimer != null) { noticeTimer.Stop(); noticeTimer.Dispose(); }
                if (trayMenu != null) trayMenu.Dispose();
                if (updateCts != null)
                {
                    try { updateCts.Cancel(); updateCts.Dispose(); } catch { }
                    updateCts = null;
                }
            }
            base.Dispose(disposing);
        }

        // ---- test hooks (diagnostics only) ---------------------------------
        //
        // A language switch is the one UI behaviour a screenshot cannot check:
        // the window is built in one language and switched afterwards, while
        // /dpiwindow only ever photographs a freshly built window - which is
        // exactly why page headers kept shipping in the wrong language. These
        // hooks let /langtest drive the real switch path (ChangeLanguage, the
        // same call the drop-down makes) and read the strings back.

        internal void Test_SwitchLanguage(string lang)
        {
            ChangeLanguage(lang);
        }

        // /langtest: the manual-mode badge beside 手动挑选壁纸. It has to follow
        // both the checked set and the language, and a screenshot can only ever
        // show one of those four combinations.
        internal string Test_ManualBadgeText
        {
            get { return lblManualBadge == null ? "<no badge>" : lblManualBadge.Text; }
        }

        internal void Test_SetManualPicked(int n)
        {
            Config.ManualPicked = new List<string>();
            for (int i = 0; i < n; i++) Config.ManualPicked.Add("badge-test/" + i + ".jpg");
            RefreshManualBadge();
        }

        // /ordertest: which wallpaper this session resumed from. It is filled
        // by the constructor, so a built window is the only way to observe it -
        // which is exactly what the restart assertion has to cover.
        internal string Test_LastApplied { get { return lastApplied; } }

        // /ordertest: the record a successful apply leaves behind, without
        // actually applying one (that would change the live wallpaper).
        internal void Test_RememberApplied(string path)
        {
            RememberApplied(path);
        }

        internal int Test_PageCount { get { return pages.Count; } }
        internal int Test_CardCount { get { return cardTextRefs.Count; } }

        internal string Test_PageTitle(int page)
        {
            if (page < 0 || page >= pages.Count) return "<no page>";
            return pages[page].Head.Title;
        }

        internal string Test_PageNote(int page)
        {
            if (page < 0 || page >= pages.Count) return "<no page>";
            return pages[page].Head.Note;
        }

        internal string Test_CardTitleKey(int i)
        {
            if (i < 0 || i >= cardTextKeys.Count) return "<no card>";
            return cardTextKeys[i][0];
        }

        internal string Test_CardNoteKey(int i)
        {
            if (i < 0 || i >= cardTextKeys.Count) return "<no card>";
            return cardTextKeys[i][1];
        }

        internal string Test_CardTitle(int i)
        {
            if (i < 0 || i >= cardTextRefs.Count) return "<no card>";
            return cardTextRefs[i].Title;
        }

        internal string Test_CardNote(int i)
        {
            if (i < 0 || i >= cardTextRefs.Count) return "<no card>";
            return cardTextRefs[i].Note;
        }

        // /updatewindow: the update card sits at the bottom of the General page,
        // so a screenshot of it needs the page scrolled there. ScrollTo clamps
        // to the real maximum, so any large value means "the end".
        internal void Test_ScrollPageToBottom(int pageIndex)
        {
            if (pageIndex < 0 || pageIndex >= pages.Count) return;
            pages[pageIndex].ScrollTo(1000000);
        }

        // /updatewindow: drive the update card into a state so its layout can
        // be photographed without a network call or a real release. The fake
        // version is deliberately far ahead so every "new version" branch is
        // reachable.
        internal void Test_SetUpdateState(string state)
        {
            testForceInstalled = true;
            UpdateInfo fake = new UpdateInfo();
            fake.Version = "9.9.9";
            fake.Notes = "Test release notes.";
            fake.PageUrl = Updater.ReleasesUrl;
            fake.AssetName = Updater.CanonicalInstallerName(fake.Version);
            fake.AssetUrl = "https://github.com/tiny-andr/WallpaperChanger/releases/download/v9.9.9/" + fake.AssetName;
            fake.Sha256 = "sha256:" + new string('a', 64);
            fake.AssetSize = 66631520;
            pendingUpdate = fake;
            updateDone = 29000000;
            updateTotal = 66631520;
            updatePercent = 43;
            updateError = "";

            switch (state)
            {
                case "available":
                    updateState = UpdateState.Available;
                    break;
                case "portable":
                    testForceInstalled = false;
                    updateState = UpdateState.Available;
                    break;
                case "downloading":
                    updateState = UpdateState.Downloading;
                    break;
                case "failed":
                    updateState = UpdateState.Failed;
                    updateError = "HTTP 404";
                    break;
                case "uptodate":
                    pendingUpdate = null;
                    updateState = UpdateState.UpToDate;
                    break;
                default:
                    pendingUpdate = null;
                    updateState = UpdateState.Idle;
                    break;
            }
            RenderUpdateCard();
        }

        // ---- /startuptest: autostart launch-mode row ------------------------
        internal bool Test_AutoStartChecked { get { return swAutoStart.Checked; } }
        internal bool Test_StartTrayChecked { get { return swStartTray.Checked; } }
        internal bool Test_StartTrayEnabled { get { return swStartTray.Enabled; } }
        internal bool Test_StartTrayTextsEnabled
        {
            get { return lblStartTrayTitle.Enabled && lblStartTrayNote.Enabled; }
        }
        internal string Test_StartTrayTitle { get { return lblStartTrayTitle.Text; } }
        internal string Test_StartTrayNote { get { return lblStartTrayNote.Text; } }

        // Drive the same CheckedChanged handlers a click on each switch fires.
        internal void Test_SetAutoStart(bool on) { swAutoStart.Checked = on; }
        internal void Test_SetStartTray(bool on) { swStartTray.Checked = on; }

        // /dpiwindow preview only: paint both switches in a chosen state
        // without running their handlers, so a screenshot can show the row
        // enabled alongside the greyed default. Nothing is saved or written.
        internal void Test_PreviewStartupSwitches(bool autoStartOn, bool minimizeOn)
        {
            bool prev = loadingUi;
            loadingUi = true;
            try
            {
                swAutoStart.Checked = autoStartOn;
                swStartTray.Checked = minimizeOn;
                SyncStartTrayEnabled();
            }
            finally
            {
                loadingUi = prev;
            }
        }

        // ---- /pausetest: persisted rotation pause --------------------------
        // The real timer state, the tray caption and the rail state, read back
        // from a form whose constructor ran the normal load-and-resume path.
        internal bool Test_Rotating { get { return rotateTimer != null && rotateTimer.Enabled; } }
        internal string Test_PauseMenuText { get { return miPause == null ? "<no pause item>" : miPause.Text; } }
        internal bool Test_RailRotating { get { return rail != null && rail.Rotating; } }

        // Drive the same handler a click on the rail card or tray item fires.
        internal void Test_TogglePause() { TogglePause(); }
    }
}
