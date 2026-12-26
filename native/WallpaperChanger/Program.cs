using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace WallpaperChanger
{
    public static class Program
    {
        // Named event the running copy listens on, so a second launch can ask it
        // to come to the front (it may be sitting in the tray with no window).
        private const string ShowEventName = @"Local\WallpaperChanger_ShowWindow";

        // Set for the slash switches that are not part of the product's own
        // interface. A diagnostic run builds the real window and reads whatever
        // ini happens to sit next to the exe, so it must not touch machine-wide
        // state: on 2026-10-17 /flowtest and /ordertest each repointed the
        // user's autostart shortcut at the test build, because that ini said
        // auto_start=1 (see MainForm's SetAutoStart call).
        internal static bool DiagnosticRun;

        // Set only when args[0] is --test-mode. TestHost clears it on the way
        // out; production code paths branch on this at the few side-effect
        // boundaries (tray icon, autostart, hotkeys, thumbnails).
        internal static bool TestMode;

        // This is a WinExe, which does not own a console: Console.WriteLine goes
        // to an invalid handle and every assert the diagnostic switches print is
        // silently discarded, leaving only an exit code. Attaching to the parent
        // console (when one exists - it does exactly when someone ran the switch
        // from a shell) makes those messages visible where they were written to
        // be seen.
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AttachConsole(int processId);

        private const int ATTACH_PARENT_PROCESS = -1;

        private static void AttachParentConsoleIfAny()
        {
            try
            {
                if (!AttachConsole(ATTACH_PARENT_PROCESS)) return;
                // Re-open the standard streams against the console we just joined;
                // the ones set up by the WinExe subsystem point at nothing.
                StreamWriter w = new StreamWriter(Console.OpenStandardOutput());
                w.AutoFlush = true;
                Console.SetOut(w);
                StreamWriter e = new StreamWriter(Console.OpenStandardError());
                e.AutoFlush = true;
                Console.SetError(e);
            }
            catch
            {
            }
        }

        private static bool IsDiagnosticRun(string[] args)
        {
            if (args == null || args.Length == 0) return false;
            string a = args[0];
            if (a.Equals("/tray", StringComparison.OrdinalIgnoreCase)) return false;
            if (a.Equals("/minimized", StringComparison.OrdinalIgnoreCase)) return false;
            if (a.Equals("/apply", StringComparison.OrdinalIgnoreCase)) return false;
            if (a.Equals("/current", StringComparison.OrdinalIgnoreCase)) return false;
            return a.StartsWith("/", StringComparison.Ordinal) || a.StartsWith("-", StringComparison.Ordinal);
        }

        // A diagnostic run must not touch the live installation: the window-class
        // switches all build a real MainForm, and its constructor reads the ini,
        // rewrites it with SaveFromUi(), and - when the source list is non-empty
        // and the current wallpaper is not in it - switches the user's wallpaper
        // for real. Main calls this once before Config.Load for EVERY diagnostic
        // switch; individual switches are not trusted to remember. It is
        // idempotent so switches that then set up a more specific temp dir keep
        // working. /apply is not a diagnostic (IsDiagnosticRun excludes it) and
        // keeps using the live settings it was asked to apply.
        internal static void BeginDiagnosticSandbox()
        {
            if (sandboxDir != null) return;
            try
            {
                string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                    "wc-diag-" + System.Diagnostics.Process.GetCurrentProcess().Id);
                System.IO.Directory.CreateDirectory(dir);
                AppPaths.DataDirOverride = dir;
                sandboxDir = dir;
                // The constructor's "the current wallpaper is not one of mine, so
                // switch immediately" branch is driven by this list. Emptying it
                // is what stops a screenshot run from repainting the desktop.
                Config.Folders = new List<string>();
                Config.ManualPicked = new List<string>();
                Config.DisabledFolders = new List<string>();
                Config.AutoStart = false;
                Config.AutoStartMinimized = true;
                Config.CheckUpdates = false;
                // Restore the real data-dir choice for any cleanup Log.Write,
                // then remove the throwaway directory when the process exits.
                AppDomain.CurrentDomain.ProcessExit += delegate { EndDiagnosticSandbox(); };
                Log.Write("diag: sandbox " + dir);
            }
            catch (Exception ex)
            {
                Log.Write("diag: sandbox failed: " + ex.Message);
            }
        }

        private static string sandboxDir;

        internal static void EndDiagnosticSandbox()
        {
            if (sandboxDir == null) return;
            AppPaths.DataDirOverride = null;
            string dir = sandboxDir;
            sandboxDir = null;
            try
            {
                if (System.IO.Directory.Exists(dir)) System.IO.Directory.Delete(dir, true);
            }
            catch { }
        }

        [STAThread]
        public static void Main(string[] args)
        {
            // Out-of-process helpers for thumbnail decoding and shell-link
            // checks. Dispatched before anything else so the child only pays
            // for the codec / shell DLLs it needs and exits when done.
            if (args != null && args.Length > 0)
            {
                if (args[0].Equals("/thumb", StringComparison.OrdinalIgnoreCase))
                {
                    Environment.Exit(ThumbCache.RunHelper(args));
                    return;
                }
                if (args[0].Equals("/lnkcheck", StringComparison.OrdinalIgnoreCase)
                    || args[0].Equals("/lnkset", StringComparison.OrdinalIgnoreCase))
                {
                    Environment.Exit(AutoStartHelper.RunHelper(args));
                    return;
                }
            }

            // Out-of-process folder picker helper: must be dispatched before
            // Config.Load / Loc.Init / the single-instance mutex / visual styles.
            // It runs in a short-lived child so the shell's dialog DLLs never
            // load into the long-lived tray process.
            if (args != null && args.Length > 0
                && args[0].Equals("/pickfolder", StringComparison.OrdinalIgnoreCase))
            {
                try { Application.SetHighDpiMode(HighDpiMode.PerMonitorV2); } catch { }
                Environment.Exit(FolderBrowserDialog.RunHelper(args));
                return;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);

            // No text-entry fields exist in this UI (everything is custom drawn;
            // keyboard input is limited to shortcut/hotkey key codes). Disable IME
            // and TSF before any window is created; otherwise clicking the window
            // can load a third-party IME plus Direct2D/CoreMessaging (~8-20 MB
            // working set) into the tray process for the rest of its lifetime.
            try { Win32.ImmDisableIME(0xFFFFFFFFu); } catch { }
            try { Win32.ImmDisableTextFrameService(Win32.GetCurrentThreadId()); } catch { }

            // There was no global handler at all: an exception on the UI thread
            // ended the process and left nothing behind, which is exactly the
            // "it just closed by itself" report. Record it and keep running - a
            // tray app is still useful after one switch has gone wrong.
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate (object s, ThreadExceptionEventArgs e)
            {
                Log.Write("unhandled ui exception: " + e.Exception);
            };
            AppDomain.CurrentDomain.UnhandledException += delegate (object s, UnhandledExceptionEventArgs e)
            {
                Log.Write("unhandled exception: "
                    + (e.ExceptionObject == null ? "<null>" : e.ExceptionObject.ToString()));
            };

            // Explicit test host: dispatched before Config.Load / Loc.Init /
            // the single-instance mutex / MainForm, in its own sandbox. Without
            // --test-mode in args[0] nothing below changes.
            if (args != null && args.Length > 0
                && args[0].Equals("--test-mode", StringComparison.OrdinalIgnoreCase))
            {
                TestMode = true;
                Environment.Exit(TestHost.Run(args));
                return;
            }

            // Decide this before reading any config and isolate every slash
            // diagnostic here, at the single dispatch boundary. Individual
            // switches used to be trusted to call BeginDiagnosticSandbox:
            // /pickersort and /pickerwindow forgot, so the former rewrote the
            // live ini and the latter loaded the user's real folders/cache.
            DiagnosticRun = IsDiagnosticRun(args);
            if (DiagnosticRun)
            {
                BeginDiagnosticSandbox();
                AttachParentConsoleIfAny();
            }
            Config.Load();
            Loc.Init();

            // Silent apply mode:  WallpaperChanger.exe /apply [file-or-folder]
            // exit codes: 0 ok, 1 apply failed, 2 bad argument, 3 no images
            if (args.Length > 0 && args[0].Equals("/apply", StringComparison.OrdinalIgnoreCase))
            {
                string target = args.Length > 1 ? args[1] : null;
                Environment.Exit(RunSilentApply(target));
                return;
            }

            // Diagnostic:  WallpaperChanger.exe /current
            // Logs the current wallpaper path on every monitor, exit 0.
            if (args.Length > 0 && args[0].Equals("/current", StringComparison.OrdinalIgnoreCase))
            {
                List<string> cur = WallpaperEngine.GetCurrentWallpaperPaths();
                if (cur.Count == 0)
                {
                    Log.Write("current: <unavailable>");
                }
                else
                {
                    foreach (string p in cur) Log.Write("current: " + p);
                }
                Environment.Exit(0);
                return;
            }

            // Diagnostic:  WallpaperChanger.exe /layout [/page=N]
            // Opens the real window, writes the on-screen rectangle of every
            // named control to the log, then exits. UI regression scripts need
            // real coordinates to click, and hand-copied ones go stale as soon
            // as a card changes height.
            if (args.Length > 0 && args[0].Equals("/layout", StringComparison.OrdinalIgnoreCase))
            {
                int page = 0;
                foreach (string a in args)
                {
                    if (a.StartsWith("/page=", StringComparison.OrdinalIgnoreCase))
                    {
                        int.TryParse(a.Substring("/page=".Length), out page);
                    }
                }
                Environment.Exit(RunLayoutDump(page));
                return;
            }

            // Diagnostic:  WallpaperChanger.exe /ddtest
            if (args.Length > 0 && args[0].Equals("/ddtest", StringComparison.OrdinalIgnoreCase))
            {
                Environment.Exit(RunDropDownTest());
                return;
            }

            // Diagnostic:  WallpaperChanger.exe /probe
            if (args.Length > 0 && args[0].Equals("/probe", StringComparison.OrdinalIgnoreCase))
            {
                Environment.Exit(RunStateProbe());
                return;
            }

            // Diagnostic:  WallpaperChanger.exe /keytest
            if (args.Length > 0 && args[0].Equals("/keytest", StringComparison.OrdinalIgnoreCase))
            {
                Environment.Exit(RunKeyCapTest());
                return;
            }

            // Diagnostic:  WallpaperChanger.exe /previewtest <folder> [count]
            if (args.Length > 0 && args[0].Equals("/previewtest", StringComparison.OrdinalIgnoreCase))
            {
                string folder = args.Length > 1 ? args[1] : null;
                int count = 3;
                if (args.Length > 2) int.TryParse(args[2], out count);
                Environment.Exit(folder == null ? 2 : RunPreviewTest(folder, count));
                return;
            }

            // Diagnostic:  WallpaperChanger.exe /flowtest <folder> [count]
            if (args.Length > 0 && args[0].Equals("/flowtest", StringComparison.OrdinalIgnoreCase))
            {
                string folder = args.Length > 1 ? args[1] : null;
                int count = 3;
                if (args.Length > 2) int.TryParse(args[2], out count);
                Environment.Exit(folder == null ? 2 : RunFlowTest(folder, count));
                return;
            }

            // Diagnostic:  WallpaperChanger.exe /pickersort <0..5>
            // Exercises the sort setting through the same ini load/save the
            // picker uses, inside the diagnostic sandbox created before
            // dispatch: read what a fresh load sees, write the new value, then
            // re-read it as the next launch would. The live ini is never the
            // test subject.
            if (args.Length > 0 && args[0].Equals("/pickersort", StringComparison.OrdinalIgnoreCase))
            {
                int want = 0;
                if (args.Length > 1) int.TryParse(args[1], out want);

                Config.Load();
                Console.WriteLine("loaded        : sort=" + Config.PickerSort);

                ManualPickerForm probe = new ManualPickerForm(null);
                probe.Test_TriggerLoad();
                Console.WriteLine("picker shows  : index=" + probe.Test_SortComboIndex
                    + " of " + probe.Test_SortComboItemCount
                    + " (mode " + probe.Test_CurrentSort + ")");
                probe.Dispose();

                Config.PickerSort = want;
                Config.Save();
                Console.WriteLine("saved         : sort=" + want);

                Config.PickerSort = -777;
                Config.Load();
                Console.WriteLine("reloaded      : sort=" + Config.PickerSort);

                ManualPickerForm again = new ManualPickerForm(null);
                again.Test_TriggerLoad();
                int againIndex = again.Test_SortComboIndex;
                int againMode = again.Test_CurrentSort;
                Console.WriteLine("picker again  : index=" + againIndex
                    + " (mode " + againMode + ")");
                again.Dispose();

                // The drop-down must show what was saved, and the mode behind it
                // must agree, or the grid would draw in a different order than
                // the control claims.
                bool ok = Config.PickerSort == want && againMode == want && againIndex == want;
                Console.WriteLine(ok ? "ROUNDTRIP OK" : "ROUNDTRIP BAD");
                Environment.Exit(ok ? 0 : 1);
                return;
            }

            // Diagnostic:  WallpaperChanger.exe /pickerwindow <targetDpi> <pngPath>
            if (args.Length > 0 && args[0].Equals("/pickerwindow", StringComparison.OrdinalIgnoreCase))
            {
                int wantDpi = 144;
                if (args.Length > 1) int.TryParse(args[1], out wantDpi);
                string shot = args.Length > 2 ? args[2] : "pickerwindow.png";
                Environment.Exit(RunPickerWindow(wantDpi, shot));
                return;
            }

            // Diagnostic:  WallpaperChanger.exe /pickertest
            // Exercises the manual picker's sort orders against a folder whose
            // names, sizes and dates are built here, then asserts the exact
            // expected order for each of the six modes - including the
            // asynchronous path a size/date sort has to wait for. No window is
            // shown, so this runs headless.
            if (args.Length > 0 && args[0].Equals("/pickertest", StringComparison.OrdinalIgnoreCase))
            {
                Environment.Exit(RunPickerTest());
                return;
            }

            // Diagnostic:  WallpaperChanger.exe /ordertest
            // Assert, as data, the sequence the two time-based rotation modes
            // walk through - the one thing the log can only show after the fact.
            // Builds a throwaway folder, applies no wallpaper, opens no window.
            if (args.Length > 0 && args[0].Equals("/ordertest", StringComparison.OrdinalIgnoreCase))
            {
                Environment.Exit(RunOrderTest());
                return;
            }

            // Diagnostic:  WallpaperChanger.exe /cfgtest
            // The two bounds that keep a hostile or corrupt input from crashing
            // the app: the interval read back from the ini (it is multiplied by
            // 60000 into an int, so an unchecked value threw inside the timer
            // constructor and the app died before its window existed) and the
            // source-image size the thumbnail decoder may allocate for. Runs
            // headless against a throwaway config directory.
            if (args.Length > 0 && args[0].Equals("/cfgtest", StringComparison.OrdinalIgnoreCase))
            {
                Environment.Exit(RunConfigTest());
                return;
            }

            // Diagnostic:  WallpaperChanger.exe /startuptest
            // Headless assertions for the "start minimized to tray" option:
            // checked by default, greyed while Start with Windows is off, and
            // the Startup shortcut's arguments follow the switch. The shortcut
            // is written to a throwaway path, never the real Startup folder.
            if (args.Length > 0 && args[0].Equals("/startuptest", StringComparison.OrdinalIgnoreCase))
            {
                Environment.Exit(RunStartupTest());
                return;
            }

            // Diagnostic:  WallpaperChanger.exe /pausetest
            // Headless assertions that a user pause is written to the ini at
            // once and that a freshly constructed window stays paused instead of
            // restarting the timer on launch. No window is shown, no wallpaper
            // is applied, and the config lives in a throwaway directory.
            if (args.Length > 0 && args[0].Equals("/pausetest", StringComparison.OrdinalIgnoreCase))
            {
                Environment.Exit(RunPauseTest());
                return;
            }

            // Diagnostic:  WallpaperChanger.exe /foldertest
            // Exercises the folder picker's COM activation and vtable calls
            // without showing a dialog (no window, no focus stealing). Used to
            // verify the manual COM path under NativeAOT.
            if (args.Length > 0 && args[0].Equals("/foldertest", StringComparison.OrdinalIgnoreCase))
            {
                string detail;
                int[] r = FolderBrowserDialog.SelfTest(out detail);
                Console.WriteLine("RESULT foldertest pass=" + r[0] + " fail=" + r[1] + " " + detail);
                string helperDetail;
                int[] hr = FolderBrowserDialog.HelperSelfTest(out helperDetail);
                Console.WriteLine("HELPER foldertest pass=" + hr[0] + " fail=" + hr[1] + " " + helperDetail);
                Environment.Exit(r[1] == 0 && hr[1] == 0 ? 0 : 1);
                return;
            }

            // Diagnostic:  WallpaperChanger.exe /langtest
            // Builds the window in one language, switches through the other two
            // the way the language drop-down does, and reads every page header
            // and card caption back. No window is shown.
            if (args.Length > 0 && args[0].Equals("/langtest", StringComparison.OrdinalIgnoreCase))
            {
                Environment.Exit(RunLangTest());
                return;
            }

            // Diagnostic:  WallpaperChanger.exe /dpiwindow <targetDpi> <pngPath> [page] [light|dark] [seedFolder] [zh|en|ja]
            if (args.Length > 0 && args[0].Equals("/dpiwindow", StringComparison.OrdinalIgnoreCase))
            {
                int want = 144;
                if (args.Length > 1) int.TryParse(args[1], out want);
                string png = args.Length > 2 ? args[2] : "dpiwindow.png";
                // Optional page index: the window opens on Overview, and the
                // other pages are only laid out when they are shown, so a
                // screenshot of page 1 or 2 has to switch to it first.
                int page = -1;
                if (args.Length > 3) int.TryParse(args[3], out page);
                string themeArg = args.Length > 4 ? args[4] : "";
                // Optional folder of sample images: seeds the sandbox config
                // and the history strip so populated layouts can be
                // photographed without touching the real settings.
                string seed = args.Length > 5 ? args[5] : "";
                string langArg = args.Length > 6 ? args[6] : "";
                // Optional screenshot-only preview of the startup switches:
                // "on" (autostart on, tray option on and enabled) or "on-off"
                // (autostart on, tray option off). Omitted = normal sandbox
                // default, which leaves autostart off and the row greyed.
                string startupPreview = args.Length > 7 ? args[7] : "";
                Environment.Exit(RunDpiWindow(want, png, page, themeArg, seed, langArg, startupPreview));
                return;
            }

            // Diagnostic:  WallpaperChanger.exe /dpitest [targetDpi]
            if (args.Length > 0 && args[0].Equals("/dpitest", StringComparison.OrdinalIgnoreCase))
            {
                int want = 144;
                if (args.Length > 1) int.TryParse(args[1], out want);
                Environment.Exit(RunDpiTest(want));
                return;
            }

            // Diagnostic:  WallpaperChanger.exe /updatetest
            // Offline assertions for the updater plumbing: version comparison,
            // release JSON parsing, digest handling, mirror URL building. No
            // network, no window.
            if (args.Length > 0 && args[0].Equals("/updatetest", StringComparison.OrdinalIgnoreCase))
            {
                Environment.Exit(RunUpdateTest());
                return;
            }

            // Diagnostic:  WallpaperChanger.exe /wallverifytest
            // Headless truth table for "did the apply really work". No desktop
            // write: the real-shell check is exercised only by Apply itself.
            if (args.Length > 0 && args[0].Equals("/wallverifytest", StringComparison.OrdinalIgnoreCase))
            {
                Environment.Exit(RunWallpaperVerifyTest());
                return;
            }

            // Diagnostic:  WallpaperChanger.exe /updatecheck
            // Live query of the latest release, printing what the update card
            // would show (including the digest the asset is verified against).
            if (args.Length > 0 && args[0].Equals("/updatecheck", StringComparison.OrdinalIgnoreCase))
            {
                Environment.Exit(RunUpdateCheck());
                return;
            }

            // Diagnostic:  WallpaperChanger.exe /updatedownload [dir] [--keep]
            // Downloads the latest installer through the same direct+mirror
            // chain and verifies its SHA256. The config and the live wallpaper
            // are untouched; the file is deleted afterwards unless --keep.
            if (args.Length > 0 && args[0].Equals("/updatedownload", StringComparison.OrdinalIgnoreCase))
            {
                Environment.Exit(RunUpdateDownload(args));
                return;
            }

            // Diagnostic:  WallpaperChanger.exe /updatewindow <pngPath> [state]
            // Photographs the update card in a chosen state (idle / available /
            // portable / downloading / failed / uptodate) without any network
            // call, so its layout can be checked the way /dpiwindow checks the
            // rest of the window.
            if (args.Length > 0 && args[0].Equals("/updatewindow", StringComparison.OrdinalIgnoreCase))
            {
                string png = args.Length > 1 ? args[1] : "updatewindow.png";
                string state = args.Length > 2 ? args[2] : "available";
                string lang = args.Length > 3 ? args[3] : Loc.Zh;
                int dpi = 0;
                if (args.Length > 4) int.TryParse(args[4], out dpi);
                bool dark = args.Length > 5 && args[5].Equals("dark", StringComparison.OrdinalIgnoreCase);
                Environment.Exit(RunUpdateWindow(png, state, lang, dpi, dark));
                return;
            }

            // Started by the Startup shortcut: come up in the tray, no window.
            bool startInTray = false;
            foreach (string a in args)
            {
                if (a.Equals("/tray", StringComparison.OrdinalIgnoreCase)
                    || a.Equals("/minimized", StringComparison.OrdinalIgnoreCase))
                {
                    startInTray = true;
                }
            }

            // Single-instance guard. Ownership is the test, not createdNew:
            // new Mutex(false, ...) hands back an *unowned* mutex, so checking
            // createdNew let a second process take the free mutex and run a
            // second copy. Owning it here also keeps Mutex(true, ...) out of
            // the way, since that overload treats a mutex left behind by a
            // killed instance as "another copy is running" and exits at once.
            using (Mutex mutex = new Mutex(false, @"Local\WallpaperChanger_SingleInstance"))
            {
                bool acquired = false;
                try
                {
                    acquired = mutex.WaitOne(0);
                }
                catch (AbandonedMutexException)
                {
                    acquired = true;   // previous owner crashed; we own it now
                }

                if (!acquired)
                {
                    ActivateExisting();
                    return;
                }

                MainForm form = new MainForm(startInTray);
                ListenForShowRequests(form);
                Application.Run(form);
            }
        }

        // Wait on the named event in the background and surface the window when
        // another launch sets it. The thread is a background thread so it never
        // keeps the process alive on its own.
        private static void ListenForShowRequests(MainForm form)
        {
            try
            {
                IntPtr handle = form.Handle;   // created up front so BeginInvoke is valid
                if (handle == IntPtr.Zero) return;

                EventWaitHandle ev = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
                Thread t = new Thread(delegate ()
                {
                    while (true)
                    {
                        try
                        {
                            ev.WaitOne();
                            // The window can be gone for good; then the listener
                            // has nothing left to do.
                            if (form.IsDisposed || form.Disposing) return;
                            try
                            {
                                form.BeginInvoke(new Action(delegate { form.ShowFromTray(); }));
                            }
                            catch (InvalidOperationException)
                            {
                                // Handle not created yet, or it was recreated
                                // while this was in flight. One missed wake-up is
                                // not a reason to kill the listener forever: the
                                // old code returned from the loop here, and since
                                // the second instance's ev.Set() still succeeds
                                // (the kernel event outlives the dead thread), the
                                // Process/ShowWindow fallback never ran either -
                                // double-clicking the icon then did nothing at all
                                // until the app was restarted.
                                Log.Write("show: BeginInvoke failed, keeping listener alive");
                            }
                        }
                        catch (ObjectDisposedException)
                        {
                            return;   // the form was disposed mid-wait
                        }
                        catch (ThreadAbortException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            // Anything else is transient. Log it and keep waiting;
                            // a permanently silent listener is worse than a noisy
                            // log.
                            Log.Write("show: listener error: " + ex.GetType().Name + ": " + ex.Message);
                        }
                    }
                });
                t.IsBackground = true;
                t.Start();
            }
            catch
            {
            }
        }

        // Walk the live window and log where each control actually is, in
        // screen coordinates, so a UI script can click real pixels. Fields are
        // found by reflection over MainForm: the point is to report the
        // product's own controls, not a hand-maintained list that drifts.
        private static int RunLayoutDump(int page)
        {
            BeginDiagnosticSandbox();
            try
            {
                MainForm form = new MainForm();
                form.StartPosition = FormStartPosition.Manual;
                form.Location = new System.Drawing.Point(40, 40);
                form.Show();

                System.Reflection.MethodInfo showPage = typeof(MainForm).GetMethod("ShowPage",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                if (showPage != null) showPage.Invoke(form, new object[] { page });
                for (int i = 0; i < 30; i++)
                {
                    System.Windows.Forms.Application.DoEvents();
                    System.Threading.Thread.Sleep(20);
                }

                System.Drawing.Rectangle fr = form.RectangleToScreen(form.ClientRectangle);
                Log.Write("layout: {\"window\":\"" + fr.X + "," + fr.Y + "," + fr.Width + "," + fr.Height + "\"}");

                foreach (System.Reflection.FieldInfo fi in typeof(MainForm).GetFields(
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.NonPublic |
                    System.Reflection.BindingFlags.Public))
                {
                    System.Windows.Forms.Control c = fi.GetValue(form) as System.Windows.Forms.Control;
                    if (c == null) continue;
                    if (!c.IsHandleCreated) continue;
                    System.Drawing.Rectangle r = c.RectangleToScreen(c.ClientRectangle);
                    System.Drawing.Size cs = c.ClientSize;
                    System.Drawing.Rectangle b = c.Bounds;
                    Log.Write("layout: {\"name\":\"" + fi.Name + "\",\"type\":\"" + c.GetType().Name
                        + "\",\"rect\":\"" + r.X + "," + r.Y + "," + r.Width + "," + r.Height
                        + "\",\"visible\":" + (c.Visible ? "true" : "false")
                        + ",\"client\":\"" + cs.Width + "x" + cs.Height + "\""
                        + ",\"dock\":\"" + c.Dock + "\""
                        + ",\"parent\":\"" + (c.Parent == null ? "" : c.Parent.GetType().Name) + "\""
                        + ",\"bounds\":\"" + b.X + "," + b.Y + "," + b.Width + "," + b.Height + "\""
                        + "}");
                }
                form.Dispose();
                return 0;
            }
            catch (Exception ex)
            {
                Log.Write("layout error: " + ex.Message);
                return 1;
            }
        }

        // Diagnostic:  WallpaperChanger.exe /ddtest
        // Opens every KitDropdown in the real window twice, picking an item in
        // between, and reports whether the list came up each time. This is the
        // "the drop-down only opens once" report: the second open is the one
        // that was broken, and only the product's own click path can show it.
        private static int RunDropDownTest()
        {
            int failures = 0;
            BeginDiagnosticSandbox();
            try
            {
                MainForm form = new MainForm();
                form.StartPosition = FormStartPosition.Manual;
                form.Location = new System.Drawing.Point(40, 40);
                form.Show();
                Pump(600);

                string[] fields = { "cmbStyle", "cmbInterval", "cmbOrder" };
                System.Reflection.MethodInfo showPage = typeof(MainForm).GetMethod("ShowPage",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

                foreach (string f in fields) failures += DropDownCycle(form, f);
                if (showPage != null) showPage.Invoke(form, new object[] { 2 });
                Pump(400);
                failures += DropDownCycle(form, "cmbLang");

                form.Dispose();
            }
            catch (Exception ex)
            {
                Log.Write("ddtest error: " + ex);
                failures++;
            }
            Log.Write("ddtest: failures=" + failures);
            return failures == 0 ? 0 : 1;
        }

        private static int DropDownCycle(MainForm form, string field)
        {
            System.Reflection.FieldInfo fi = typeof(MainForm).GetField(field,
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            KitDropdown box = fi == null ? null : fi.GetValue(form) as KitDropdown;
            if (box == null || !box.Visible)
            {
                Log.Write("ddtest " + field + ": not found or hidden");
                return 1;
            }

            int bad = 0;
            for (int round = 1; round <= 3; round++)
            {
                Click(box);
                Pump(200);
                bool open = box.IsOpen;
                if (!open) bad++;
                Log.Write("ddtest " + field + " round " + round + ": opened=" + open
                    + " selected=" + box.SelectedIndex + " items=" + box.Items.Length);
                if (open)
                {
                    PickMiddle(box);
                    Pump(250);
                    if (box.IsOpen)
                    {
                        Log.Write("ddtest " + field + " round " + round + ": still open after picking");
                        bad++;
                    }
                }
            }
            return bad == 0 ? 0 : 1;
        }

        private static void Click(Control c)
        {
            System.Reflection.MethodInfo down = typeof(Control).GetMethod("OnMouseDown",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            System.Reflection.MethodInfo up = typeof(Control).GetMethod("OnMouseUp",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            System.Windows.Forms.MouseEventArgs e =
                new System.Windows.Forms.MouseEventArgs(System.Windows.Forms.MouseButtons.Left, 1, 5, 5, 0);
            down.Invoke(c, new object[] { e });
            up.Invoke(c, new object[] { e });
        }

        // Pick the row after the current one by driving the popup the way a
        // click does, then make sure the popup took itself down.
        private static void PickMiddle(KitDropdown box)
        {
            int next = box.SelectedIndex + 1;
            if (next >= box.Items.Length) next = 0;
            foreach (System.Windows.Forms.Form f in System.Windows.Forms.Application.OpenForms)
            {
                if (f == box.FindForm() || !f.Visible) continue;
                System.Reflection.MethodInfo md = f.GetType().GetMethod("OnMouseDown",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                int rowH = (int)f.GetType().GetProperty("RowHeight").GetValue(f, null);
                int pad = (int)f.GetType().GetProperty("ListPad").GetValue(f, null);
                int y = pad + next * rowH + rowH / 2;
                md.Invoke(f, new object[] {
                    new System.Windows.Forms.MouseEventArgs(System.Windows.Forms.MouseButtons.Left, 1, 20, y, 0) });
                return;
            }
        }

        private static void Pump(int ms)
        {
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms)
            {
                System.Windows.Forms.Application.DoEvents();
                System.Threading.Thread.Sleep(10);
            }
        }

        // Diagnostic:  WallpaperChanger.exe /probe
        // Logs the live state of the pieces that are easy to get wrong and
        // hard to see: the rail's pause card, the overview's fact numbers, and
        // the two hero buttons' widths.
        private static int RunStateProbe()
        {
            BeginDiagnosticSandbox();
            try
            {
                MainForm form = new MainForm();
                form.StartPosition = FormStartPosition.Manual;
                form.Location = new System.Drawing.Point(40, 40);
                form.Show();
                Pump(800);

                NavRail rail = Field<NavRail>(form, "rail");
                StatusBar footer = Field<StatusBar>(form, "footer");
                Log.Write("probe: rail rotating=" + rail.Rotating
                    + " countdown='" + rail.Countdown + "'"
                    + " caption='" + rail.CountdownCaption + "'"
                    + " pauseText='" + rail.PauseText + "'");
                Log.Write("probe: footer main='" + footer.MainText + "' sub='" + footer.SubText
                    + "' notice='" + footer.Notice + "'");

                System.Windows.Forms.Control prev = Field<System.Windows.Forms.Control>(form, "btnPrev");
                System.Windows.Forms.Control next = Field<System.Windows.Forms.Control>(form, "btnNext");
                if (prev != null && next != null)
                {
                    Log.Write("probe: buttons prev=" + prev.Width + "x" + prev.Height
                        + " next=" + next.Width + "x" + next.Height
                        + " equal=" + (prev.Width == next.Width));
                }
                for (int i = 0; i < 3; i++)
                {
                    System.Windows.Forms.Control v = Field<System.Windows.Forms.Control>(form, "factVal" + i);
                    if (v != null) Log.Write("probe: fact[" + i + "]='" + v.Text + "'");
                }
                Log.Write("probe: hidden labels gone: lblNowName=" + (Field<System.Windows.Forms.Control>(form, "lblNowName") == null
                    ? "absent" : "PRESENT")
                    + " lblNowPath=" + (Field<System.Windows.Forms.Control>(form, "lblNowPath") == null ? "absent" : "PRESENT")
                    + " lblKbdHint=" + (Field<System.Windows.Forms.Control>(form, "lblKbdHint") == null ? "absent" : "PRESENT"));
                Log.Write("probe: interval=" + Config.IntervalMinutes + " manualPicked=" + Config.ManualPicked.Count);

                // The paused state is the one the card got wrong, so report it
                // too: the toggle goes through the product's own path.
                System.Reflection.MethodInfo toggle = typeof(MainForm).GetMethod("TogglePause",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                if (toggle != null)
                {
                    toggle.Invoke(form, null);
                    Pump(400);
                    Log.Write("probe: after pause -> rotating=" + rail.Rotating
                        + " countdown='" + rail.Countdown + "'"
                        + " caption='" + rail.CountdownCaption + "'"
                        + " pauseText='" + rail.PauseText + "'");
                    toggle.Invoke(form, null);
                    Pump(400);
                    Log.Write("probe: after resume -> rotating=" + rail.Rotating
                        + " countdown='" + rail.Countdown + "'"
                        + " caption='" + rail.CountdownCaption + "'"
                        + " pauseText='" + rail.PauseText + "'");
                }
                form.Dispose();
                return 0;
            }
            catch (Exception ex)
            {
                Log.Write("probe error: " + ex.Message);
                return 1;
            }
        }

        // Diagnostic:  WallpaperChanger.exe /keytest
        // Drives the hotkey capture button the way a click and a keypress do,
        // and reports what the button shows and what the config holds after it.
        // The report is "it stays on 按下组合键 until I leave the page and come
        // back", which points at the capture either not ending or ending
        // without a repaint.
        private static int RunKeyCapTest()
        {
            int bad = 0;
            BeginDiagnosticSandbox();
            try
            {
                MainForm form = new MainForm();
                form.StartPosition = FormStartPosition.Manual;
                form.Location = new System.Drawing.Point(40, 40);
                form.Show();
                Pump(600);

                System.Reflection.MethodInfo showPage = typeof(MainForm).GetMethod("ShowPage",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                if (showPage != null) showPage.Invoke(form, new object[] { 2 });
                Pump(500);

                KeyCapButton cap = Field<KeyCapButton>(form, "keyPrev");
                if (cap == null) { Log.Write("keytest: keyPrev not found"); return 1; }

                int was = Config.HotkeyPrev;
                Log.Write("keytest: before value=" + cap.Value + " capturing=" + cap.Capturing
                    + " config=" + Config.HotkeyPrev + " visible=" + cap.Visible);

                System.Reflection.MethodInfo down = typeof(System.Windows.Forms.Control).GetMethod("OnMouseDown",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                down.Invoke(cap, new object[] {
                    new System.Windows.Forms.MouseEventArgs(System.Windows.Forms.MouseButtons.Left, 1, 5, 5, 0) });
                Pump(200);
                Log.Write("keytest: after click capturing=" + cap.Capturing
                    + " focused=" + cap.Focused + " anyCapturing=" + KeyCapButton.AnyCapturing);

                System.Reflection.MethodInfo kd = typeof(System.Windows.Forms.Control).GetMethod("OnKeyDown",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

                // Bind a key that is NOT the current one: re-setting the same
                // value would pass even if the handler never ran.
                int target = Config.HotkeyPrev == 5 ? 6 : 5;
                down.Invoke(cap, new object[] {
                    new System.Windows.Forms.MouseEventArgs(System.Windows.Forms.MouseButtons.Left, 1, 5, 5, 0) });
                Pump(200);
                kd.Invoke(cap, new object[] {
                    new System.Windows.Forms.KeyEventArgs((System.Windows.Forms.Keys)(System.Windows.Forms.Keys.D0 + target)
                        | System.Windows.Forms.Keys.Control) });
                Pump(400);
                Log.Write("keytest: pressed Ctrl+" + target + " -> value=" + cap.Value
                    + " capturing=" + cap.Capturing + " config=" + Config.HotkeyPrev);
                if (cap.Capturing) { bad++; Log.Write("keytest: STILL CAPTURING after the keypress"); }
                if (cap.Value != target) { bad++; Log.Write("keytest: the button value did not take the key"); }
                if (Config.HotkeyPrev != target) { bad++; Log.Write("keytest: the config did not take the key"); }

                // And the button's label must read the new binding on the next
                // paint. "It only shows up after I leave the page and come
                // back" means this is where it goes wrong.
                System.Drawing.Bitmap bmp = new System.Drawing.Bitmap(cap.Width, cap.Height);
                cap.DrawToBitmap(bmp, new System.Drawing.Rectangle(0, 0, cap.Width, cap.Height));
                int accent = 0, ink = 0;
                for (int y = 0; y < bmp.Height; y++)
                {
                    for (int x = 0; x < bmp.Width; x++)
                    {
                        System.Drawing.Color c = bmp.GetPixel(x, y);
                        if (c.R < 150 && c.G < 150 && c.B < 150) ink++;
                        // AccentSoft / AccentText are the capture state's colours.
                        if (Theme.Current == AppTheme.Light
                            ? (c.B > 200 && c.R < 120)
                            : (c.B > 180 && c.R < 120)) accent++;
                    }
                }
                Log.Write("keytest: paint after binding -> ink=" + ink + " accentish=" + accent
                    + " (capture state would be mostly accent, a bound label is not)");
                bmp.Dispose();

                cap.Value = was;
                form.Dispose();
            }
            catch (Exception ex)
            {
                Log.Write("keytest error: " + ex);
                bad++;
            }
            Log.Write("keytest: failures=" + bad);
            return bad == 0 ? 0 : 1;
        }

        // Diagnostic:  WallpaperChanger.exe /previewtest <folder> [n]
        // Times what the user sees: how long after switching to a wallpaper the
        // "now showing" box actually holds a picture. The thumbnails for the
        // files it will use are deleted first, so this measures the cold path
        // that produced the "it takes five or six seconds" report.
        private static int RunPreviewTest(string folder, int count)
        {
            BeginDiagnosticSandbox();
            try
            {
                string[] files = System.IO.Directory.GetFiles(folder);
                Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                if (files.Length == 0) { Log.Write("previewtest: no files"); return 1; }
                int n = Math.Max(1, Math.Min(count, files.Length));

                MainForm form = new MainForm();
                form.StartPosition = FormStartPosition.Manual;
                form.Location = new System.Drawing.Point(40, 40);
                form.Show();
                Pump(700);

                PreviewBox box = Field<PreviewBox>(form, "nowPreview");
                System.Reflection.MethodInfo push = typeof(MainForm).GetMethod("PushHistory",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                System.Reflection.MethodInfo refresh = typeof(MainForm).GetMethod("RefreshNowCard",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

                // Drop the cached thumbnails for the files this will walk, at
                // both sizes the app asks for, so every step is a cold one.
                for (int i = 0; i < n; i++) Invalidate(files[i]);

                for (int i = 0; i < n; i++)
                {
                    string p = files[i];
                    System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
                    push.Invoke(form, new object[] { p });
                    refresh.Invoke(form, null);
                    long sync = sw.ElapsedMilliseconds;
                    long ready = -1;
                    while (sw.ElapsedMilliseconds < 20000)
                    {
                        Pump(25);
                        if (box.Image != null) { ready = sw.ElapsedMilliseconds; break; }
                    }
                    double mb = new System.IO.FileInfo(p).Length / 1048576.0;
                    Log.Write(string.Format("previewtest: {0,7:0.00} MB  sync block {1} ms, image at {2} ms   {3}",
                        mb, sync, ready, System.IO.Path.GetFileName(p)));
                }
                form.Dispose();
                return 0;
            }
            catch (Exception ex)
            {
                Log.Write("previewtest error: " + ex);
                return 1;
            }
        }

        // Diagnostic:  WallpaperChanger.exe /flowtest <folder> [n]
        // Times every step of a "next wallpaper" click, because the steps after
        // the thumbnail turned out not to be the slow one either:
        //   scan -> pick -> APPLY (SystemParametersInfo) -> push history ->
        //   refresh the card (thumbnail) -> repaint
        // The apply step writes the wallpaper through Windows, which for a
        // 14 MB PNG is a plausible multi-second cost that nothing else can hide.
        private static int RunFlowTest(string folder, int count)
        {
            BeginDiagnosticSandbox();
            try
            {
                string[] files = System.IO.Directory.GetFiles(folder);
                Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                if (files.Length == 0) { Log.Write("flowtest: no files"); return 1; }
                int n = Math.Max(1, Math.Min(count, files.Length));

                MainForm form = new MainForm();
                form.StartPosition = FormStartPosition.Manual;
                form.Location = new System.Drawing.Point(40, 40);
                form.Show();
                Pump(700);

                System.Reflection.MethodInfo push = typeof(MainForm).GetMethod("PushHistory",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                System.Reflection.MethodInfo refresh = typeof(MainForm).GetMethod("RefreshNowCard",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

                // Only the first two: the point is the split between phases, and
                // walking the whole folder just makes the run long.
                n = Math.Min(n, 2);

                for (int i = 0; i < n; i++)
                {
                    string p = files[i];
                    Invalidate(p);
                    double mb = new System.IO.FileInfo(p).Length / 1048576.0;

                    System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
                    System.Diagnostics.Stopwatch apply = System.Diagnostics.Stopwatch.StartNew();
                    WallpaperEngine.MeasureTrace = delegate (List<string> phases)
                    {
                        Log.Write("flowtest   apply phases: " + string.Join(" ", phases.ToArray()));
                    };
                    WallpaperEngine.Apply(p, Config.Style);
                    apply.Stop();
                    long tApply = sw.ElapsedMilliseconds;
                    push.Invoke(form, new object[] { p });
                    long tPush = sw.ElapsedMilliseconds;
                    refresh.Invoke(form, null);
                    long tRefresh = sw.ElapsedMilliseconds;

                    form.Refresh();
                    Pump(1);
                    long tPaint = sw.ElapsedMilliseconds;

                    Log.Write(string.Format(
                        "flowtest: {0,6:0.00} MB  apply {1,6:0} ms | push {2,5:0} | refresh {3,5:0} | paint {4,5:0} | total {5,6:0} ms  {6}",
                        mb, apply.ElapsedMilliseconds, tPush - tApply, tRefresh - tPush, tPaint - tRefresh,
                        tPaint, System.IO.Path.GetFileName(p)));
                }
                form.Dispose();
                return 0;
            }
            catch (Exception ex)
            {
                Log.Write("flowtest error: " + ex);
                return 1;
            }
        }

        private static System.Drawing.Image PreviewBoxProbe(MainForm form)
        {
            PreviewBox box = Field<PreviewBox>(form, "nowPreview");
            return box == null ? null : box.Image;
        }

        // Deletes the thumbnail cache entries for one source file, both sizes.
        private static void Invalidate(string path)
        {
            try
            {
                string cache = System.IO.Path.Combine(
                AppPaths.KnownFolder(Environment.SpecialFolder.LocalApplicationData),
                    "WallpaperChanger", "thumbs");
                foreach (int[] size in new int[][] {
                    new int[] { 374, 210 }, new int[] { 264, 148 } })
                {
                    string key = ThumbKey(path, size[0], size[1]);
                    string f = System.IO.Path.Combine(cache, key + ".png");
                    if (System.IO.File.Exists(f)) System.IO.File.Delete(f);
                }
            }
            catch { }
        }

        private static string ThumbKey(string path, int w, int h)
        {
            long len = 0, ticks = 0;
            try
            {
                System.IO.FileInfo fi = new System.IO.FileInfo(path);
                len = fi.Length;
                ticks = fi.LastWriteTimeUtc.Ticks;
            }
            catch { }
            string seed = path + "|" + len + "|" + ticks + "|" + w + "x" + h;
            using (System.Security.Cryptography.SHA256 sha = System.Security.Cryptography.SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(seed));
                System.Text.StringBuilder sb = new System.Text.StringBuilder(32);
                for (int i = 0; i < 16; i++) sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }

        // Diagnostic:  WallpaperChanger.exe /pickerwindow <targetDpi> <pngPath>
        // Opens the real manual picker on the monitor with that scaling, waits
        // for its scan, and photographs it. Used to confirm the sort row lands
        // where it should - and that the dialog's own DPI handling (AutoScaleMode
        // .Dpi, unlike the main window) is not double-scaling.
        private static int RunPickerWindow(int targetDpi, string pngPath)
        {
            try
            {
                System.Windows.Forms.Screen target = FindMonitorAtDpi(targetDpi);
                if (target == null)
                {
                    Log.Write("pickerwindow: no monitor at " + targetDpi + " DPI");
                    return 2;
                }
                ManualPickerForm form = new ManualPickerForm(null);
                form.StartPosition = FormStartPosition.Manual;
                form.Location = new System.Drawing.Point(target.Bounds.X + 80, target.Bounds.Y + 80);
                form.Show();
                // The folder scan and the sort metadata load are both async.
                for (int i = 0; i < 60; i++)
                {
                    System.Windows.Forms.Application.DoEvents();
                    System.Threading.Thread.Sleep(100);
                }
                Log.Write("pickerwindow: " + target.DeviceName + " dpi=" + form.DeviceDpi
                    + " size=" + form.Width + "x" + form.Height
                    + " client=" + form.ClientSize.Width + "x" + form.ClientSize.Height);
                using (System.Drawing.Bitmap bmp = new System.Drawing.Bitmap(form.Width, form.Height))
                {
                    bool ok = false;
                    using (System.Drawing.Graphics g = System.Drawing.Graphics.FromImage(bmp))
                    {
                        IntPtr hdc = g.GetHdc();
                        try { ok = PrintWindow(form.Handle, hdc, 2); }
                        finally { g.ReleaseHdc(hdc); }
                    }
                    bmp.Save(pngPath, System.Drawing.Imaging.ImageFormat.Png);
                    Log.Write("pickerwindow: saved " + pngPath + " (" + bmp.Width + "x" + bmp.Height + ", ok=" + ok + ")");
                }
                form.Dispose();
                return 0;
            }
            catch (Exception ex)
            {
                Log.Write("pickerwindow error: " + ex);
                return 1;
            }
        }

        // Diagnostic:  WallpaperChanger.exe /pickertest
        //
        // The picker's grid order is the one thing a screenshot cannot check, so
        // it is asserted as data. A throwaway folder is built with names, sizes
        // and modification times chosen so every one of the six sort modes has
        // exactly one correct answer, and each is compared against it.
        //
        // The size/date modes also cover the asynchronous path: their metadata is
        // read on a worker thread, so the test has to wait for it before the
        // order means anything. Skipping that wait is how a sort that "works"
        // ends up showing the previous order.
        private static int RunPickerTest()
        {
            int pass = 0, fail = 0;
            string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "wc-pickertest-" + System.Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                System.IO.Directory.CreateDirectory(dir);
                // Sizes and dates are all distinct so each mode has one answer.
                // The names mix digits on purpose: the natural order (s2 before
                // s10) differs from a plain string sort, and that difference is
                // what the first two checks pin down.
                MakeFile(dir, "zzz.jpg", 400, new DateTime(2020, 1, 2));
                MakeFile(dir, "s2.jpg", 200, new DateTime(2021, 1, 2));
                MakeFile(dir, "s10.jpg", 100, new DateTime(2022, 1, 2));
                MakeFile(dir, "alpha.jpg", 300, new DateTime(2023, 1, 2));
                MakeFile(dir, "beta.png", 500, new DateTime(2024, 1, 2));

                ManualPickerForm form = new ManualPickerForm(null);
                List<string> paths = new List<string>();
                foreach (string f in System.IO.Directory.GetFiles(dir)) paths.Add(f);

                form.Test_SetPaths(paths);
                Check(ref pass, ref fail, "scan yields every file", paths.Count == 5, paths.Count + " files");

                // AppPaths must refuse Program Files / Windows even when the
                // process could write there: an elevated launch (the
                // installer's run step, the in-app updater) used to create an
                // empty ini next to the exe and make the user's real settings
                // in %LocalAppData% look lost.
            string pf = AppPaths.KnownFolder(Environment.SpecialFolder.ProgramFiles);
                Check(ref pass, ref fail, "app dir inside Program Files is not portable",
                    pf.Length == 0 || AppPaths.InProtectedRoot(System.IO.Path.Combine(pf, "WallpaperChanger")),
                    AppPaths.InProtectedRoot(System.IO.Path.Combine(pf, "WallpaperChanger")).ToString());
            string win = AppPaths.KnownFolder(Environment.SpecialFolder.Windows);
                Check(ref pass, ref fail, "app dir inside the Windows folder is not portable",
                    win.Length == 0 || AppPaths.InProtectedRoot(System.IO.Path.Combine(win, "WallpaperChanger")),
                    AppPaths.InProtectedRoot(System.IO.Path.Combine(win, "WallpaperChanger")).ToString());
                string sibling = "";
                string pRoot = System.IO.Path.GetDirectoryName(pf);
                if (!string.IsNullOrEmpty(pRoot))
                    sibling = System.IO.Path.Combine(pRoot, "Program FilesExtra", "WallpaperChanger");
                Check(ref pass, ref fail, "a folder sharing the name prefix stays portable",
                    sibling.Length == 0 || !AppPaths.InProtectedRoot(sibling),
                    sibling.Length == 0 ? "<no drive root>" : AppPaths.InProtectedRoot(sibling).ToString());
                string systemRoot = System.IO.Path.GetPathRoot(Environment.SystemDirectory);
                string outsideInstall = System.IO.Path.Combine(systemRoot, "portable", "WallpaperChanger");
                Check(ref pass, ref fail, "a folder outside Program Files and Windows stays portable",
                    !AppPaths.InProtectedRoot(outsideInstall),
                    AppPaths.InProtectedRoot(outsideInstall).ToString());

                // ---- file name, natural order
                form.Test_SetSort(0);
                form.Test_Sort();
                List<string> asc = form.Test_Names();
                Check(ref pass, ref fail, "name A-Z sorts as a whole list",
                    Join(asc) == "alpha.jpg,beta.png,s2.jpg,s10.jpg,zzz.jpg", Join(asc));
                // The reason the picker uses StrCmpLogicalW instead of a plain
                // string comparison: digits compare as numbers.
                Check(ref pass, ref fail, "name A-Z is natural, s2 before s10",
                    asc.IndexOf("s2.jpg") >= 0 && asc.IndexOf("s10.jpg") >= 0
                    && asc.IndexOf("s2.jpg") < asc.IndexOf("s10.jpg"), Join(asc));

                form.Test_SetSort(1);
                form.Test_Sort();
                List<string> desc = form.Test_Names();
                Check(ref pass, ref fail, "name Z-A is natural reversed",
                    Join(desc) == "zzz.jpg,s10.jpg,s2.jpg,beta.png,alpha.jpg", Join(desc));

                // ---- modification time
                form.Test_SetSort(2);
                form.Test_Sort();
                WaitForMeta(form);
                Check(ref pass, ref fail, "modified newest first",
                    Join(form.Test_Names()) == "beta.png,alpha.jpg,s10.jpg,s2.jpg,zzz.jpg",
                    Join(form.Test_Names()));

                form.Test_SetSort(3);
                form.Test_Sort();
                WaitForMeta(form);
                Check(ref pass, ref fail, "modified oldest first",
                    Join(form.Test_Names()) == "zzz.jpg,s2.jpg,s10.jpg,alpha.jpg,beta.png",
                    Join(form.Test_Names()));

                // ---- file size
                form.Test_SetSort(4);
                form.Test_Sort();
                WaitForMeta(form);
                Check(ref pass, ref fail, "size largest first",
                    Join(form.Test_Names()) == "beta.png,zzz.jpg,alpha.jpg,s2.jpg,s10.jpg",
                    Join(form.Test_Names()));

                form.Test_SetSort(5);
                form.Test_Sort();
                WaitForMeta(form);
                Check(ref pass, ref fail, "size smallest first",
                    Join(form.Test_Names()) == "s10.jpg,s2.jpg,alpha.jpg,zzz.jpg,beta.png",
                    Join(form.Test_Names()));

                // ---- sorting must not disturb the checked set. Checked by name
                // rather than by index: indices are positions in the grid, and
                // reordering the grid is the whole point of this feature.
                form.Test_Pick(System.IO.Path.Combine(dir, "beta.png"), true);
                form.Test_Pick(System.IO.Path.Combine(dir, "s2.jpg"), true);
                string pickedBefore = Join(form.Test_PickedNames());
                foreach (int m in new int[] { 0, 1, 2, 3, 4, 5 })
                {
                    form.Test_SetSort(m);
                    form.Test_Sort();
                    WaitForMeta(form);
                }
                Check(ref pass, ref fail, "checked set survives every sort",
                    Join(form.Test_PickedNames()) == pickedBefore,
                    Join(form.Test_PickedNames()) + " (was " + pickedBefore + ")");

                // Redirect the config BEFORE the first Config.Save() below. The
                // redirect used to start further down, so the out-of-range
                // round trip (sort=99, sort=-1) and its cleanup wrote the REAL
                // ini: running /pickertest silently reset the user's picker sort
                // to 0. Everything from here to the restore point writes to a
                // throwaway directory.
                string earlyCfg = System.IO.Path.Combine(dir, "test-config-early");
                System.IO.Directory.CreateDirectory(earlyCfg);
                AppPaths.DataDirOverride = earlyCfg;

                foreach (int i in new int[] { 0, 3, 5, 99, -1 })
                {
                    Config.PickerSort = i;
                    Config.Save();
                    Config.PickerSort = -999;
                    Config.Load();
                    int want = (i >= 0 && i <= 5) ? i : 0;
                    Check(ref pass, ref fail, "config sort=" + i + " falls back to " + want,
                        Config.PickerSort == want, "got " + Config.PickerSort);
                }
                // Hand the same throwaway root to the round-trip block below.
                AppPaths.DataDirOverride = null;
                // ---- the full round trip the real user makes: choose a sort,
                // leave the window, open it again. Setting Config and calling
                // Config.Save() is exactly what OnSortChanged does, so what this
                // checks is whether a NEW window reads that value back.
                //
                // The config is redirected to a throwaway directory first: the
                // real ini must not be touched, and a redirected instance is a
                // faithful stand-in for the next app launch.
                string cfg = System.IO.Path.Combine(dir, "test-config");
                System.IO.Directory.CreateDirectory(cfg);
                AppPaths.DataDirOverride = cfg;
                for (int m = 0; m < 6; m++)
                {
                    Config.PickerSort = m;
                    Config.Save();
                    string cfgFile = System.IO.Path.Combine(AppPaths.DataDir, "WallpaperChanger.ini");
                    string onDisk = System.IO.File.Exists(cfgFile)
                        ? System.IO.File.ReadAllText(cfgFile) : "<no file>";
                    string sortLine = "";
                    foreach (string ln in onDisk.Split('\n'))
                    {
                        if (ln.StartsWith("sort=")) sortLine = ln.Trim();
                    }
                    Log.Write("pickertest roundtrip m=" + m + " mem=" + Config.PickerSort
                        + " path=" + cfgFile + " file[" + sortLine + "]");
                    Console.WriteLine("  m=" + m + " mem=" + Config.PickerSort + " file[" + sortLine + "]");
                    Config.PickerSort = -777;
                    Config.Load();
                    Console.WriteLine("  m=" + m + " after Config.Load=" + Config.PickerSort);
                    Config.PickerSort = m;
                    Config.Save();
                    ManualPickerForm reopened = new ManualPickerForm(null);
                    // OnLoad is what fills the sort drop-down; without a message
                    // loop it never fires on its own, so drive it.
                    reopened.Test_TriggerLoad();
                    int restored = reopened.Test_CurrentSort;
                    Console.WriteLine("  m=" + m + " picker restored=" + restored
                        + " comboIndex=" + reopened.Test_SortComboIndex
                        + " comboItems=" + reopened.Test_SortComboItemCount);
                    Check(ref pass, ref fail, "sort " + m + " comes back after reopening",
                        restored == m, "got " + restored);
                    Check(ref pass, ref fail, "sort " + m + " shows in the drop-down",
                        reopened.Test_SortComboIndex == m,
                        "combo index " + reopened.Test_SortComboIndex);
                    reopened.Dispose();
                }
                // Stay inside the throwaway directory: resetting sort=0 here used
                // to run AFTER the redirect was cleared, so this cleanup was the
                // step that overwrote the user's real picker sort.
                Config.PickerSort = 0;
                Config.Save();

                // Regression cover for the reported bug: a sort picked while the
                // scan is still running used to be discarded outright - never
                // applied AND never saved - so reopening the window looked like
                // the choice had not been stored at all.
                for (int m = 1; m <= 5; m++)
                {
                    ManualPickerForm midScan = new ManualPickerForm(null);
                    midScan.Test_TriggerLoad();
                    int persisted = midScan.Test_PickSortWhileScanning(m);
                    Check(ref pass, ref fail, "sort " + m + " picked during the scan is saved",
                        persisted == m, "config got " + persisted);
                    midScan.Dispose();
                }
                Config.PickerSort = 0;
                Config.Save();
                // Regression for the reported bug: 彻底关闭手动选择壁纸 did
                // nothing when every stored check came from a folder that is no
                // longer a source. Save() keeps such invisible checks on purpose
                // (a disabled source must not lose its selection), so clearing
                // the grid and saving put every one of them straight back. The
                // ghosts here stand in for that state: they exist on disk, the
                // scan cannot see them, so the grid can never re-check them.
                string ghostDir = System.IO.Path.Combine(dir, "ghost-src");
                System.IO.Directory.CreateDirectory(ghostDir);
                Config.ManualPicked = new List<string>();
                Config.ManualPicked.Add(System.IO.Path.Combine(ghostDir, "gone-1.jpg"));
                Config.ManualPicked.Add(System.IO.Path.Combine(ghostDir, "gone-2.jpg"));
                Config.Save();

                ManualPickerForm turnOff = new ManualPickerForm(null);
                turnOff.Test_SetPaths(paths);
                turnOff.Test_ApplySavedPicks();      // the grid shows nothing checked
                turnOff.Test_Save();                 // ordinary save keeps them (by design)
                Check(ref pass, ref fail, "plain save keeps checks the scan cannot see",
                    Config.ManualPicked.Count == 2, "left " + Config.ManualPicked.Count);
                turnOff.ClearAndSaveForTest();       // what 彻底关闭 runs
                Check(ref pass, ref fail, "turn-off drops checks the scan cannot see",
                    Config.ManualPicked.Count == 0, "left " + Config.ManualPicked.Count);
                turnOff.Dispose();
                string offIni = System.IO.Path.Combine(AppPaths.DataDir, "WallpaperChanger.ini");
                bool iniHasPicked = false;
                if (System.IO.File.Exists(offIni))
                {
                    foreach (string ln in System.IO.File.ReadAllText(offIni).Split('\n'))
                    {
                        if (ln.StartsWith("picked=")) iniHasPicked = true;
                    }
                }
                Check(ref pass, ref fail, "turn-off removes picked= lines from the ini",
                    !iniHasPicked, iniHasPicked ? "ini still lists picked=" : "ok");
                Config.ManualPicked = new List<string>();
                Config.Save();
                // Only now, with every Config.Save() in this switch finished, let
                // the real directory back in.
                AppPaths.DataDirOverride = null;

                form.Dispose();
            }
            catch (Exception ex)
            {
                Log.Write("pickertest error: " + ex);
                fail++;
            }
            finally
            {
                try { System.IO.Directory.Delete(dir, true); } catch { }
            }

            Log.Write("pickertest: pass=" + pass + " fail=" + fail);
            Console.WriteLine("RESULT pickertest pass=" + pass + " fail=" + fail);
            return fail == 0 ? 0 : 1;
        }

        // Diagnostic:  WallpaperChanger.exe /ordertest
        //
        // The rotation order is a sequence, and a sequence is exactly what a
        // screenshot cannot check. A throwaway folder is built whose
        // modification times are deliberately in a different order from its file
        // names: if the pool ever falls back to the path order, or to whatever
        // order the scanner handed it over in, the expected walk below cannot
        // come out. Headless - no window is shown and no wallpaper is applied
        // (the source list is emptied before the window is built, see the
        // resume block), and the real ini is never touched (the config is
        // redirected into the same folder).
        private static int RunOrderTest()
        {
            int pass = 0, fail = 0;
            string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "wc-ordertest-" + System.Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                System.IO.Directory.CreateDirectory(dir);

                // File names in one order, modification times in another. The
                // dates run oldest -> newest as: delta, alpha, echo, bravo,
                // charlie.
                MakeFile(dir, "delta.jpg", 64, new DateTime(2020, 1, 1));
                MakeFile(dir, "alpha.jpg", 64, new DateTime(2020, 1, 2));
                MakeFile(dir, "echo.jpg", 64, new DateTime(2020, 1, 3));
                MakeFile(dir, "bravo.jpg", 64, new DateTime(2020, 1, 4));
                MakeFile(dir, "charlie.jpg", 64, new DateTime(2020, 1, 5));

                List<string> pool = new List<string>();
                foreach (string f in System.IO.Directory.GetFiles(dir)) pool.Add(f);
                CheckOrder(ref pass, ref fail, "pool holds every file", pool.Count == 5, pool.Count + " files");

                string[] newestFirst = { "charlie.jpg", "bravo.jpg", "echo.jpg", "alpha.jpg", "delta.jpg" };
                string[] oldestFirst = { "delta.jpg", "alpha.jpg", "echo.jpg", "bravo.jpg", "charlie.jpg" };

                // ---- the pool order each mode produces
                CheckOrder(ref pass, ref fail, "newest-first orders the pool",
                    NamesOf(MainForm.SortByModTime(pool, true)) == string.Join(",", newestFirst),
                    NamesOf(MainForm.SortByModTime(pool, true)));
                CheckOrder(ref pass, ref fail, "oldest-first orders the pool",
                    NamesOf(MainForm.SortByModTime(pool, false)) == string.Join(",", oldestFirst),
                    NamesOf(MainForm.SortByModTime(pool, false)));

                // The order must be a property of the files, not of the order
                // the scan happened to return them in - otherwise every fresh
                // scan would reshuffle the rotation.
                List<string> reversed = new List<string>(pool);
                reversed.Reverse();
                CheckOrder(ref pass, ref fail, "pool order ignores the incoming order",
                    NamesOf(MainForm.SortByModTime(reversed, true)) == string.Join(",", newestFirst),
                    NamesOf(MainForm.SortByModTime(reversed, true)));

                // ---- the walk the rotation actually performs
                foreach (bool newest in new bool[] { true, false })
                {
                    string label = newest ? "newest-first" : "oldest-first";
                    string[] want = newest ? newestFirst : oldestFirst;
                    List<string> ordered = MainForm.SortByModTime(pool, newest);

                    // Nothing applied yet (first run, or a config with no
                    // last_applied=): start at the front.
                    string first = MainForm.NextInOrder(ordered, null);
                    CheckOrder(ref pass, ref fail, label + " starts at the front of the pool",
                        NameOf(first) == want[0], NameOf(first));

                    // Then visit every entry exactly once, in order.
                    List<string> visited = new List<string>();
                    string cur = first;
                    for (int i = 0; i < ordered.Count; i++)
                    {
                        visited.Add(NameOf(cur));
                        cur = MainForm.NextInOrder(ordered, cur);
                    }
                    CheckOrder(ref pass, ref fail, label + " walks the whole pool in order",
                        string.Join(",", visited.ToArray()) == string.Join(",", want),
                        string.Join(",", visited.ToArray()));

                    // ... and wraps around instead of stalling on the last one.
                    CheckOrder(ref pass, ref fail, label + " wraps back to the first",
                        NameOf(cur) == want[0], NameOf(cur));

                    // A wallpaper that left the pool (unchecked, source turned
                    // off, deleted) must not stall the rotation: the walk starts
                    // over at the front instead.
                    string gone = System.IO.Path.Combine(dir, "gone.jpg");
                    CheckOrder(ref pass, ref fail, label + " restarts when the current file left the pool",
                        NameOf(MainForm.NextInOrder(ordered, gone)) == want[0],
                        NameOf(MainForm.NextInOrder(ordered, gone)));

                    // A pool of exactly one has no next entry. Returning that one
                    // file made every timer tick re-apply what was already on
                    // screen, so the desktop flashed on each interval; null says
                    // "nothing to switch to" instead.
                    List<string> single = new List<string> { ordered[0] };
                    CheckOrder(ref pass, ref fail, label + " single-entry pool has no next",
                        MainForm.NextInOrder(single, ordered[0]) == null,
                        NameOf(MainForm.NextInOrder(single, ordered[0])));
                    CheckOrder(ref pass, ref fail, label + " single-entry pool with no anchor has no next",
                        MainForm.NextInOrder(single, null) == null,
                        NameOf(MainForm.NextInOrder(single, null)));
                }

                // ---- equal timestamps must not degenerate into random order
                MakeFile(dir, "tie2.jpg", 64, new DateTime(2021, 6, 1));
                MakeFile(dir, "tie1.jpg", 64, new DateTime(2021, 6, 1));
                List<string> ties = new List<string>();
                ties.Add(System.IO.Path.Combine(dir, "tie2.jpg"));
                ties.Add(System.IO.Path.Combine(dir, "tie1.jpg"));
                CheckOrder(ref pass, ref fail, "equal timestamps fall back to the natural order",
                    NamesOf(MainForm.SortByModTime(ties, true)) == "tie1.jpg,tie2.jpg",
                    NamesOf(MainForm.SortByModTime(ties, true)));

                // ---- config: the new key, its range, the legacy mapping
                string cfg = System.IO.Path.Combine(dir, "cfg");
                System.IO.Directory.CreateDirectory(cfg);
                AppPaths.DataDirOverride = cfg;
                foreach (int m in new int[] { 0, 1, 2 })
                {
                    Config.RotateOrder = m;
                    Config.Save();
                    Config.RotateOrder = -999;
                    Config.Load();
                    CheckOrder(ref pass, ref fail, "rotate_order=" + m + " survives a save/load",
                        Config.RotateOrder == m, "got " + Config.RotateOrder);
                    CheckOrder(ref pass, ref fail, "rotate_order=" + m + " shows random=" + (m == 0 ? 1 : 0),
                        Config.RandomOrder == (m == 0), "got " + Config.RandomOrder);
                }
                foreach (int i in new int[] { 3, -1, 99 })
                {
                    Config.RotateOrder = i;
                    Config.Save();
                    Config.RotateOrder = -999;
                    Config.Load();
                    CheckOrder(ref pass, ref fail, "rotate_order=" + i + " falls back to 0",
                        Config.RotateOrder == 0, "got " + Config.RotateOrder);
                }

                // The upgrade path that matters: an ini written before this key
                // existed has only random=. random=1 stays random; random=0 (the
                // old "walk by file name" mode, which is gone) must land on
                // newest-first rather than silently becoming random.
                WriteLegacyIni(cfg, "1");
                Config.RotateOrder = -999;
                Config.Load();
                CheckOrder(ref pass, ref fail, "legacy random=1 loads as random",
                    Config.RotateOrder == 0, "got " + Config.RotateOrder);
                WriteLegacyIni(cfg, "0");
                Config.RotateOrder = -999;
                Config.Load();
                CheckOrder(ref pass, ref fail, "legacy random=0 loads as newest-first",
                    Config.RotateOrder == 1, "got " + Config.RotateOrder);

                // Once both keys exist, the new one decides.
                Config.RotateOrder = 2;
                Config.Save();
                Config.RotateOrder = -999;
                Config.Load();
                CheckOrder(ref pass, ref fail, "rotate_order= outvotes random=",
                    Config.RotateOrder == 2, "got " + Config.RotateOrder);

                // ---- a restart must not send the walk back to the top
                //
                // Where the sequence stopped is written as last_applied=, and
                // the next session resumes after that entry. This part needs a
                // real window: the field it feeds is filled in the
                // constructor, so asserting the helper alone would still pass
                // with the constructor line deleted - the "the experiment did
                // not test the fix" trap. The source list is emptied before the
                // window is built because the constructor rotates the desktop
                // when it has sources and the current wallpaper is not one.
                Config.Folders = new List<string>();
                Config.RotateOrder = 1;
                Config.LastApplied = System.IO.Path.Combine(dir, "bravo.jpg");
                Config.Save();
                Config.LastApplied = "";   // forget it: only the ini can bring it back
                Config.Load();
                CheckOrder(ref pass, ref fail, "last_applied= survives a save/load",
                    NameOf(Config.LastApplied) == "bravo.jpg", NameOf(Config.LastApplied));

                MainForm form = new MainForm();
                try
                {
                    CheckOrder(ref pass, ref fail, "a restarted session remembers what was on screen",
                        NameOf(form.Test_LastApplied) == "bravo.jpg",
                        NameOf(form.Test_LastApplied));

                    List<string> walking = MainForm.SortByModTime(pool, true);
                    CheckOrder(ref pass, ref fail, "the first pick after a restart continues the walk",
                        NameOf(MainForm.NextInOrder(walking, form.Test_LastApplied)) == "echo.jpg",
                        NameOf(MainForm.NextInOrder(walking, form.Test_LastApplied)));

                    // The writing half of the round trip, driven directly
                    // because a real apply would change the desktop wallpaper.
                    string echo = System.IO.Path.Combine(dir, "echo.jpg");
                    form.Test_RememberApplied(echo);
                    string iniText = System.IO.File.ReadAllText(
                        System.IO.Path.Combine(cfg, "WallpaperChanger.ini"));
                    CheckOrder(ref pass, ref fail, "a landed wallpaper is recorded in the ini",
                        iniText.IndexOf("last_applied=" + echo, StringComparison.OrdinalIgnoreCase) >= 0,
                        "no last_applied=" + echo + " in the ini");
                }
                finally
                {
                    form.Dispose();
                }

                // No key at all (every config written until now) keeps the old
                // behaviour: no record, start at the front.
                Config.LastApplied = "";
                Config.Save();
                Config.Load();
                CheckOrder(ref pass, ref fail, "a config without the key resumes nowhere",
                    NameOf(MainForm.InitialLastApplied()) == "<null>",
                    NameOf(MainForm.InitialLastApplied()));

                AppPaths.DataDirOverride = null;
                Config.RotateOrder = 0;
                Config.LastApplied = "";
            }
            catch (Exception ex)
            {
                Log.Write("ordertest error: " + ex);
                fail++;
            }
            finally
            {
                try { System.IO.Directory.Delete(dir, true); } catch { }
            }
            Log.Write("ordertest: pass=" + pass + " fail=" + fail);
            Console.WriteLine("RESULT ordertest pass=" + pass + " fail=" + fail);
            return fail == 0 ? 0 : 1;
        }

        // Diagnostic:  WallpaperChanger.exe /cfgtest
        //
        // The two ceilings that stand between a hostile or corrupt input and a
        // dead process, asserted as data instead of "it starts on this machine":
        //
        //  1. interval_minutes= is multiplied by 60000 into an int by the
        //     rotation timer, and Timer.Interval throws on a negative value. The
        //     loader used to clamp to a year, which is itself far past that
        //     overflow, so an ini holding 40000 killed the app before its window
        //     appeared. The clamp is now the overflow threshold.
        //  2. The thumbnail decoder used to hand every scanned picture to GDI+ at
        //     native resolution and then copy it to a second 32bpp bitmap, so a
        //     file of a few KB that declares 40000x40000 allocated gigabytes per
        //     tile. The size is now read from the header first and capped.
        //
        // Runs against a throwaway config directory, opens no window, applies no
        // wallpaper.
        private static int RunConfigTest()
        {
            int pass = 0, fail = 0;
            string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "wc-cfgtest-" + System.Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                System.IO.Directory.CreateDirectory(dir);
                AppPaths.DataDirOverride = dir;
                Config.Folders = new List<string>();

                // ---- the threshold itself has to be safe to multiply
                CheckCfg(ref pass, ref fail, "MaxIntervalMinutes times 60000 stays positive",
                    (long)Config.MaxIntervalMinutes * 60000 <= int.MaxValue
                        && Config.MaxIntervalMinutes * 60000 > 0,
                    "MaxIntervalMinutes=" + Config.MaxIntervalMinutes);

                // ---- what the loader accepts
                int[] accepted = { 1, 30, 1440 };
                foreach (int m in accepted)
                {
                    Config.IntervalMinutes = m;
                    Config.Save();
                    Config.IntervalMinutes = -1;
                    Config.Load();
                    CheckCfg(ref pass, ref fail, "interval_minutes=" + m + " survives a save/load",
                        Config.IntervalMinutes == m, "got " + Config.IntervalMinutes);
                }

                // The two values that used to reach the timer: both are past the
                // int overflow threshold, one of them is inside the old
                // one-year ceiling.
                int[] tooBig = { Config.MaxIntervalMinutes + 1, 40000, 525600 };
                foreach (int m in tooBig)
                {
                    Config.IntervalMinutes = m;
                    Config.Save();
                    Config.IntervalMinutes = -1;
                    Config.Load();
                    CheckCfg(ref pass, ref fail, "interval_minutes=" + m + " is clamped, not kept",
                        Config.IntervalMinutes == Config.MaxIntervalMinutes,
                        "got " + Config.IntervalMinutes);
                    CheckCfg(ref pass, ref fail, "interval_minutes=" + m + " yields a usable timer value",
                        Config.IntervalMinutes * 60000 > 0,
                        "product " + Config.IntervalMinutes * 60000);
                }

                // Junk is ignored rather than stored: the field keeps the value it
                // already had, which is the compiled-in default on a fresh launch.
                // int.TryParse also rejects the values that would overflow it.
                foreach (string junk in new string[] { "abc", "99999999999999" })
                {
                    System.IO.File.WriteAllText(
                        System.IO.Path.Combine(dir, "WallpaperChanger.ini"),
                        "interval_minutes=" + junk + "\r\n", new System.Text.UTF8Encoding(false));
                    Config.IntervalMinutes = 10;
                    Config.Load();
                    CheckCfg(ref pass, ref fail, "interval_minutes=" + junk + " does not reach the timer",
                        Config.IntervalMinutes == 10 && Config.IntervalMinutes * 60000 > 0,
                        "got " + Config.IntervalMinutes);
                }

                // ---- autostart_minimized: default on, independent of auto_start
                string iniPath = System.IO.Path.Combine(dir, "WallpaperChanger.ini");
                System.IO.File.WriteAllText(iniPath, "interval_minutes=10\r\n",
                    new System.Text.UTF8Encoding(false));
                Config.AutoStartMinimized = false;
                Config.Load();
                CheckCfg(ref pass, ref fail, "a config without autostart_minimized= reads as on",
                    Config.AutoStartMinimized, "got off");

                foreach (string junk in new string[] { "abc", "", "2" })
                {
                    System.IO.File.WriteAllText(iniPath,
                        "autostart_minimized=" + junk + "\r\n", new System.Text.UTF8Encoding(false));
                    Config.AutoStartMinimized = false;
                    Config.Load();
                    CheckCfg(ref pass, ref fail, "autostart_minimized=" + junk + " falls back to the default on",
                        Config.AutoStartMinimized, "got off");
                }

                foreach (bool want in new bool[] { false, true })
                {
                    Config.AutoStartMinimized = want;
                    Config.Save();
                    Config.AutoStartMinimized = !want;
                    Config.Load();
                    CheckCfg(ref pass, ref fail,
                        "autostart_minimized=" + (want ? "1" : "0") + " survives a save/load",
                        Config.AutoStartMinimized == want, "got " + (Config.AutoStartMinimized ? "on" : "off"));
                }

                // Greyed while autostart is off, but the preference has to be
                // kept for when autostart is switched back on.
                Config.AutoStart = false;
                Config.AutoStartMinimized = false;
                Config.Save();
                Config.AutoStartMinimized = true;
                Config.Load();
                CheckCfg(ref pass, ref fail, "the autostart launch mode is remembered while auto_start=0",
                    !Config.AutoStart && !Config.AutoStartMinimized,
                    "auto_start=" + Config.AutoStart + " autostart_minimized=" + Config.AutoStartMinimized);
                string savedIni = System.IO.File.ReadAllText(iniPath, System.Text.Encoding.UTF8);
                CheckCfg(ref pass, ref fail, "autostart_minimized= is written even while auto_start=0",
                    savedIni.Contains("autostart_minimized=0"), savedIni);
                Config.AutoStart = false;
                Config.AutoStartMinimized = true;
                Config.Save();

                // ---- the decode ceiling
                CheckCfg(ref pass, ref fail, "a 40000x40000 source is refused",
                    !ThumbCache.SourceSizeAllowed(40000, 40000), "allowed");
                CheckCfg(ref pass, ref fail, "a 50000x2000 panorama is refused",
                    !ThumbCache.SourceSizeAllowed(50000, 2000), "allowed");
                CheckCfg(ref pass, ref fail, "an 8000x5000 photo is accepted",
                    ThumbCache.SourceSizeAllowed(8000, 5000), "refused");
                CheckCfg(ref pass, ref fail, "a 4K frame is accepted",
                    ThumbCache.SourceSizeAllowed(3840, 2160), "refused");
                CheckCfg(ref pass, ref fail, "a 7x7 stub is refused",
                    !ThumbCache.SourceSizeAllowed(7, 7), "allowed");
                CheckCfg(ref pass, ref fail, "a zero-size source is refused",
                    !ThumbCache.SourceSizeAllowed(0, 0), "allowed");

                // The cap must not have broken the normal path: a real picture
                // still has to come out as a thumbnail of the requested size.
                // Every format the source whitelist accepts goes through the
                // header probe first, so one picture per encoder double-checks
                // that the probe does not reject a format the decoder handles.
                // (WebP has no GDI+ encoder to write a fixture with; WIC reads
                // its header through the same decoder it decodes with.)
                string[] exts = { ".png", ".jpg", ".bmp", ".gif", ".tif" };
                foreach (string ext in exts)
                {
                    string shot = System.IO.Path.Combine(dir, "normal" + ext);
                    using (Bitmap src = new Bitmap(320, 180))
                    {
                        using (Graphics g = Graphics.FromImage(src)) g.Clear(Color.SteelBlue);
                        if (ext == ".png") src.Save(shot, System.Drawing.Imaging.ImageFormat.Png);
                        else if (ext == ".jpg") src.Save(shot, System.Drawing.Imaging.ImageFormat.Jpeg);
                        else if (ext == ".bmp") src.Save(shot, System.Drawing.Imaging.ImageFormat.Bmp);
                        else if (ext == ".gif") src.Save(shot, System.Drawing.Imaging.ImageFormat.Gif);
                        else src.Save(shot, System.Drawing.Imaging.ImageFormat.Tiff);
                    }
                    ThumbCache.Generate(shot, 160, 90);
                    using (Bitmap got = ThumbCache.Get(shot, 160, 90))
                    {
                        CheckCfg(ref pass, ref fail, "a normal " + ext + " picture still gets its thumbnail",
                            got != null && got.Width == 160 && got.Height == 90,
                            got == null ? "null" : got.Width + "x" + got.Height);
                    }
                }

                // ---- concurrent Generate calls for one tile
                // The filmstrip prewarms a missing tile in the background while
                // the overview asks for the same tile on the UI thread. The
                // second caller must wait for the tile to exist: it used to
                // return at once just because the key was in flight, so the
                // preview got null and showed "no wallpaper" until the next
                // switch. Gate the owner so the overlap is certain.
                string raceShot = System.IO.Path.Combine(dir, "race.png");
                using (Bitmap src = new Bitmap(320, 180))
                {
                    using (Graphics g = Graphics.FromImage(src)) g.Clear(Color.SeaGreen);
                    src.Save(raceShot, System.Drawing.Imaging.ImageFormat.Png);
                }
                ManualResetEventSlim ownerInside = new ManualResetEventSlim(false);
                ManualResetEventSlim releaseOwner = new ManualResetEventSlim(false);
                ManualResetEventSlim followerDone = new ManualResetEventSlim(false);
                bool ownerDone = false;
                bool followerSawTile = false;
                bool reachedGate = false;
                bool followerReturnedEarly = false;
                Thread raceOwner = null;
                Thread raceFollower = null;
                try
                {
                    TestHooks.ThumbGenerateGate = delegate (string key)
                    {
                        ownerInside.Set();
                        releaseOwner.Wait(15000);
                    };
                    raceOwner = new Thread(delegate ()
                    {
                        ThumbCache.Generate(raceShot, 192, 108);
                        ownerDone = true;
                    });
                    raceOwner.IsBackground = true;
                    raceOwner.Start();
                    reachedGate = ownerInside.Wait(10000);
                    if (reachedGate)
                    {
                        raceFollower = new Thread(delegate ()
                        {
                            ThumbCache.Generate(raceShot, 192, 108);
                            followerSawTile = ThumbCache.Exists(raceShot, 192, 108);
                            followerDone.Set();
                        });
                        raceFollower.IsBackground = true;
                        raceFollower.Start();
                        // The old implementation finished this almost at once
                        // (no tile on disk). The fixed one is still parked.
                        followerReturnedEarly = followerDone.Wait(1500);
                    }
                }
                finally
                {
                    TestHooks.ThumbGenerateGate = null;
                    releaseOwner.Set();
                }
                bool ownerJoined = raceOwner != null && raceOwner.Join(20000);
                bool followerJoined = raceFollower != null && followerDone.Wait(20000);
                CheckCfg(ref pass, ref fail, "the background tile owner reaches the gate",
                    reachedGate && ownerJoined && ownerDone,
                    "gate=" + reachedGate + " joined=" + ownerJoined + " done=" + ownerDone);
                CheckCfg(ref pass, ref fail, "a second Generate for an in-flight tile waits instead of returning early",
                    reachedGate && followerJoined && !followerReturnedEarly,
                    "gate=" + reachedGate + " returnedEarly=" + followerReturnedEarly + " joined=" + followerJoined);
                CheckCfg(ref pass, ref fail, "the waiting Generate returns only once the tile exists",
                    followerJoined && followerSawTile && ThumbCache.Exists(raceShot, 192, 108),
                    "joined=" + followerJoined + " sawTile=" + followerSawTile);

                AppPaths.DataDirOverride = null;
                Config.IntervalMinutes = 10;
            }
            catch (Exception ex)
            {
                Log.Write("cfgtest error: " + ex);
                fail++;
            }
            finally
            {
                try { System.IO.Directory.Delete(dir, true); } catch { }
            }
            Log.Write("cfgtest: pass=" + pass + " fail=" + fail);
            Console.WriteLine("RESULT cfgtest pass=" + pass + " fail=" + fail);
            return fail == 0 ? 0 : 1;
        }

        private static void CheckCfg(ref int pass, ref int fail, string what, bool ok, string got)
        {
            if (ok)
            {
                pass++;
                Log.Write("cfgtest PASS " + what);
            }
            else
            {
                fail++;
                Log.Write("cfgtest FAIL " + what + " [got: " + got + "]");
                Console.WriteLine("FAIL " + what + " [got: " + got + "]");
            }
        }

        // Diagnostic:  WallpaperChanger.exe /langtest
        //
        // Builds the real window in one language, then switches to the others
        // through the same path the language drop-down uses, and reads every
        // page header and card caption back.
        //
        // This is the case /dpiwindow cannot cover: it photographs a window that
        // was built in a single language, so a header that never re-reads its
        // text looks perfect in every screenshot and is still wrong the moment
        // the user switches language - which is exactly how the page titles and
        // card captions shipped broken while every control around them followed.
        //
        // The config is redirected into a throwaway folder (the real ini is
        // never touched) and no window is shown.
        private static int RunLangTest()
        {
            int pass = 0, fail = 0;
            string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "wc-langtest-" + System.Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                System.IO.Directory.CreateDirectory(dir);
                AppPaths.DataDirOverride = dir;
                // The window constructor rotates the desktop when the source
                // list is non-empty and the current wallpaper is not from it,
                // and Config still carries the folders loaded at startup.
                // Building a window must never touch the live wallpaper.
                Config.Folders = new List<string>();
                Config.Language = Loc.Zh;
                Config.Save();
                Loc.SetLanguage(Loc.Zh);

                MainForm form = new MainForm();
                try
                {
                    // The overview page deliberately carries no header of its
                    // own, so it is not in this list: pages 1 and 2 are the
                    // sources and general pages.
                    string[] pageKeys = { null, "nav.sources", "nav.general" };
                    string[] noteKeys = { null, "src.page.note", "gen.page.note" };
                    string[] codes = { Loc.Zh, Loc.En, Loc.Ja };
                    string prevHeader = null;

                    // The badge beside 手动挑选壁纸 has to read "on · N" while the
                    // checked set is non-empty, and follow the language with it.
                    form.Test_SetManualPicked(2);

                    for (int step = 0; step < codes.Length; step++)
                    {
                        string code = codes[step];
                        if (step > 0) form.Test_SwitchLanguage(code);

                        CheckLang(ref pass, ref fail, code + ": Loc reports the language",
                            Loc.Language == code, "got " + Loc.Language);

                        for (int p = 1; p < pageKeys.Length; p++)
                        {
                            string wantT = Loc.T(pageKeys[p]);
                            string wantN = Loc.T(noteKeys[p]);
                            CheckLang(ref pass, ref fail, code + ": page " + p + " header follows",
                                form.Test_PageTitle(p) == wantT,
                                "[" + form.Test_PageTitle(p) + "] want [" + wantT + "]");
                            CheckLang(ref pass, ref fail, code + ": page " + p + " note follows",
                                form.Test_PageNote(p) == wantN,
                                "[" + form.Test_PageNote(p) + "] want [" + wantN + "]");
                        }

                        // "It equals Loc.T(...)" is not enough on its own: a
                        // string frozen in the build language also satisfies it
                        // on the first pass. It has to differ from the previous
                        // language as well.
                        if (prevHeader != null)
                        {
                            CheckLang(ref pass, ref fail,
                                code + ": the sources header really changed",
                                form.Test_PageTitle(1) != prevHeader,
                                "still [" + form.Test_PageTitle(1) + "]");
                        }
                        prevHeader = form.Test_PageTitle(1);

                        int cards = form.Test_CardCount;
                        CheckLang(ref pass, ref fail, code + ": the cards are registered",
                            cards >= 5, cards + " cards");
                        int bad = 0;
                        string badWhat = "";
                        for (int i = 0; i < cards; i++)
                        {
                            string tk = form.Test_CardTitleKey(i);
                            string nk = form.Test_CardNoteKey(i);
                            if (tk != null && form.Test_CardTitle(i) != Loc.T(tk))
                            {
                                bad++;
                                badWhat = "card " + i + " title [" + form.Test_CardTitle(i)
                                    + "] want [" + Loc.T(tk) + "]";
                            }
                            if (nk != null && form.Test_CardNote(i) != Loc.T(nk))
                            {
                                bad++;
                                badWhat = "card " + i + " note [" + form.Test_CardNote(i)
                                    + "] want [" + Loc.T(nk) + "]";
                            }
                        }
                        CheckLang(ref pass, ref fail, code + ": every card caption follows",
                            bad == 0, bad + " wrong, last: " + badWhat);

                        string wantBadge = Loc.F("src.manual.badge.on", 2);
                        CheckLang(ref pass, ref fail, code + ": the manual badge follows",
                            form.Test_ManualBadgeText == wantBadge,
                            "[" + form.Test_ManualBadgeText + "] want [" + wantBadge + "]");

                        // The dependent autostart row is a child label, not a
                        // card caption, so it needs its own replay in ApplyTexts.
                        CheckLang(ref pass, ref fail, code + ": the autostart tray option label follows",
                            form.Test_StartTrayTitle == Loc.T("gen.startup.minimize"),
                            "[" + form.Test_StartTrayTitle + "] want [" + Loc.T("gen.startup.minimize") + "]");
                        CheckLang(ref pass, ref fail, code + ": the autostart tray option note follows",
                            form.Test_StartTrayNote == Loc.T("gen.startup.minimize.note"),
                            "[" + form.Test_StartTrayNote + "] want [" + Loc.T("gen.startup.minimize.note") + "]");
                    }

                    // The off state, in whichever language the loop ended on.
                    form.Test_SetManualPicked(0);
                    CheckLang(ref pass, ref fail, "the manual badge reads off when empty",
                        form.Test_ManualBadgeText == Loc.T("src.manual.badge.off"),
                        "[" + form.Test_ManualBadgeText + "]");
                }
                finally
                {
                    form.Dispose();
                }
            }
            catch (Exception ex)
            {
                Log.Write("langtest error: " + ex);
                fail++;
            }
            finally
            {
                AppPaths.DataDirOverride = null;
                try { System.IO.Directory.Delete(dir, true); } catch { }
            }
            Log.Write("langtest: pass=" + pass + " fail=" + fail);
            Console.WriteLine("RESULT langtest pass=" + pass + " fail=" + fail);
            return fail == 0 ? 0 : 1;
        }

        private static void CheckLang(ref int pass, ref int fail, string what, bool ok, string got)
        {
            if (ok)
            {
                pass++;
                Log.Write("langtest PASS " + what);
            }
            else
            {
                fail++;
                Log.Write("langtest FAIL " + what + " [got: " + got + "]");
                Console.WriteLine("FAIL " + what + " [got: " + got + "]");
            }
        }

        // Diagnostic:  WallpaperChanger.exe /startuptest
        //
        // Covers the "Minimize to tray immediately on startup" row under
        // Start with Windows, entirely headless:
        //   - checked by default, greyed (switch AND both texts) while
        //     autostart is off;
        //   - switching autostart on enables it without changing its value,
        //     and the Startup shortcut written is the /tray form;
        //   - unchecking it while autostart is on rewrites that shortcut to no
        //     arguments, which still counts as autostart pointing here;
        //   - switching autostart off deletes the shortcut, greys the row again
        //     and keeps the stored choice for next time.
        // The shortcut is redirected to a throwaway folder through the
        // lnkPathOverride seam, so the real Startup folder is never touched.
        private static int RunStartupTest()
        {
            int pass = 0, fail = 0;
            string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "wc-startuptest-" + System.Guid.NewGuid().ToString("N").Substring(0, 8));
            string lnk = System.IO.Path.Combine(dir, "StartupProbe.lnk");
            string ini = System.IO.Path.Combine(dir, "WallpaperChanger.ini");
            System.Reflection.FieldInfo lnkField = typeof(AutoStartHelper).GetField("lnkPathOverride",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            object oldOverride = lnkField == null ? null : lnkField.GetValue(null);
            try
            {
                if (lnkField == null) throw new InvalidOperationException("AutoStartHelper.lnkPathOverride missing");
                System.IO.Directory.CreateDirectory(dir);
                AppPaths.DataDirOverride = dir;
                Config.Folders = new List<string>();
                Config.DisabledFolders = new List<string>();
                Config.ManualPicked = new List<string>();
                Config.AutoStart = false;
                Config.AutoStartMinimized = true;
                Config.CheckUpdates = false;
                Config.Hotkey = -1;
                Config.HotkeyPrev = -1;
                Config.Language = Loc.Zh;
                Loc.SetLanguage(Loc.Zh);
                Config.Save();
                lnkField.SetValue(null, lnk);

                MainForm form = new MainForm();
                try
                {
                    CheckStartup(ref pass, ref fail, "the option is checked by default",
                        form.Test_StartTrayChecked && Config.AutoStartMinimized,
                        "checked=" + form.Test_StartTrayChecked + " config=" + Config.AutoStartMinimized);
                    CheckStartup(ref pass, ref fail, "autostart is off in the fresh sandbox",
                        !form.Test_AutoStartChecked && !Config.AutoStart,
                        "switch=" + form.Test_AutoStartChecked + " config=" + Config.AutoStart);
                    CheckStartup(ref pass, ref fail, "the option is greyed while autostart is off",
                        !form.Test_StartTrayEnabled && !form.Test_StartTrayTextsEnabled,
                        "switchEnabled=" + form.Test_StartTrayEnabled + " textsEnabled=" + form.Test_StartTrayTextsEnabled);
                    CheckStartup(ref pass, ref fail, "the row texts are in the active language",
                        form.Test_StartTrayTitle == Loc.T("gen.startup.minimize")
                            && form.Test_StartTrayNote == Loc.T("gen.startup.minimize.note"),
                        "[" + form.Test_StartTrayTitle + "] [" + form.Test_StartTrayNote + "]");
                    CheckStartup(ref pass, ref fail, "no shortcut exists while autostart is off",
                        !System.IO.File.Exists(lnk), lnk);

                    // ---- turn Start with Windows on (same handler as a click)
                    form.Test_SetAutoStart(true);
                    CheckStartup(ref pass, ref fail, "turning autostart on enables the row",
                        form.Test_StartTrayEnabled && form.Test_StartTrayTextsEnabled,
                        "switchEnabled=" + form.Test_StartTrayEnabled + " textsEnabled=" + form.Test_StartTrayTextsEnabled);
                    CheckStartup(ref pass, ref fail, "enabling autostart keeps the stored choice",
                        form.Test_StartTrayChecked && Config.AutoStartMinimized,
                        "checked=" + form.Test_StartTrayChecked + " config=" + Config.AutoStartMinimized);
                    CheckStartup(ref pass, ref fail, "the shortcut exists and points at this copy",
                        System.IO.File.Exists(lnk) && AutoStartHelper.AutoStartPointsHere(), lnk);
                    string arg = AutoStartHelper.Test_ReadShortcutArguments(lnk);
                    CheckStartup(ref pass, ref fail, "checked writes the /tray launch mode",
                        arg == AutoStartHelper.TrayArgument, "[" + arg + "]");
                    string text = System.IO.File.ReadAllText(ini, System.Text.Encoding.UTF8);
                    CheckStartup(ref pass, ref fail, "auto_start=1 and autostart_minimized=1 are saved",
                        text.Contains("auto_start=1") && text.Contains("autostart_minimized=1"), text);

                    // ---- uncheck it while autostart stays on
                    form.Test_SetStartTray(false);
                    arg = AutoStartHelper.Test_ReadShortcutArguments(lnk);
                    CheckStartup(ref pass, ref fail, "unchecking rewrites the shortcut with no arguments",
                        arg != null && arg.Trim().Length == 0, "[" + arg + "]");
                    CheckStartup(ref pass, ref fail, "the argument-less shortcut still counts as autostart here",
                        AutoStartHelper.AutoStartPointsHere(), "not recognized");
                    text = System.IO.File.ReadAllText(ini, System.Text.Encoding.UTF8);
                    CheckStartup(ref pass, ref fail, "autostart stays on and the launch mode saves off",
                        text.Contains("auto_start=1") && text.Contains("autostart_minimized=0"), text);
                    Config.AutoStart = false;
                    Config.AutoStartMinimized = true;
                    Config.Load();
                    CheckStartup(ref pass, ref fail, "reloading the ini reads the unchecked choice back",
                        Config.AutoStart && !Config.AutoStartMinimized,
                        "auto_start=" + Config.AutoStart + " autostart_minimized=" + Config.AutoStartMinimized);

                    // ---- check it again
                    form.Test_SetStartTray(true);
                    arg = AutoStartHelper.Test_ReadShortcutArguments(lnk);
                    CheckStartup(ref pass, ref fail, "checking again restores the /tray launch mode",
                        arg == AutoStartHelper.TrayArgument, "[" + arg + "]");

                    // ---- turn Start with Windows off
                    form.Test_SetAutoStart(false);
                    CheckStartup(ref pass, ref fail, "turning autostart off removes the shortcut",
                        !System.IO.File.Exists(lnk), "still exists");
                    CheckStartup(ref pass, ref fail, "the row is greyed again and still shows checked",
                        !form.Test_StartTrayEnabled && !form.Test_StartTrayTextsEnabled
                            && form.Test_StartTrayChecked && Config.AutoStartMinimized,
                        "switchEnabled=" + form.Test_StartTrayEnabled + " textsEnabled=" + form.Test_StartTrayTextsEnabled
                            + " checked=" + form.Test_StartTrayChecked + " config=" + Config.AutoStartMinimized);
                    text = System.IO.File.ReadAllText(ini, System.Text.Encoding.UTF8);
                    CheckStartup(ref pass, ref fail, "turning autostart off keeps the stored launch mode on disk",
                        text.Contains("auto_start=0") && text.Contains("autostart_minimized=1"), text);

                    // ---- reopen as the next launch would, still with autostart off
                    MainForm reopened = new MainForm();
                    try
                    {
                        CheckStartup(ref pass, ref fail, "reopened with autostart off: greyed, checked, remembered",
                            !reopened.Test_AutoStartChecked && !reopened.Test_StartTrayEnabled
                                && !reopened.Test_StartTrayTextsEnabled && reopened.Test_StartTrayChecked
                                && Config.AutoStartMinimized,
                            "auto=" + reopened.Test_AutoStartChecked + " enabled=" + reopened.Test_StartTrayEnabled
                                + " checked=" + reopened.Test_StartTrayChecked);
                    }
                    finally
                    {
                        reopened.Dispose();
                    }
                }
                finally
                {
                    form.Dispose();
                }

                // ---- an unchecked preference also survives the greyed state
                Config.AutoStart = false;
                Config.AutoStartMinimized = false;
                Config.Save();
                MainForm rememberedOff = new MainForm();
                try
                {
                    CheckStartup(ref pass, ref fail, "an unchecked choice is remembered while greyed",
                        !rememberedOff.Test_AutoStartChecked && !rememberedOff.Test_StartTrayEnabled
                            && !rememberedOff.Test_StartTrayChecked && !Config.AutoStartMinimized,
                        "enabled=" + rememberedOff.Test_StartTrayEnabled + " checked=" + rememberedOff.Test_StartTrayChecked);
                    rememberedOff.Test_SetAutoStart(true);
                    string arg = AutoStartHelper.Test_ReadShortcutArguments(lnk);
                    CheckStartup(ref pass, ref fail, "re-enabling autostart honors the remembered unchecked choice",
                        rememberedOff.Test_StartTrayEnabled && !rememberedOff.Test_StartTrayChecked
                            && arg != null && arg.Trim().Length == 0,
                        "enabled=" + rememberedOff.Test_StartTrayEnabled + " checked=" + rememberedOff.Test_StartTrayChecked
                            + " args=[" + arg + "]");
                }
                finally
                {
                    rememberedOff.Dispose();
                }
            }
            catch (Exception ex)
            {
                Log.Write("startuptest error: " + ex);
                Console.WriteLine("FAIL startuptest exception: " + ex.Message);
                fail++;
            }
            finally
            {
                if (lnkField != null) lnkField.SetValue(null, oldOverride);
                AppPaths.DataDirOverride = null;
                try { System.IO.Directory.Delete(dir, true); } catch { }
            }
            Log.Write("startuptest: pass=" + pass + " fail=" + fail);
            Console.WriteLine("RESULT startuptest pass=" + pass + " fail=" + fail);
            return fail == 0 ? 0 : 1;
        }

        private static void CheckStartup(ref int pass, ref int fail, string what, bool ok, string got)
        {
            if (ok)
            {
                pass++;
                Log.Write("startuptest PASS " + what);
            }
            else
            {
                fail++;
                Log.Write("startuptest FAIL " + what + " [got: " + got + "]");
                Console.WriteLine("FAIL " + what + " [got: " + got + "]");
            }
        }

        // Diagnostic:  WallpaperChanger.exe /pausetest
        //
        // The reported bug: pause rotation, restart the app, and rotation is
        // running again. TogglePause used to stop only the in-memory timer, so
        // nothing about the pause reached the ini. These assertions cover the
        // whole chain: the new key's default and parsing, the immediate write
        // when pausing, the real window's timer state after a reopen
        // (constructor -> Config.Load -> RestartTimer), and resuming again.
        // Headless: no window is shown and no wallpaper is applied (the
        // sources are throwaway stub files and DiagnosticRun skips the
        // constructor's start-up swap). The real ini is never touched.
        private static int RunPauseTest()
        {
            int pass = 0, fail = 0;
            string dir = Path.Combine(Path.GetTempPath(),
                "wc-pausetest-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                string cfg = Path.Combine(dir, "cfg");
                string shots = Path.Combine(dir, "shots");
                Directory.CreateDirectory(cfg);
                Directory.CreateDirectory(shots);
                MakeFile(shots, "one.jpg", 64, new DateTime(2026, 1, 1));
                MakeFile(shots, "two.jpg", 64, new DateTime(2026, 1, 2));
                AppPaths.DataDirOverride = cfg;
                string ini = Path.Combine(cfg, "WallpaperChanger.ini");
                System.Text.UTF8Encoding utf8 = new System.Text.UTF8Encoding(false);

                // ---- the key's default, accepted spellings and fallbacks
                File.WriteAllText(ini, "interval_minutes=10\r\n", utf8);
                Config.RotationPaused = true;   // stale memory must not win over the file
                Config.Load();
                CheckPause(ref pass, ref fail, "a config without rotation_paused= reads as rotating",
                    !Config.RotationPaused, "paused");

                foreach (string junk in new string[] { "", "0", "false", "abc", "2" })
                {
                    File.WriteAllText(ini, "rotation_paused=" + junk + "\r\n", utf8);
                    Config.RotationPaused = true;
                    Config.Load();
                    CheckPause(ref pass, ref fail, "rotation_paused=" + junk + " does not pause",
                        !Config.RotationPaused, "paused");
                }
                foreach (string on in new string[] { "1", "true", "True" })
                {
                    File.WriteAllText(ini, "rotation_paused=" + on + "\r\n", utf8);
                    Config.RotationPaused = false;
                    Config.Load();
                    CheckPause(ref pass, ref fail, "rotation_paused=" + on + " reads as paused",
                        Config.RotationPaused, "rotating");
                }

                // ---- the key round-trips through Save
                foreach (bool want in new bool[] { false, true })
                {
                    Config.Folders = new List<string>();
                    Config.RotationPaused = want;
                    Config.Save();
                    string text = File.ReadAllText(ini, System.Text.Encoding.UTF8);
                    CheckPause(ref pass, ref fail, "Save writes rotation_paused=" + (want ? "1" : "0"),
                        text.Contains("rotation_paused=" + (want ? "1" : "0")), text);
                    Config.RotationPaused = !want;
                    Config.Load();
                    CheckPause(ref pass, ref fail, "rotation_paused=" + (want ? "1" : "0") + " survives a save/load",
                        Config.RotationPaused == want, "got " + (Config.RotationPaused ? "paused" : "rotating"));
                }

                // ---- pausing a live window persists at once, with no footer save
                SeedPauseSandbox(shots, false);
                MainForm form = new MainForm();
                try
                {
                    CheckPause(ref pass, ref fail, "a fresh rotating config starts with the timer running",
                        form.Test_Rotating, "timer stopped");
                    CheckPause(ref pass, ref fail, "while rotating the tray menu offers pause",
                        form.Test_PauseMenuText == Loc.T("tray.pause"), "[" + form.Test_PauseMenuText + "]");

                    form.Test_TogglePause();
                    CheckPause(ref pass, ref fail, "pressing pause stops the timer",
                        !form.Test_Rotating, "timer still running");
                    CheckPause(ref pass, ref fail, "pressing pause records the user's choice in memory",
                        Config.RotationPaused, "rotation_paused=false");
                    CheckPause(ref pass, ref fail, "pressing pause writes rotation_paused=1 straight away",
                        File.ReadAllText(ini, System.Text.Encoding.UTF8).Contains("rotation_paused=1"),
                        File.ReadAllText(ini, System.Text.Encoding.UTF8));
                    CheckPause(ref pass, ref fail, "the tray menu switches to resume while paused",
                        form.Test_PauseMenuText == Loc.T("tray.resume"), "[" + form.Test_PauseMenuText + "]");
                    CheckPause(ref pass, ref fail, "the rail card shows paused",
                        !form.Test_RailRotating, "rail still rotating");
                }
                finally
                {
                    form.Dispose();
                }

                // ---- a restart must stay paused (the reported bug)
                Config.RotationPaused = false;   // forget it: only the ini can bring it back
                MainForm reopened = new MainForm();
                try
                {
                    CheckPause(ref pass, ref fail, "a restart loads rotation_paused=1 from the ini",
                        Config.RotationPaused, "rotating");
                    CheckPause(ref pass, ref fail, "a restarted paused session does not start the timer",
                        !reopened.Test_Rotating, "timer running");
                    CheckPause(ref pass, ref fail, "a restarted paused session says resume in the tray",
                        reopened.Test_PauseMenuText == Loc.T("tray.resume"), "[" + reopened.Test_PauseMenuText + "]");
                    CheckPause(ref pass, ref fail, "a restarted paused session shows paused on the rail",
                        !reopened.Test_RailRotating, "rail rotating");

                    // ---- resuming is remembered the same way
                    reopened.Test_TogglePause();
                    CheckPause(ref pass, ref fail, "resuming starts the timer again",
                        reopened.Test_Rotating, "timer stopped");
                    CheckPause(ref pass, ref fail, "resuming clears the pause in memory",
                        !Config.RotationPaused, "still paused");
                    CheckPause(ref pass, ref fail, "resuming writes rotation_paused=0 straight away",
                        File.ReadAllText(ini, System.Text.Encoding.UTF8).Contains("rotation_paused=0"),
                        File.ReadAllText(ini, System.Text.Encoding.UTF8));
                    CheckPause(ref pass, ref fail, "resuming switches the tray menu back to pause",
                        reopened.Test_PauseMenuText == Loc.T("tray.pause"), "[" + reopened.Test_PauseMenuText + "]");
                    CheckPause(ref pass, ref fail, "resuming shows rotating on the rail",
                        reopened.Test_RailRotating, "rail paused");
                }
                finally
                {
                    reopened.Dispose();
                }

                Config.RotationPaused = true;   // stale value again; the ini says rotating now
                MainForm resumed = new MainForm();
                try
                {
                    CheckPause(ref pass, ref fail, "a restart after resuming loads rotation_paused=0",
                        !Config.RotationPaused, "still paused");
                    CheckPause(ref pass, ref fail, "a restart after resuming runs the timer",
                        resumed.Test_Rotating, "timer stopped");
                }
                finally
                {
                    resumed.Dispose();
                }

                // ---- configs written before this key existed keep rotating
                File.WriteAllText(ini,
                    "folder=" + shots + "\r\ninterval_minutes=10\r\n", utf8);
                Config.RotationPaused = true;
                Config.LastApplied = "";
                MainForm upgraded = new MainForm();
                try
                {
                    CheckPause(ref pass, ref fail, "an old config without the key still rotates",
                        !Config.RotationPaused && upgraded.Test_Rotating,
                        "paused=" + Config.RotationPaused + " timer=" + upgraded.Test_Rotating);
                    CheckPause(ref pass, ref fail, "the upgraded config is rewritten with rotation_paused=0",
                        File.ReadAllText(ini, System.Text.Encoding.UTF8).Contains("rotation_paused=0"),
                        File.ReadAllText(ini, System.Text.Encoding.UTF8));
                }
                finally
                {
                    upgraded.Dispose();
                }
            }
            catch (Exception ex)
            {
                Log.Write("pausetest error: " + ex);
                Console.WriteLine("FAIL pausetest exception: " + ex.Message);
                fail++;
            }
            finally
            {
                AppPaths.DataDirOverride = null;
                try { System.IO.Directory.Delete(dir, true); } catch { }
            }
            Log.Write("pausetest: pass=" + pass + " fail=" + fail);
            Console.WriteLine("RESULT pausetest pass=" + pass + " fail=" + fail);
            return fail == 0 ? 0 : 1;
        }

        // A throwaway sandbox with real (stub) pictures so HasValidFolders is
        // true and the rotate timer has something it is allowed to start over.
        private static void SeedPauseSandbox(string shots, bool paused)
        {
            Config.Folders = new List<string>(new string[] { shots });
            Config.DisabledFolders = new List<string>();
            Config.ManualPicked = new List<string>();
            Config.IntervalMinutes = 1440;
            Config.RotateOrder = 0;
            Config.AutoStart = false;
            Config.AutoStartMinimized = true;
            Config.CheckUpdates = false;
            Config.Hotkey = -1;
            Config.HotkeyPrev = -1;
            Config.LastApplied = "";
            Config.Language = Loc.Zh;
            Config.RotationPaused = paused;
            Loc.SetLanguage(Loc.Zh);
            Config.Save();
        }

        private static void CheckPause(ref int pass, ref int fail, string what, bool ok, string got)
        {
            if (ok)
            {
                pass++;
                Log.Write("pausetest PASS " + what);
            }
            else
            {
                fail++;
                Log.Write("pausetest FAIL " + what + " [got: " + got + "]");
                Console.WriteLine("FAIL " + what + " [got: " + got + "]");
            }
        }

        // An ini exactly as a build without rotate_order= wrote it.
        private static void WriteLegacyIni(string cfgDir, string randomValue)
        {
            System.IO.Directory.CreateDirectory(cfgDir);
            string path = System.IO.Path.Combine(cfgDir, "WallpaperChanger.ini");
            System.IO.File.WriteAllText(path,
                "; legacy config, no rotate_order key\nrandom=" + randomValue + "\ninterval_minutes=10\n",
                new System.Text.UTF8Encoding(false));
        }

        private static string NameOf(string path)
        {
            return path == null ? "<null>" : System.IO.Path.GetFileName(path);
        }

        private static string NamesOf(List<string> paths)
        {
            List<string> names = new List<string>();
            foreach (string p in paths) names.Add(NameOf(p));
            return string.Join(",", names.ToArray());
        }

        private static void CheckOrder(ref int pass, ref int fail, string what, bool ok, string got)
        {
            if (ok)
            {
                pass++;
                Log.Write("ordertest PASS " + what);
            }
            else
            {
                fail++;
                Log.Write("ordertest FAIL " + what + " [got: " + got + "]");
                Console.WriteLine("FAIL " + what + " [got: " + got + "]");
            }
        }

        private static void MakeFile(string dir, string name, int size, DateTime modified)
        {
            string p = System.IO.Path.Combine(dir, name);
            byte[] data = new byte[size];
            // JPEG magic, so ImageScanner's header check accepts the file.
            data[0] = 0xFF; data[1] = 0xD8; data[2] = 0xFF;
            System.IO.File.WriteAllBytes(p, data);
            System.IO.File.SetLastWriteTimeUtc(p, modified.ToUniversalTime());
        }

        private static string Join(List<string> items)
        {
            return string.Join(",", items.ToArray());
        }

        private static void Check(ref int pass, ref int fail, string what, bool ok, string got)
        {
            if (ok)
            {
                pass++;
                Log.Write("pickertest PASS " + what);
            }
            else
            {
                fail++;
                Log.Write("pickertest FAIL " + what + " [got: " + got + "]");
                Console.WriteLine("FAIL " + what + " [got: " + got + "]");
            }
        }

        // The size/date sorts read their metadata on a worker thread and marshal
        // the result back, so the flag is polled while pumping messages.
        private static void WaitForMeta(ManualPickerForm form)
        {
            for (int i = 0; i < 150; i++)
            {
                if (form.Test_MetaComplete && !form.Test_MetaLoading)
                {
                    form.Test_Sort();      // what OnMetaLoaded does
                    return;
                }
                System.Threading.Thread.Sleep(100);
                System.Windows.Forms.Application.DoEvents();
            }
            Log.Write("pickertest: timed out waiting for file metadata");
        }

        // Diagnostic:  WallpaperChanger.exe /dpitest [targetDpi]
        // Moves the window between monitors with different scaling - the "drag it
        // to the 4K screen" case - and reports the DPI every layer believes it is
        // on. If a child reports a different DPI than its parent, the child is
        // painted at one scale inside a box laid out at another, which is how the
        // text ends up overlapping the controls.
        // Diagnostic:  WallpaperChanger.exe /dpiwindow <targetDpi> <pngPath>
        // Opens the real window on the monitor with that scaling, waits for the
        // layout to settle, and writes a PNG of it. This is the honest way to
        // look at a 150% window from a process that is not itself on that
        // monitor: the coordinate spaces of a caller sitting on a 100% screen do
        // not describe the 4K window at all.
        private static int RunDpiWindow(int targetDpi, string pngPath, int pageIndex, string themeArg = "", string seedFolder = "", string langArg = "", string startupPreview = "")
        {
            BeginDiagnosticSandbox();
            try
            {
                System.Windows.Forms.Screen target = FindMonitorAtDpi(targetDpi);
                if (target == null)
                {
                    Log.Write("dpiwindow: no monitor at " + targetDpi + " DPI");
                    return 2;
                }
                // Seed the sandbox ini before MainForm reads it. The folder is
                // only listed and counted; the constructor's auto-swap is
                // disabled for diagnostic runs, so the desktop stays untouched.
                bool seeded = !string.IsNullOrEmpty(seedFolder) && System.IO.Directory.Exists(seedFolder);
                if (seeded)
                {
                    Config.Folders = new List<string>(new string[] { seedFolder });
                    Config.DisabledFolders = new List<string>();
                    Config.Save();
                }
                MainForm form = new MainForm();
                // Optional explicit palette: the sandbox config has no theme=
                // so both themes have to be photographable without touching
                // the live settings file.
                if (themeArg == "dark" || themeArg == "light")
                {
                    System.Reflection.MethodInfo setTheme = typeof(MainForm).GetMethod("SetThemeMode",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                    if (setTheme != null)
                    {
                        setTheme.Invoke(form, new object[] {
                            themeArg == "dark" ? AppTheme.Dark : AppTheme.Light });
                        Pump(250);
                    }
                }
                form.StartPosition = FormStartPosition.Manual;
                form.Location = new System.Drawing.Point(target.Bounds.X + 60, target.Bounds.Y + 60);
                form.Show();
                Pump(2000);

                if (langArg == Loc.Zh || langArg == Loc.En || langArg == Loc.Ja)
                {
                    // Drive the product's own language switch so CJK labels are
                    // photographed through the same relayout path a user gets.
                    typeof(MainForm).GetMethod("Test_SwitchLanguage",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                        .Invoke(form, new object[] { langArg });
                    Pump(500);
                }

                if (seeded)
                {
                    // Push sample history only after the handle exists: the
                    // thumbnail tasks call back through SafeUi.
                    try
                    {
                        List<string> shots = ImageScanner.Scan(seedFolder, false);
                        System.Reflection.MethodInfo push = typeof(MainForm).GetMethod("PushHistory",
                            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                        if (shots != null && push != null)
                        {
                            shots.Sort(StringComparer.OrdinalIgnoreCase);
                            int from = Math.Max(0, shots.Count - 5);
                            for (int i = from; i < shots.Count; i++) push.Invoke(form, new object[] { shots[i] });
                            System.Reflection.MethodInfo now = typeof(MainForm).GetMethod("RefreshNowCard",
                                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                            if (now != null) now.Invoke(form, null);
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Write("dpiwindow: seed failed: " + ex.Message);
                    }
                    Pump(1600);
                }

                // Optional page switch (0 overview / 1 sources / 2 general).
                // ShowPage is private - it is the rail's own path, and calling
                // it is what makes the page lay itself out at the live DPI.
                if (pageIndex >= 0)
                {
                    System.Reflection.MethodInfo m = typeof(MainForm).GetMethod("ShowPage",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                    if (m != null)
                    {
                        m.Invoke(form, new object[] { pageIndex });
                        Pump(500);
                        Log.Write("dpiwindow: page=" + pageIndex);
                    }
                }

                // Screenshot-only preview of the enabled startup row; plain
                // /dpiwindow runs keep the sandbox default (autostart off, so
                // the dependent tray option is greyed).
                if (startupPreview == "on" || startupPreview == "on-off")
                {
                    form.Test_PreviewStartupSwitches(true, startupPreview == "on");
                    Pump(500);
                }

                Log.Write("dpiwindow: " + target.DeviceName + " formDpi=" + form.DeviceDpi
                    + " size=" + form.Width + "x" + form.Height
                    + " fontPx=" + (form.Font.SizeInPoints * form.DeviceDpi / 72.0).ToString("0.0"));

                using (System.Drawing.Bitmap bmp = new System.Drawing.Bitmap(form.Width, form.Height))
                {
                    bool ok = false;
                    using (System.Drawing.Graphics g = System.Drawing.Graphics.FromImage(bmp))
                    {
                        IntPtr hdc = g.GetHdc();
                        try { ok = PrintWindow(form.Handle, hdc, 2); }
                        finally { g.ReleaseHdc(hdc); }
                    }
                    bmp.Save(pngPath, System.Drawing.Imaging.ImageFormat.Png);
                    Log.Write("dpiwindow: saved " + pngPath + " (" + bmp.Width + "x" + bmp.Height + ", ok=" + ok + ")");
                }
                // Accessibility verification needs to drive the real diagnostic
                // window after its screenshot is written.  Only an explicit
                // dwell keeps this otherwise one-shot sandbox instance alive.
                int holdMs;
                if (int.TryParse(Environment.GetEnvironmentVariable("WC_DIAG_HOLD_MS"), out holdMs) && holdMs > 0)
                {
                    holdMs = Math.Min(holdMs, 600000);
                    Log.Write("dpiwindow: holding " + holdMs + " ms for external inspection");
                    Pump(holdMs);
                }
                form.Dispose();
                return 0;
            }
            catch (Exception ex)
            {
                Log.Write("dpiwindow error: " + ex);
                return 1;
            }
        }

        private static System.Windows.Forms.Screen FindMonitorAtDpi(int targetDpi)
        {
            foreach (System.Windows.Forms.Screen s in System.Windows.Forms.Screen.AllScreens)
            {
                IntPtr mon = MonitorFromPoint(new POINT
                {
                    X = s.Bounds.X + s.Bounds.Width / 2,
                    Y = s.Bounds.Y + s.Bounds.Height / 2
                }, 0);
                uint dx = 0, dy = 0;
                if (mon != IntPtr.Zero && GetDpiForMonitor(mon, 0, out dx, out dy) == 0
                    && (int)dx == targetDpi)
                {
                    return s;
                }
            }
            return null;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);

        private static int RunDpiTest(int targetDpi)
        {
            BeginDiagnosticSandbox();
            try
            {
                MainForm form = new MainForm();
                form.StartPosition = FormStartPosition.Manual;
                System.Windows.Forms.Screen target = null;
                foreach (System.Windows.Forms.Screen s in System.Windows.Forms.Screen.AllScreens)
                {
                    IntPtr mon = MonitorFromPoint(new POINT
                    {
                        X = s.Bounds.X + s.Bounds.Width / 2,
                        Y = s.Bounds.Y + s.Bounds.Height / 2
                    }, 0);
                    uint dx = 0, dy = 0;
                    if (mon != IntPtr.Zero && GetDpiForMonitor(mon, 0, out dx, out dy) == 0
                        && (int)dx == targetDpi)
                    {
                        target = s;
                        break;
                    }
                }
                if (target == null)
                {
                    Log.Write("dpitest: no monitor at " + targetDpi + " DPI");
                    return 2;
                }

                form.Location = new System.Drawing.Point(target.Bounds.X + 60, target.Bounds.Y + 60);
                form.Show();
                Pump(1200);
                Report(form, "on " + target.DeviceName + " (want " + targetDpi + " DPI)");

                foreach (System.Windows.Forms.Screen s in System.Windows.Forms.Screen.AllScreens)
                {
                    if (s.DeviceName == target.DeviceName) continue;
                    form.Location = new System.Drawing.Point(s.Bounds.X + 60, s.Bounds.Y + 60);
                    Pump(1200);
                    Report(form, "moved to " + s.DeviceName);
                    form.Location = new System.Drawing.Point(target.Bounds.X + 60, target.Bounds.Y + 60);
                    Pump(1200);
                    Report(form, "moved back to " + target.DeviceName);
                    break;
                }

                form.Dispose();
                return 0;
            }
            catch (Exception ex)
            {
                Log.Write("dpitest error: " + ex);
                return 1;
            }
        }

        private static void Report(MainForm form, string label)
        {
            System.Windows.Forms.Control content = Field<System.Windows.Forms.Control>(form, "content");
            System.Windows.Forms.Control prev = Field<System.Windows.Forms.Control>(form, "btnPrev");
            System.Windows.Forms.Control next = Field<System.Windows.Forms.Control>(form, "btnNext");
            System.Windows.Forms.Control hero = Field<System.Windows.Forms.Control>(form, "nowPreview");
            Log.Write(string.Format(
                "dpitest {0}: formDpi={1} size={2}x{3} fontPx={4:0.0} | content={5}x{6} dpi={7} | prev={8}x{9} dpi={10} | next={11}x{12} | preview={13}x{14} dpi={15}",
                label, form.DeviceDpi, form.Width, form.Height,
                form.Font.SizeInPoints * form.DeviceDpi / 72.0,
                content == null ? -1 : content.Width, content == null ? -1 : content.Height,
                content == null ? -1 : content.DeviceDpi,
                prev == null ? -1 : prev.Width, prev == null ? -1 : prev.Height,
                prev == null ? -1 : prev.DeviceDpi,
                next == null ? -1 : next.Width, next == null ? -1 : next.Height,
                hero == null ? -1 : hero.Width, hero == null ? -1 : hero.Height,
                hero == null ? -1 : hero.DeviceDpi));
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct POINT { public int X, Y; }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(POINT pt, uint flags);

        [System.Runtime.InteropServices.DllImport("shcore.dll")]
        private static extern int GetDpiForMonitor(IntPtr mon, int type, out uint x, out uint y);

        private static T Field<T>(object o, string name) where T : class
        {
            System.Reflection.FieldInfo fi = o.GetType().GetField(name,
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Public);
            return fi == null ? null : fi.GetValue(o) as T;
        }

        private static int RunSilentApply(string target)
        {
            try
            {
                string path = null;
                if (!string.IsNullOrEmpty(target))
                {
                    if (Directory.Exists(target))
                    {
                        var imgs = ImageScanner.Scan(target, Config.Recursive);
                        if (imgs.Count == 0) return 3;
                        path = imgs[new Random().Next(imgs.Count)];
                    }
                    else if (File.Exists(target))
                    {
                        // Existing is not the same as being a wallpaper. Without
                        // this check a text file with a picture name reached the
                        // engine, the engine reported success, and the caller got
                        // exit code 0 for a desktop that never changed.
                        if (!ImageScanner.LooksLikeImage(target)) return 2;
                        path = target;
                    }
                    else
                    {
                        return 2;
                    }
                }
                else if (Config.EnabledFolders().Count > 0)
                {
                    var imgs = ImageScanner.ScanMany(Config.EnabledFolders(), Config.Recursive);
                    if (imgs.Count == 0) return 3;
                    path = imgs[new Random().Next(imgs.Count)];
                }
                else
                {
                    // No argument and no configured source is "no picture to
                    // apply" (3), not "bad argument" (2): the caller passed
                    // nothing wrong, there is simply nothing to show.
                    return 3;
                }

                bool ok = WallpaperEngine.Apply(path, Config.Style);
                if (ok) Log.Write("silent apply: " + path);
                return ok ? 0 : 1;
            }
            catch (Exception ex)
            {
                Log.Write("silent apply error: " + ex.Message);
                return 1;
            }
        }

        // ---- update diagnostics --------------------------------------------

        // Offline: everything the upgrader decides before it touches the
        // network. The manifest fixtures use the latest.json schema the app
        // reads from GitHub Release assets, so a changed schema fails here
        // instead of at "no update found" on a user's machine.
        private static int RunUpdateTest()
        {
            int pass = 0, fail = 0;
            try
            {
                string[] cases = {
                    "2.0.11<2.0.12", "2.0.9<2.0.10", "2.1=2.1.0", "2.10>2.9",
                    "v2.0.12=2.0.12", "2.0.12<2.0.12.1", "2.0.0>2.0.0-beta"
                };
                foreach (string c in cases)
                {
                    int sep = c.IndexOfAny(new char[] { '<', '=', '>' });
                    string a = c.Substring(0, sep);
                    string op = c.Substring(sep, 1);
                    string b = c.Substring(sep + 1);
                    int cmp = Updater.CompareVersions(a, b);
                    bool ok = op == "<" ? cmp < 0 : op == "=" ? cmp == 0 : cmp > 0;
                    CheckUpdate(ref pass, ref fail, "compare " + c, ok, "cmp=" + cmp);
                }

                CheckUpdate(ref pass, ref fail, "normalize v-prefix",
                    Updater.NormalizeVersion("v2.0.12") == "2.0.12",
                    Updater.NormalizeVersion("v2.0.12"));
                CheckUpdate(ref pass, ref fail, "normalize build metadata",
                    Updater.NormalizeVersion("2.0.12+abc") == "2.0.12",
                    Updater.NormalizeVersion("2.0.12+abc"));

                const string shaAbc =
                    "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
                string abc = Updater.Sha256Hex(System.Text.Encoding.UTF8.GetBytes("abc"));
                CheckUpdate(ref pass, ref fail, "sha256 of abc", abc == shaAbc, abc);
                CheckUpdate(ref pass, ref fail, "digest prefixes the algorithm",
                    Updater.DigestHex("sha256:" + shaAbc) == shaAbc,
                    Updater.DigestHex("sha256:" + shaAbc));
                CheckUpdate(ref pass, ref fail, "bare sha256 hex is accepted",
                    Updater.DigestHex(shaAbc.ToUpperInvariant()) == shaAbc,
                    Updater.DigestHex(shaAbc.ToUpperInvariant()));
                CheckUpdate(ref pass, ref fail, "digest rejects other algorithms",
                    Updater.DigestHex("sha512:" + shaAbc) == "",
                    Updater.DigestHex("sha512:" + shaAbc));
                CheckUpdate(ref pass, ref fail, "digest rejects malformed hex",
                    Updater.DigestHex("sha256:" + new string('z', 64)) == "",
                    Updater.DigestHex("sha256:" + new string('z', 64)));
                CheckUpdate(ref pass, ref fail, "digest matches case-insensitively",
                    Updater.DigestMatches("sha256:" + shaAbc.ToUpperInvariant(), shaAbc),
                    "mismatch");

                CheckUpdate(ref pass, ref fail, "canonical installer name derives from version",
                    Updater.CanonicalInstallerName("v3.0.4") == "WallpaperChanger-v3.0.4-win-x64.exe",
                    Updater.CanonicalInstallerName("v3.0.4"));

                CheckUpdate(ref pass, ref fail, "manifest endpoint is the fixed static URL",
                    Updater.ManifestUrl == "https://github.com/tiny-andr/WallpaperChanger/releases/latest/download/latest.json",
                    Updater.ManifestUrl);

                string json = "{"
                    + "\"version\":\"3.0.3\","
                    + "\"notes\":\"line 1\\nline 2\","
                    + "\"page_url\":\"https://github.com/tiny-andr/WallpaperChanger/releases/tag/v3.0.3\","
                    + "\"assets\":{"
                    + "\"windows-arm64\":{\"name\":\"WallpaperChanger-v3.0.3-win-arm64.exe\","
                    + "\"url\":\"https://example.com/arm64.exe\",\"size\":111,"
                    + "\"sha256\":\"" + new string('b', 64) + "\"},"
                    + "\"windows-x64\":{\"name\":\"WallpaperChanger-v3.0.3-win-x64.exe\","
                    + "\"url\":\"https://github.com/tiny-andr/WallpaperChanger/releases/download/v3.0.3/WallpaperChanger-v3.0.3-win-x64.exe\","
                    + "\"size\":66631520,\"sha256\":\"" + shaAbc + "\"}"
                    + "}}";
                UpdateInfo info = Updater.ParseManifestJson(json);
                CheckUpdate(ref pass, ref fail, "manifest version is read",
                    info.Version == "3.0.3", info.Version);
                CheckUpdate(ref pass, ref fail, "manifest notes are read",
                    info.Notes == "line 1\nline 2", info.Notes);
                CheckUpdate(ref pass, ref fail, "manifest windows-x64 asset is picked",
                    info.AssetName == "WallpaperChanger-v3.0.3-win-x64.exe", info.AssetName);
                CheckUpdate(ref pass, ref fail, "manifest asset size is read",
                    info.AssetSize == 66631520, info.AssetSize.ToString());
                CheckUpdate(ref pass, ref fail, "manifest asset sha256 is kept",
                    info.Sha256 == shaAbc, info.Sha256);
                CheckUpdate(ref pass, ref fail, "newer manifest version is detected",
                    Updater.IsNewer(info, "3.0.2"), "false");
                CheckUpdate(ref pass, ref fail, "same manifest version is not newer",
                    !Updater.IsNewer(info, "3.0.3"), "true");

                string[] candidates = Updater.CandidateUrls(info.AssetUrl);
                CheckUpdate(ref pass, ref fail, "direct GitHub url comes first",
                    candidates.Length == 5 && candidates[0] == info.AssetUrl,
                    candidates.Length + " candidates");
                CheckUpdate(ref pass, ref fail, "ghfast mirror follows",
                    candidates.Length > 1 && candidates[1] == "https://ghfast.top/" + info.AssetUrl,
                    candidates.Length > 1 ? candidates[1] : "<none>");
                CheckUpdate(ref pass, ref fail, "every mirror is used last-to-first",
                    candidates.Length > 4 && candidates[4] == "https://ghproxy.site/" + info.AssetUrl,
                    candidates.Length > 4 ? candidates[4] : "<none>");

                // Array form with a platform field works too.
                UpdateInfo arr = Updater.ParseManifestJson(
                    "{\"version\":\"3.0.4\",\"assets\":["
                    + "{\"platform\":\"windows-arm64\",\"name\":\"WallpaperChanger-v3.0.4-win-arm64.exe\",\"url\":\"https://example.com/WallpaperChanger-v3.0.4-win-arm64.exe\",\"size\":1,\"sha256\":\"" + new string('b', 64) + "\"},"
                    + "{\"platform\":\"windows-x64\",\"name\":\"WallpaperChanger-v3.0.4-win-x64.exe\",\"url\":\"https://example.com/WallpaperChanger-v3.0.4-win-x64.exe\",\"size\":2,\"sha256\":\"" + shaAbc + "\"}"
                    + "]}");
                CheckUpdate(ref pass, ref fail, "array manifest picks windows-x64",
                    arr.Version == "3.0.4" && arr.AssetName == "WallpaperChanger-v3.0.4-win-x64.exe" && arr.AssetSize == 2,
                    arr.AssetName + "/" + arr.AssetSize);

                string[] badNames = {
                    "WallpaperChanger-Setup-3.0.3.exe",
                    "WallpaperChanger-3.0.3-win-x64.exe",
                    "WallpaperChanger-v3.0.2-win-x64.exe",
                    "WallpaperChanger-v3.0.3-windows-x64.exe",
                    "WallpaperChanger-Setup-v3.0.3-win-x64.exe",
                    "..\\WallpaperChanger-v3.0.3-win-x64.exe"
                };
                foreach (string badName in badNames)
                {
                    bool rejected = false;
                    try
                    {
                        Updater.ParseManifestJson(
                            "{\"version\":\"3.0.3\",\"assets\":{\"windows-x64\":{"
                            + "\"name\":\"" + badName.Replace("\\", "\\\\") + "\","
                            + "\"url\":\"https://example.com/setup.exe\",\"size\":1,"
                            + "\"sha256\":\"" + shaAbc + "\"}}}");
                    }
                    catch (UpdateException) { rejected = true; }
                    CheckUpdate(ref pass, ref fail, "non-canonical asset name rejected: " + badName,
                        rejected, "accepted");
                }

                UpdateInfo bare = Updater.ParseManifestJson(
                    "{\"version\":\"3.0.0\",\"assets\":{}}");
                CheckUpdate(ref pass, ref fail, "manifest without this platform leaves asset empty",
                    bare.AssetUrl == "" && bare.Version == "3.0.0", bare.AssetUrl);

                bool missingVersionThrew = false;
                try { Updater.ParseManifestJson("{\"assets\":{}}"); }
                catch (UpdateException) { missingVersionThrew = true; }
                CheckUpdate(ref pass, ref fail, "manifest without version is rejected",
                    missingVersionThrew, "no exception");

                CheckUpdate(ref pass, ref fail, "skipped version matches exactly",
                    Updater.IsVersionSkipped(info, "v3.0.3") && !Updater.IsVersionSkipped(info, "3.0.2"),
                    "v3.0.3/3.0.2");
                UpdateInfo next = Updater.ParseManifestJson("{\"version\":\"3.0.4\",\"assets\":{}}");
                CheckUpdate(ref pass, ref fail, "a newer version than the skipped one is offered",
                    !Updater.IsVersionSkipped(next, "3.0.3"), "skipped newer");

                // Missing verification fields must be refused before any
                // network attempt: no URL, no size, no SHA-256.
                string rejectDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                    "wc-update-reject-" + System.Guid.NewGuid().ToString("N").Substring(0, 8));
                try
                {
                    System.IO.Directory.CreateDirectory(rejectDir);
                    UpdateInfo noHash = new UpdateInfo();
                    noHash.Version = "3.0.3";
                    noHash.AssetName = Updater.CanonicalInstallerName(noHash.Version);
                    noHash.AssetUrl = "https://example.com/setup.exe";
                    noHash.AssetSize = 10;
                    bool threw = false;
                    try { Updater.Download(noHash, rejectDir, null, System.Threading.CancellationToken.None); }
                    catch (UpdateException) { threw = true; }
                    CheckUpdate(ref pass, ref fail, "missing sha256 refuses download",
                        threw, "no exception");

                    UpdateInfo noSize = new UpdateInfo();
                    noSize.Version = "3.0.3";
                    noSize.AssetName = Updater.CanonicalInstallerName(noSize.Version);
                    noSize.AssetUrl = "https://example.com/setup.exe";
                    noSize.Sha256 = "sha256:" + shaAbc;
                    threw = false;
                    try { Updater.Download(noSize, rejectDir, null, System.Threading.CancellationToken.None); }
                    catch (UpdateException) { threw = true; }
                    CheckUpdate(ref pass, ref fail, "missing size refuses download",
                        threw, "no exception");

                    UpdateInfo noUrl = new UpdateInfo();
                    noUrl.Version = "3.0.3";
                    noUrl.AssetName = Updater.CanonicalInstallerName(noUrl.Version);
                    noUrl.AssetSize = 10;
                    noUrl.Sha256 = "sha256:" + shaAbc;
                    threw = false;
                    try { Updater.Download(noUrl, rejectDir, null, System.Threading.CancellationToken.None); }
                    catch (UpdateException) { threw = true; }
                    CheckUpdate(ref pass, ref fail, "missing url refuses download",
                        threw, "no exception");

                    UpdateInfo legacyName = new UpdateInfo();
                    legacyName.Version = "3.0.3";
                    legacyName.AssetName = "WallpaperChanger-Setup-3.0.3.exe";
                    legacyName.AssetUrl = "https://example.com/setup.exe";
                    legacyName.AssetSize = 10;
                    legacyName.Sha256 = "sha256:" + shaAbc;
                    threw = false;
                    try { Updater.Download(legacyName, rejectDir, null, System.Threading.CancellationToken.None); }
                    catch (UpdateException) { threw = true; }
                    CheckUpdate(ref pass, ref fail, "non-canonical asset name refuses download",
                        threw, "no exception");
                }
                finally
                {
                    try { System.IO.Directory.Delete(rejectDir, true); } catch { }
                }

                // Downloaded file verification checks exact size AND SHA-256.
                string verifyDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                    "wc-update-verify-" + System.Guid.NewGuid().ToString("N").Substring(0, 8));
                try
                {
                    System.IO.Directory.CreateDirectory(verifyDir);
                    string file = System.IO.Path.Combine(verifyDir, "installer.exe");
                    byte[] data = System.Text.Encoding.UTF8.GetBytes("abc");
                    System.IO.File.WriteAllBytes(file, data);
                    UpdateInfo good = new UpdateInfo();
                    good.AssetSize = data.Length;
                    good.Sha256 = "sha256:" + shaAbc;
                    CheckUpdate(ref pass, ref fail, "matching size and sha256 pass",
                        Updater.FileMatchesManifest(good, file), "false");
                    UpdateInfo wrongSize = new UpdateInfo();
                    wrongSize.AssetSize = data.Length + 1;
                    wrongSize.Sha256 = "sha256:" + shaAbc;
                    CheckUpdate(ref pass, ref fail, "mismatched size fails",
                        !Updater.FileMatchesManifest(wrongSize, file), "true");
                    UpdateInfo wrongHash = new UpdateInfo();
                    wrongHash.AssetSize = data.Length;
                    wrongHash.Sha256 = "sha256:" + new string('0', 64);
                    CheckUpdate(ref pass, ref fail, "mismatched sha256 fails",
                        !Updater.FileMatchesManifest(wrongHash, file), "true");
                }
                finally
                {
                    try { System.IO.Directory.Delete(verifyDir, true); } catch { }
                }

                // ini round trip for check_updates= and skip_version=: they are
                // normal settings, written by Save and read back by Load, and a
                // hand-edited value must never crash the parser.
                string cfgDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                    "wc-updatetest-" + System.Guid.NewGuid().ToString("N").Substring(0, 8));
                try
                {
                    System.IO.Directory.CreateDirectory(cfgDir);
                    string ini = System.IO.Path.Combine(cfgDir, "WallpaperChanger.ini");
                    AppPaths.DataDirOverride = cfgDir;
                    Config.CheckUpdates = false;
                    Config.SkipVersion = "3.0.3";
                    Config.Save();
                    Config.CheckUpdates = true;
                    Config.SkipVersion = "";
                    Config.Load();
                    CheckUpdate(ref pass, ref fail, "check_updates=0 survives Save/Load",
                        !Config.CheckUpdates, "true");
                    CheckUpdate(ref pass, ref fail, "skip_version= survives Save/Load",
                        Config.SkipVersion == "3.0.3", Config.SkipVersion);

                    System.IO.File.WriteAllText(ini, "check_updates=1\n",
                        new System.Text.UTF8Encoding(false));
                    Config.Load();
                    CheckUpdate(ref pass, ref fail, "check_updates=1 reads as on",
                        Config.CheckUpdates, "false");
                    CheckUpdate(ref pass, ref fail, "missing skip_version= clears the skip",
                        Config.SkipVersion == "", Config.SkipVersion);

                    System.IO.File.WriteAllText(ini, "skip_version=3.0.4\n",
                        new System.Text.UTF8Encoding(false));
                    Config.Load();
                    CheckUpdate(ref pass, ref fail, "skip_version=3.0.4 reads back",
                        Config.SkipVersion == "3.0.4", Config.SkipVersion);

                    System.IO.File.WriteAllText(ini, "skip_version=bad version!\n",
                        new System.Text.UTF8Encoding(false));
                    Config.Load();
                    CheckUpdate(ref pass, ref fail, "malformed skip_version= is ignored",
                        Config.SkipVersion == "", Config.SkipVersion);

                    System.IO.File.WriteAllText(ini, "check_updates=garbage\n",
                        new System.Text.UTF8Encoding(false));
                    Config.Load();
                    CheckUpdate(ref pass, ref fail, "garbage check_updates= falls back to off",
                        !Config.CheckUpdates, "true");
                }
                finally
                {
                    Config.CheckUpdates = true;
                    Config.SkipVersion = "";
                    AppPaths.DataDirOverride = null;
                    try { System.IO.Directory.Delete(cfgDir, true); } catch { }
                }

                // Every new popup string must exist in all three dictionaries:
                // Loc falls back to En and then the key, so a missing translation
                // shows as an English line or the literal key at runtime.
                string origLang = Loc.Language;
                string[] keys = {
                    "update.popup.title", "update.popup.current", "update.popup.notes",
                    "update.popup.nonotes", "update.popup.portable", "update.popup.noverify",
                    "update.popup.later", "update.popup.skip", "update.notice.skipped",
                    "update.err.http", "update.err.manifest", "update.err.missing",
                    "update.err.nourl", "update.err.nodigest", "update.err.nosize",
                    "update.err.size", "update.err.hash"
                };
                foreach (string lang in new string[] { Loc.Zh, Loc.En, Loc.Ja })
                {
                    Loc.SetLanguage(lang);
                    bool all = true;
                    foreach (string key in keys)
                    {
                        if (Loc.T(key) == key) { all = false; break; }
                    }
                    CheckUpdate(ref pass, ref fail, "popup strings present in " + lang, all, "missing key");
                }
                Loc.SetLanguage(origLang);
            }
            catch (Exception ex)
            {
                Log.Write("updatetest error: " + ex);
                fail++;
            }
            Log.Write("updatetest: pass=" + pass + " fail=" + fail);
            Console.WriteLine("RESULT updatetest pass=" + pass + " fail=" + fail);
            return fail == 0 ? 0 : 1;
        }

        private static void CheckUpdate(ref int pass, ref int fail, string what, bool ok, string got)
        {
            if (ok)
            {
                pass++;
                Log.Write("updatetest PASS " + what);
            }
            else
            {
                fail++;
                Log.Write("updatetest FAIL " + what + " [got: " + got + "]");
                Console.WriteLine("FAIL " + what + " [got: " + got + "]");
            }
        }

        // Headless truth table for the only predicate allowed to report a
        // wallpaper apply as successful. Every false row below is a real
        // failure mode of the old checks: timestamp-only, API read-back-only,
        // and "COM returned S_OK" with unchanged transcode.
        private static int RunWallpaperVerifyTest()
        {
            int pass = 0, fail = 0;
            Action<string, bool> check = delegate (string what, bool ok)
            {
                if (ok) pass++;
                else
                {
                    fail++;
                    Log.Write("wallverifytest FAIL " + what);
                    Console.WriteLine("FAIL " + what);
                }
            };

            check("changed transcode hash + all monitors name target",
                WallpaperEngine.EvidenceConfirms("OLDHASH", "NEWHASH", true, false));
            check("first transcode (no baseline file)",
                WallpaperEngine.EvidenceConfirms(null, "NEWHASH", true, false));
            check("empty baseline hash + output",
                WallpaperEngine.EvidenceConfirms("", "NEWHASH", true, false));
            check("already displayed: legacy acknowledged + unchanged + target",
                WallpaperEngine.EvidenceConfirms("SAME", "SAME", true, true));
            check("hash comparison ignores hex case",
                WallpaperEngine.EvidenceConfirms("abc123", "ABC123", true, true));

            check("REJECT read-back target alone (COM S_OK lie)",
                !WallpaperEngine.EvidenceConfirms("SAME", "SAME", true, false));
            check("REJECT unchanged transcode with legacy flag but wrong read-back",
                !WallpaperEngine.EvidenceConfirms("SAME", "SAME", false, true));
            check("REJECT changed hash not bound to target on every monitor",
                !WallpaperEngine.EvidenceConfirms("OLDHASH", "NEWHASH", false, false));
            check("REJECT changed hash with wrong read-back even if legacy ack",
                !WallpaperEngine.EvidenceConfirms("OLDHASH", "NEWHASH", false, true));
            check("REJECT missing transcode after write",
                !WallpaperEngine.EvidenceConfirms("OLDHASH", null, true, true));
            check("REJECT empty transcode after write",
                !WallpaperEngine.EvidenceConfirms("OLDHASH", "", true, true));
            check("REJECT no content and no legacy acknowledgement",
                !WallpaperEngine.EvidenceConfirms(null, null, false, false));

            Console.WriteLine("RESULT wallverifytest pass=" + pass + " fail=" + fail);
            return fail == 0 ? 0 : 1;
        }

        private static int RunUpdateCheck()
        {
            try
            {
                UpdateInfo info = Updater.QueryLatest(System.Threading.CancellationToken.None);
                bool newer = Updater.IsNewer(info, Application.ProductVersion);
                Log.Write("updatecheck: current=" + Application.ProductVersion
                    + " latest=" + info.Version + " newer=" + newer
                    + " asset=" + info.AssetName + " size=" + info.AssetSize
                    + " sha256=" + info.Sha256 + " url=" + info.AssetUrl
                    + " notes=" + info.Notes.Length + " chars");
                Console.WriteLine("current  : " + Application.ProductVersion);
                Console.WriteLine("latest   : " + info.Version);
                Console.WriteLine("newer    : " + newer);
                Console.WriteLine("asset    : " + info.AssetName + " (" + info.AssetSize + ")");
                Console.WriteLine("sha256   : " + info.Sha256);
                Console.WriteLine("url      : " + info.AssetUrl);
                Console.WriteLine("notes    : " + info.Notes.Length + " chars");
                return 0;
            }
            catch (Exception ex)
            {
                Log.Write("updatecheck error: " + ex);
                Console.WriteLine("updatecheck error: " + ex.Message);
                return 1;
            }
        }

        private static int RunUpdateDownload(string[] args)
        {
            string dir = null;
            bool keep = false;
            bool mirrorOnly = false;
            for (int i = 1; i < args.Length; i++)
            {
                if (args[i].Equals("--keep", StringComparison.OrdinalIgnoreCase)) keep = true;
                else if (args[i].Equals("--mirror", StringComparison.OrdinalIgnoreCase)) mirrorOnly = true;
                else if (dir == null) dir = args[i];
            }
            // True only when this run invented the directory. A caller-supplied
            // path must never be deleted: "/updatedownload D:\Downloads" used to
            // wipe that folder and everything in it once the download finished.
            bool ownedDir = false;
            if (dir == null)
            {
                dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                    "wc-update-test-" + System.Guid.NewGuid().ToString("N").Substring(0, 8));
                ownedDir = true;
            }
            try
            {
                UpdateInfo info = Updater.QueryLatest(System.Threading.CancellationToken.None);
                if (string.IsNullOrEmpty(info.AssetUrl) || info.AssetSize <= 0
                    || Updater.DigestHex(info.Sha256).Length != 64)
                {
                    Log.Write("updatedownload: manifest has no verified installer asset");
                    return 1;
                }
                int lastBucket = -2;
                string path = Updater.Download(info, dir, delegate (long done, long total)
                {
                    int pct = total > 0 ? (int)(done * 100 / total) : -1;
                    int bucket = pct / 10;
                    if (bucket == lastBucket) return;
                    lastBucket = bucket;
                    Log.Write("updatedownload: " + (pct >= 0 ? pct + "%" : "?")
                        + " " + done + "/" + total);
                }, System.Threading.CancellationToken.None, mirrorOnly ? 1 : 0);

                string hash = Updater.Sha256File(path);
                bool ok = Updater.DigestMatches(info.Sha256, hash);
                long size = new System.IO.FileInfo(path).Length;
                if (size != info.AssetSize) ok = false;
                Log.Write("updatedownload: " + (ok ? "OK" : "BAD")
                    + " mirror=" + (Updater.LastMirror.Length == 0 ? "GitHub" : Updater.LastMirror)
                    + " file=" + path + " size=" + size + " sha256=" + hash);
                Console.WriteLine("downloaded : " + path);
                Console.WriteLine("mirror     : "
                    + (Updater.LastMirror.Length == 0 ? "GitHub" : Updater.LastMirror));
                Console.WriteLine("sha256     : " + (ok ? "OK " : "MISMATCH ") + hash);
                // Only the directory this run created is cleaned up. A path the
                // caller named is theirs: keep the file and say where it went.
                if (!keep && ownedDir)
                {
                    try { System.IO.Directory.Delete(dir, true); } catch { }
                }
                else
                {
                    Console.WriteLine("kept       : " + path);
                    Log.Write("updatedownload: kept " + path);
                }
                return ok ? 0 : 1;
            }
            catch (Exception ex)
            {
                Log.Write("updatedownload error: " + ex);
                Console.WriteLine("updatedownload error: " + ex.Message);
                return 1;
            }
        }

        // Photograph the update card in a given state. Runs the real window,
        // which is the only way the card's wrapped text, the switch placement
        // and the button row can be judged; no network call is made.
        private static int RunUpdateWindow(string pngPath, string state, string lang, int dpi, bool dark)
        {
            string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "wc-updatewindow-" + System.Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                System.IO.Directory.CreateDirectory(dir);
                AppPaths.DataDirOverride = dir;
                Config.Folders = new List<string>();
                if (lang != Loc.Zh && lang != Loc.En && lang != Loc.Ja) lang = Loc.Zh;
                Config.Language = lang;
                Config.ThemeMode = dark ? AppTheme.Dark : AppTheme.Light;
                Config.Save();
                Loc.SetLanguage(Config.Language);

                MainForm form = new MainForm();
                form.StartPosition = FormStartPosition.Manual;
                System.Windows.Forms.Screen monitor = dpi > 0 ? FindMonitorAtDpi(dpi) : null;
                form.Location = monitor != null
                    ? new System.Drawing.Point(monitor.Bounds.X + 60, monitor.Bounds.Y + 60)
                    : new System.Drawing.Point(60, 60);
                form.Show();
                Pump(2200);
                form.Test_SetUpdateState(state);
                System.Reflection.MethodInfo m = typeof(MainForm).GetMethod("ShowPage",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                if (m != null)
                {
                    m.Invoke(form, new object[] { 2 });
                    Pump(400);
                }
                // The card lives at the bottom of the page, below the config
                // card: photograph it from there, not from the page top.
                form.Test_ScrollPageToBottom(2);
                Pump(500);
                Log.Write("updatewindow: state=" + state + " size=" + form.Width + "x" + form.Height);
                using (System.Drawing.Bitmap bmp =
                    new System.Drawing.Bitmap(form.Width, form.Height))
                {
                    bool ok = false;
                    using (System.Drawing.Graphics g = System.Drawing.Graphics.FromImage(bmp))
                    {
                        IntPtr hdc = g.GetHdc();
                        try { ok = PrintWindow(form.Handle, hdc, 2); }
                        finally { g.ReleaseHdc(hdc); }
                    }
                    bmp.Save(pngPath, System.Drawing.Imaging.ImageFormat.Png);
                    Log.Write("updatewindow: saved " + pngPath + " (" + bmp.Width + "x" + bmp.Height + ", ok=" + ok + ")");
                }
                form.Dispose();
                return 0;
            }
            catch (Exception ex)
            {
                Log.Write("updatewindow error: " + ex);
                return 1;
            }
            finally
            {
                AppPaths.DataDirOverride = null;
                try { System.IO.Directory.Delete(dir, true); } catch { }
            }
        }

        private static void ActivateExisting()
        {
            // The running copy may be hidden in the tray, in which case it has
            // no main window to restore - ask it through the named event.
            try
            {
                using (EventWaitHandle ev = EventWaitHandle.OpenExisting(ShowEventName))
                {
                    ev.Set();
                }
                return;
            }
            catch
            {
            }

            // Fallback for an instance that predates the event.
            try
            {
                foreach (Process p in Process.GetProcessesByName("WallpaperChanger"))
                {
                    if (p.MainWindowHandle != IntPtr.Zero)
                    {
                        ShowWindow(p.MainWindowHandle, 9 /* SW_RESTORE */);
                        SetForegroundWindow(p.MainWindowHandle);
                        break;
                    }
                }
            }
            catch
            {
            }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);
    }
}
