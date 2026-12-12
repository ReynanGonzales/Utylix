using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using IdmClone.Engine;
using Microsoft.Win32;

namespace IdmClone;

public partial class App : Application
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "Utylix";
    private const string LegacyRunValue = "IDMClone";      // what the app was called before

    private Mutex? _mutex;
    private Manager? _manager;
    private ApiServer? _api;
    private ShellWindow? _shell;       // the one window: tab bar + the selected tool
    private System.Windows.Forms.NotifyIcon? _tray;
    private bool _hintShown;
    private bool _exiting;

    public static bool IsDarkTheme { get; private set; }

    private static string WriteTemp(byte[] bytes, string prefix) { string path = prefix + ".scan.tmp.pdf"; File.WriteAllBytes(path, bytes); return path; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        // Windows' own scroll bar menu (Scroll Here / Top / Bottom ...) shows light and grey on the dark theme: right-clicking a scroll bar shows nothing instead
        EventManager.RegisterClassHandler(typeof(System.Windows.Controls.Primitives.ScrollBar), System.Windows.Controls.ContextMenuService.ContextMenuOpeningEvent,
                                          new System.Windows.Controls.ContextMenuEventHandler((_, args) => args.Handled = true), true);
        if (e.Args.Contains("--selftest")) { Shutdown(SelfTest.Run()); return; }         // (the build checks that the program folder starts)
        int dumpAt = Array.IndexOf(e.Args, "--dump-content");                              // (for checking: --dump-content in.pdf out.txt page)
        if (dumpAt >= 0 && dumpAt + 3 < e.Args.Length)
        {
            try
            {
                using var ms = new MemoryStream(File.ReadAllBytes(e.Args[dumpAt + 1]));
                var doc = PdfSharp.Pdf.IO.PdfReader.Open(ms, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
                var page = doc.Pages[int.Parse(e.Args[dumpAt + 3]) - 1];
                var sb = new System.Text.StringBuilder();
                for (int i = 0; i < page.Contents.Elements.Count; i++)
                    if (page.Contents.Elements[i] is PdfSharp.Pdf.Advanced.PdfReference r && r.Value is PdfSharp.Pdf.PdfDictionary d && d.Stream != null) sb.AppendLine(System.Text.Encoding.Latin1.GetString(d.Stream.UnfilteredValue)).AppendLine("%%%% next stream");
                File.WriteAllText(e.Args[dumpAt + 2], sb.ToString(), System.Text.Encoding.Latin1);
                Shutdown(0);
            }
            catch (Exception ex) { File.WriteAllText(e.Args[dumpAt + 2] + ".err", ex.ToString()); Shutdown(1); }
            return;
        }
        int moveAt = Array.IndexOf(e.Args, "--move-pic");                                 // (for checking: --move-pic in.pdf out-prefix page [object-number] [dx dy]  moves a picture and writes before / after pictures)
        if (moveAt >= 0 && moveAt + 3 < e.Args.Length)
        {
            try
            {
                string input = e.Args[moveAt + 1], prefix = e.Args[moveAt + 2];
                int pageNo = int.Parse(e.Args[moveAt + 3]) - 1;
                using var pdf = PdfFile.Open(input, null);
                var size = pdf.PageSize(pageNo);
                int w = (int)(size.Width * 1.5), h = (int)(size.Height * 1.5);
                var before = pdf.Render(pageNo, w, h, 0, forScreen: false);
                var objects = pdf.GetPageObjects(pageNo);
                File.WriteAllLines(prefix + ".objects.txt", objects.Select(o => $"{o.Index}\tkind={o.Kind}\t{o.Box.X:0.#},{o.Box.Y:0.#} {o.Box.Width:0.#}x{o.Box.Height:0.#}\thollow={o.Hollow}"));
                if (e.Args.Contains("--scan"))                                               // every picture of the page in turn: how much changes away from the picture's old and new place
                {
                    var lines = new List<string>();
                    int scanKind = e.Args.Contains("--kind") ? int.Parse(e.Args[Array.IndexOf(e.Args, "--kind") + 1]) : Pdfium.ObjImage;
                    foreach (var o in objects.Where(o => o.Kind == scanKind).Take(60))
                    {
                        using var copy = PdfFile.Open(input, null);
                        if (e.Args.Contains("--scale")) copy.ScalePageObjects(pageNo, new[] { o.Index }, o.Box, new System.Windows.Rect(o.Box.X, o.Box.Y, o.Box.Width * 1.4 + 1, o.Box.Height * 1.4 + 1));
                        else copy.MovePageObjects(pageNo, new[] { o.Index }, new System.Windows.Vector(70, 50));
                        using var re = PdfFile.Open(copy.SaveToBytes() is var by ? WriteTemp(by, prefix) : prefix, null);
                        var s2 = re.Render(pageNo, w, h, 0, forScreen: false);
                        int stride = w * 4; var a = new byte[stride * h]; var b = new byte[stride * h];
                        before.CopyPixels(a, stride, 0); s2.CopyPixels(b, stride, 0);
                        var r1 = new System.Windows.Rect(o.Box.X, o.Box.Y, o.Box.Width, o.Box.Height); var r2 = e.Args.Contains("--scale") ? new System.Windows.Rect(o.Box.X, o.Box.Y, o.Box.Width * 1.4 + 1, o.Box.Height * 1.4 + 1) : new System.Windows.Rect(o.Box.X + 70, o.Box.Y + 50, o.Box.Width, o.Box.Height);
                        int changed = 0;
                        for (int y = 0; y < h; y++) for (int x = 0; x < w; x++)
                        {
                            double px = x / 1.5, py = y / 1.5;
                            if (r1.Contains(new System.Windows.Point(px, py)) || r2.Contains(new System.Windows.Point(px, py))) continue;
                            int q = y * stride + x * 4;
                            if (Math.Abs(a[q] - b[q]) + Math.Abs(a[q + 1] - b[q + 1]) + Math.Abs(a[q + 2] - b[q + 2]) > 90) changed++;
                        }
                        lines.Add($"object {o.Index} box {o.Box.X:0},{o.Box.Y:0} {o.Box.Width:0}x{o.Box.Height:0}: {changed} pixels changed outside its old and new place");
                    }
                    File.WriteAllLines(prefix + ".scan.txt", lines);
                    Shutdown(0); return;
                }
                int want = e.Args.Length > moveAt + 4 && int.TryParse(e.Args[moveAt + 4], out int n) ? n : objects.First(o => o.Kind == Pdfium.ObjImage).Index;
                double dx = e.Args.Length > moveAt + 5 ? double.Parse(e.Args[moveAt + 5]) : 80, dy = e.Args.Length > moveAt + 6 ? double.Parse(e.Args[moveAt + 6]) : 60;
                if (e.Args.Contains("--backdrop"))                                           // a colour behind the picture first, as the editor's Background button does, then the pair moves together
                {
                    int now = pdf.AddPictureBackdrop(pageNo, want, System.Windows.Media.Colors.Red);
                    pdf.MovePageObjects(pageNo, new[] { now, now - 1 }, new System.Windows.Vector(dx, dy));
                    File.WriteAllText(prefix + ".backdrop.txt", $"picture is now object {now}");
                }
                else
                pdf.MovePageObjects(pageNo, new[] { want }, new System.Windows.Vector(dx, dy));
                byte[] saved = pdf.SaveToBytes();
                File.WriteAllBytes(prefix + ".pdf", saved);
                using var after = PdfFile.Open(prefix + ".pdf", null);
                var shot = after.Render(pageNo, w, h, 0, forScreen: false);
                foreach (var (name, bmp) in new[] { ("before", before), ("after", shot) })
                {
                    var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
                    using var fs = File.Create($"{prefix}-{name}.png"); enc.Save(fs);
                }
                Shutdown(0);
            }
            catch (Exception ex) { File.WriteAllText(e.Args[moveAt + 2] + ".err", ex.ToString()); Shutdown(1); }
            return;
        }
        int editAt = Array.IndexOf(e.Args, "--edit-test");                                // (for checking text editing: --edit-test in.pdf out-prefix page "old words" "new words")
        if (editAt >= 0 && editAt + 5 < e.Args.Length)
        {
            try
            {
                string input = e.Args[editAt + 1], prefix = e.Args[editAt + 2], oldWords = e.Args[editAt + 4], newWords = e.Args[editAt + 5];
                int pageNo = int.Parse(e.Args[editAt + 3]) - 1;
                using var pdf = PdfFile.Open(input, null);
                var size = pdf.PageSize(pageNo);
                int w = (int)(size.Width * 1.5), h = (int)(size.Height * 1.5);
                var before = pdf.Render(pageNo, w, h, 0, forScreen: false);
                var run = pdf.GetTextRuns(pageNo).FirstOrDefault(r => r.Text.Contains(oldWords));
                if (run == null) { File.WriteAllText(prefix + ".err", "text not found: " + string.Join(" | ", pdf.GetTextRuns(pageNo).Take(40).Select(r => r.Text))); Shutdown(2); return; }
                string newText = run.Text.Replace(oldWords, newWords);
                var marks = new List<PdfMark>();
                if (e.Args.Contains("--move")) marks.Add(new PdfReplaceTextMark(pageNo, run.Index, run.Text, run.Text, 40, 25));       // (only moved)
                else if (run.Parts == null) marks.Add(new PdfReplaceTextMark(pageNo, run.Index, run.Text, newText));
                else
                {
                    for (int i = 0; i < run.Parts.Count; i++)
                        marks.Add(i == 0 ? new PdfReplaceTextMark(pageNo, run.Parts[i].Index, run.Parts[i].Text, newText) : new PdfReplaceTextMark(pageNo, run.Parts[i].Index, run.Parts[i].Text, ""));
                }
                if (e.Args.Contains("--extras"))                                                  // (also a new text, a see-through highlight and a note, like the editor's tools)
                {
                    marks.Add(new PdfTextMark(pageNo, new System.Windows.Point(60, 20), "New text Ñandú ₱", PdfFontKind.Sans, true, 14, System.Windows.Media.Colors.Crimson, 1.2, 0.8));
                    var rect = new PdfFigure(new System.Windows.Point(60, 60), new[] { PdfSegment.Line(new System.Windows.Point(260, 60)), PdfSegment.Line(new System.Windows.Point(260, 90)), PdfSegment.Line(new System.Windows.Point(60, 90)) }, true);
                    marks.Add(new PdfPathMark(pageNo, new[] { rect }, null, 1, System.Windows.Media.Color.FromArgb(120, 255, 230, 0), true));
                    marks.Add(new PdfAnnotMark(pageNo, Pdfium.AnnotText, new[] { new System.Windows.Rect(300, 30, 20, 20) }, System.Windows.Media.Colors.Orange, "a note"));
                }
                PdfMarkWriter.Apply(pdf, marks);
                byte[] saved = pdf.SaveToBytes();
                File.WriteAllBytes(prefix + ".pdf", saved);
                using var after = PdfFile.Open(prefix + ".pdf", null);
                var shot = after.Render(pageNo, w, h, 0, forScreen: false);
                foreach (var (name, bmp) in new[] { ("before", before), ("after", shot) })
                {
                    var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
                    using var fs = File.Create($"{prefix}-{name}.png"); enc.Save(fs);
                }
                // how many pixels changed away from the edited line
                int stride = w * 4; var a = new byte[stride * h]; var b = new byte[stride * h];
                before.CopyPixels(a, stride, 0); shot.CopyPixels(b, stride, 0);
                var box = run.Box; double k = 1.5; int changed = 0, minX = w, minY = h, maxX = 0, maxY = 0;
                for (int y = 0; y < h; y++) for (int x = 0; x < w; x++)
                {
                    if (x >= (box.Left - 20) * k && x <= (box.Right + 60) * k && y >= (box.Top - 6) * k && y <= (box.Bottom + 6) * k) continue;
                    int o = y * stride + x * 4;
                    if (Math.Abs(a[o] - b[o]) + Math.Abs(a[o + 1] - b[o + 1]) + Math.Abs(a[o + 2] - b[o + 2]) > 90) { changed++; minX = Math.Min(minX, x); maxX = Math.Max(maxX, x); minY = Math.Min(minY, y); maxY = Math.Max(maxY, y); }
                }
                File.WriteAllText(prefix + ".txt", $"edited '{run.Text}' -> '{newText}' ; pixels changed outside the line: {changed} in ({minX},{minY})-({maxX},{maxY}) of {w}x{h}");
                Shutdown(0);
            }
            catch (Exception ex) { File.WriteAllText(e.Args[editAt + 2] + ".err", ex.ToString()); Shutdown(1); }
            return;
        }
        int exportAt = Array.IndexOf(e.Args, "--export-docx");                           // (for checking the Word export from a script: --export-docx in.pdf out.docx)
        if (exportAt >= 0 && exportAt + 2 < e.Args.Length)
        {
            try
            {
                using var pdf = PdfFile.Open(e.Args[exportAt + 1], null);
                var pages = new List<ExportPage>();
                for (int p = 0; p < pdf.PageCount; p++) pages.Add(PdfExport.Read(pdf, p, null, (0, 0), keepLayout: !e.Args.Contains("--flow")));
                if (e.Args.Contains("--dump")) File.WriteAllLines(e.Args[exportAt + 2] + ".txt", pages.SelectMany(pg => pg.Runs).Select(r => string.Join(" ", r.Text.Select(ch => ch < 0x80 && ch >= 0x20 ? ch.ToString() : $"<{(int)ch:X}>"))));
                File.WriteAllBytes(e.Args[exportAt + 2], PdfExport.ToDocx(pages));
                Shutdown(0);
            }
            catch (Exception ex) { File.WriteAllText(e.Args[exportAt + 2] + ".err", ex.ToString()); Shutdown(1); }
            return;
        }
        int renderAt = Array.IndexOf(e.Args, "--render-pdf");                              // (for checking: --render-pdf in.pdf out-prefix  writes out-prefix-1.png ...)
        if (renderAt >= 0 && renderAt + 2 < e.Args.Length)
        {
            try
            {
                using var pdf = PdfFile.Open(e.Args[renderAt + 1], null);
                for (int p = 0; p < pdf.PageCount; p++)
                {
                    var size = pdf.PageSize(p);
                    var bmp = pdf.Render(p, (int)(size.Width * 1.3), (int)(size.Height * 1.3), 0, forScreen: false);
                    var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
                    using var fs = File.Create($"{e.Args[renderAt + 2]}-{p + 1}.png"); enc.Save(fs);
                }
                Shutdown(0);
            }
            catch (Exception ex) { File.WriteAllText(e.Args[renderAt + 2] + ".err", ex.ToString()); Shutdown(1); }
            return;
        }
        if (WantsVidEditor(e.Args)) { StartVidEditor(e.Args); return; }                   // UtylixVid.exe: the video editor (App.Vid.cs)

        // an unexpected error must never close Utylix (it may be doing your downloads): show a notice and keep a log
        DispatcherUnhandledException += (_, ev) =>
        {
            LogError(ev.Exception);
            Balloon(6000, "Something went wrong", ev.Exception.Message, System.Windows.Forms.ToolTipIcon.Warning, null);
            ev.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, ev) => LogError(ev.ExceptionObject as Exception);

        int port = 6800;
        bool explicitPort = false;                    // --port given (tests): use exactly that one
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string dataDir = Path.Combine(appData, "Utylix");
        bool customData = false;
        string? toolsDir = null;
        for (int i = 0; i < e.Args.Length - 1; i++)
        {
            if (e.Args[i] == "--port" && int.TryParse(e.Args[i + 1], out int p)) { port = p; explicitPort = true; }
            if (e.Args[i] == "--data") { dataDir = e.Args[i + 1]; customData = true; }
            if (e.Args[i] == "--tools") toolsDir = e.Args[i + 1];   // lets a test copy share the real yt-dlp/ffmpeg
        }
        // after an update the new copy waits for the old one to finish closing
        int waitIndex = Array.IndexOf(e.Args, "--wait-for-pid");
        if (waitIndex >= 0 && waitIndex + 1 < e.Args.Length && int.TryParse(e.Args[waitIndex + 1], out int waitPid))
        {
            try { System.Diagnostics.Process.GetProcessById(waitPid).WaitForExit(20000); } catch (Exception) { /* already gone */ }
        }
        // tests only: look for updates on a local server, as if this were another version
        if (e.Args.Contains("--no-register"))
        {
            int api = Array.IndexOf(e.Args, "--update-api"), ver = Array.IndexOf(e.Args, "--update-version");
            if (api >= 0 && api + 1 < e.Args.Length && Uri.TryCreate(e.Args[api + 1], UriKind.Absolute, out var apiUri) && apiUri.IsLoopback) AppUpdater.ApiBase = apiUri.ToString().TrimEnd('/');
            if (ver >= 0 && ver + 1 < e.Args.Length) AppUpdater.PretendVersion(e.Args[ver + 1]);
        }
        if (!customData) MigrateLegacyData(Path.Combine(appData, "IDMClone"), dataDir);
        Tools.Dir = toolsDir ?? Path.Combine(dataDir, "tools");
        DataDir = dataDir;
        // some YouTube videos can only be read with a JavaScript engine: the first time one needs it, a download asks (once) and gets the helper
        MediaService.OfferJsHelper = async (status, ct) =>
        {
            var answer = await Current.Dispatcher.InvokeAsync(() => UMessage.Ask(null,
                "This YouTube video can only be read with one more small helper: a JavaScript engine (Deno, about 43 MB, the official release from github.com/denoland/deno, checked against the checksum published with it).\n\nGet it now? It is needed only once.",
                "Utylix - one more helper", MessageBoxImage.Question, MessageBoxResult.Yes, MessageBoxResult.No, ("Get it", MessageBoxResult.Yes), ("Not now", MessageBoxResult.No)));
            if (answer != MessageBoxResult.Yes) return false;
            try { await Tools.InstallJsRuntimeAsync(status, ct); return true; }
            catch (Exception ex) when (ex is not OperationCanceledException) { status("Couldn't get the JavaScript helper: " + ex.Message); return false; }
        };

        int fanSuffix = Array.IndexOf(e.Args, "--fan-suffix");
        if (fanSuffix >= 0 && fanSuffix + 1 < e.Args.Length) FanJson.Suffix = new string(e.Args[fanSuffix + 1].Where(char.IsLetterOrDigit).ToArray());
        // the administrator helper of the Fans tab: reads the hardware and sets fans for the normal Utylix, no windows
        // one-time setup / removal of the "start the fan helper without a prompt" task (started with administrator rights, then ends)
        int taskInstall = Array.IndexOf(e.Args, "--fan-task-install");
        if (taskInstall >= 0 && taskInstall + 1 < e.Args.Length) { Shutdown(FanTask.Install(e.Args[taskInstall + 1])); return; }
        int taskRemove = Array.IndexOf(e.Args, "--fan-task-remove");
        if (taskRemove >= 0) { Shutdown(FanTask.Remove(taskRemove + 1 < e.Args.Length ? e.Args[taskRemove + 1] : null)); return; }
        // "--drivers-install <folder> <1|0>": started with administrator rights by the Drivers tool, puts the drivers of a folder into Windows, then ends
        int driversInstall = Array.IndexOf(e.Args, "--drivers-install");
        if (driversInstall >= 0 && driversInstall + 2 < e.Args.Length) { Shutdown(DriverKit.RunInstall(e.Args[driversInstall + 1], e.Args[driversInstall + 2] == "1")); return; }
        int fanHelper = Array.IndexOf(e.Args, "--fan-helper");
        if (fanHelper >= 0 && fanHelper + 1 < e.Args.Length)
        {
            string owner = e.Args[fanHelper + 1];
            // (whatever happens, the process must END when the helper's loop ends: a helper that stays alive without listening blocks the scheduled task, which runs only one copy)
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                int code;
                try { code = FanHelper.Run(owner); } catch (Exception) { code = 3; }
                Dispatcher.Invoke(() => Shutdown(code));
            });
            return;
        }

        // the memory guard of the "Memory limits" tool, as a separate copy with administrator rights (started by its scheduled task): no windows
        if (e.Args.Contains("--memory-guard"))
        {
            _ = System.Threading.Tasks.Task.Run(() => { int code = MemoryGuard.RunProcess(dataDir); Dispatcher.Invoke(() => Shutdown(code)); });
            return;
        }
        // one-time setup of that task (started with administrator rights by the Memory limits window, then ends)
        int guardSetup = Array.IndexOf(e.Args, "--memory-guard-setup");
        if (guardSetup >= 0 && guardSetup + 1 < e.Args.Length) { Shutdown(MemoryTask.InstallGuard(e.Args[guardSetup + 1]) ? 0 : 1); return; }

        // the elevated helper of "Deep clean" (started once with the account's administrator permission, stays hidden, does the later ones on request)
        int helperAt = Array.IndexOf(e.Args, "--memory-helper");
        if (helperAt >= 0)
        {
            int forAt = Array.IndexOf(e.Args, "--for");
            if (forAt < 0 || forAt + 1 >= e.Args.Length) { Shutdown(1); return; }
            ApplyTheme();
            MemoryHelper.RunHelper(e.Args[forAt + 1], e.Args.Contains("--now"));
            return;
        }

        // the desktop right-click "Free up memory": trim what the programs are not using, show a small notice, end (the tray copy is not involved)
        if (e.Args.Contains("--free-memory") || e.Args.Contains("--free-memory-deep"))
        {
            bool deepRun = e.Args.Contains("--free-memory-deep");
            int rem = Array.IndexOf(e.Args, "--remember");
            // "Deep clean" from the desktop menu needs administrator rights (to reach programs that run as administrator). In order:
            //  1. an administrator account that said yes once has a task that does it without a question (it shows the notice itself);
            //  2. a helper that an earlier Deep clean started (the password was typed then) is asked to do it: nothing to type;
            //  3. otherwise Windows asks now: where a task is possible this copy starts again as administrator (and makes the task),
            //     elsewhere (a standard account: the password of an administrator) the helper is started, which then stays for the next ones.
            // "Trim" (--free-memory) never needs them: it is always the plain, gentle trim.
            if (deepRun && !MemoryCleaner.IsElevated)
            {
                if (MemoryTask.Exists() && MemoryTask.RunNow()) { Shutdown(); return; }
                if (MemoryHelper.TryAsk()) { Shutdown(); return; }
                if (MemoryTask.CanBeSilent)
                {
                    try
                    {
                        string sid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value ?? "";
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!, "--free-memory-deep" + (sid.Length > 0 ? " --remember " + sid : "")) { UseShellExecute = true, Verb = "runas" });
                    }
                    catch (System.ComponentModel.Win32Exception) { /* permission was refused: nothing is done */ }
                }
                else MemoryHelper.StartElevated();
                Shutdown();
                return;
            }
            ApplyTheme();
            MemoryToast.Run(deepRun, rem >= 0 && rem + 1 < e.Args.Length ? e.Args[rem + 1] : null);
            return;
        }

        // the installed copy removes itself; a setup copy (Utylix-Setup.exe, --setup, first run on a PC) offers to install
        if (e.Args.Contains("--uninstall")) { ApplyTheme(); Installer.Uninstall(); Shutdown(); return; }
        if (Installer.WantsSetup(e.Args))
        {
            ApplyTheme();
            if (!Installer.RunSetup(e.Args)) { Shutdown(); return; }       // installed (or cancelled): done. "Just run it" falls through.
        }

        // Started by the browser on behalf of the extension ("please start Utylix")? Do just that and leave.
        if (NativeHost.IsHostLaunch(e.Args))
        {
            Shutdown(NativeHost.RunHost(e.Args, dataDir));
            return;
        }

        // just a file name (an old "Open with" entry Windows made by itself, or a file dropped on Utylix.exe): the right part of Utylix opens it
        string[] args = PlainFile(e.Args) ?? e.Args;

        // "Convert" from Explorer's right-click menu: --convert-to jpg "a.png" ...   or   --convert "a.png" ...
        var convert = ParseConvert(args);
        var archiveCmd = ParseArchive(args);         // "Extract here", "Add to ZIP", "Open with Utylix" ...
        var toolCmd = ParseTool(args);               // "Remove background", "Play with Utylix"

        // One copy per Windows user session ("Local" is per session). The port is NOT part of the name: another user signed in at
        // the same time has their own copy, which simply takes the next free port (kept in port.txt in each user's data folder).
        _mutex = new Mutex(true, explicitPort ? $"Local\\Utylix.SingleInstance.{port}" : "Local\\Utylix.SingleInstance", out bool first);
        if (!first)
        {
            AllowSetForegroundWindow(-1);          // (this copy was just started by the person: the running copy may bring its window to the front for us)
            int live = ApiPort.Current(dataDir, explicitPort ? port : null);      // where the running copy listens
            if (convert != null) SendConvert(live, convert.Value.Files, convert.Value.Format);
            else if (archiveCmd != null) SendArchive(live, archiveCmd.Value.Op, archiveCmd.Value.Files);
            else if (toolCmd != null) SendTool(live, toolCmd.Value.Op, toolCmd.Value.Files);
            else AskRunningInstanceToShow(live);
            Shutdown();
            return;
        }

        if (toolCmd?.Op == "play") VlcEngine.Prewarm();          // a video or song is about to play: start the playback engine now, while everything else starts up
        else VlcEngine.WarmFilesLater();                         // otherwise: a minute from now, quietly read the engine's files once so the first video later is quick
        AppUpdater.CleanLeftovers();
        ApplyTheme();
        _manager = new Manager(dataDir);
        ApplyTheme();                                  // (again: now the saved theme and accent are known)
        _ = System.Threading.Tasks.Task.Run(() => ExtensionFiles.Ensure());           // the browser extension is unpacked next to the settings (and kept current)
        // another Windows user (signed in at the same time) or another program may hold 6800: take the next free port
        int chosen = 0;
        foreach (int candidate in explicitPort ? new[] { port } : Enumerable.Range(port, 31))
        {
            _api = new ApiServer(_manager, candidate, which => Dispatcher.Invoke(() => ShowTab("downloads")),
                d => Dispatcher.BeginInvoke(() => new CaptureWindow(_manager, d).ShowOnTop()),
                (files, format) => Dispatcher.BeginInvoke(() => HandleConvert(files, format)),
                (op, files) => Dispatcher.BeginInvoke(() => HandleArchive(op, files)),
                (op, files) => Dispatcher.BeginInvoke(() => HandleTool(op, files)));
            if (_api.Start()) { chosen = candidate; break; }
        }
        if (chosen == 0)
        {
            UMessage.Show($"Utylix could not find a free port to listen on (it tried 127.0.0.1:{port} to {(explicitPort ? port : port + 30)}).\nAnother program is probably using them.",
                "Utylix", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown();
            return;
        }
        ApiPort.Publish(dataDir, chosen);             // the browser link and Explorer's menus find this copy through it

        _shell = new ShellWindow(_manager);
        _ = Dispatcher.BeginInvoke(() => _shell.Page<DashboardPage>("home"));            // starts the fan helper by itself when that is set up (no click)
        Recorder.CleanLeftovers();
        _shortcuts = new Shortcuts();
        _shortcuts.Pressed += StartCaptureFromShortcut;
        _shortcuts.RecordPressed += () => { if (_shell != null) _ = _shell.Page<RecorderPage>("recorder").ToggleAsync(); };
        _shortcuts.OpenPressed += OpenUtylix;
        // a hook can be lost while the PC sleeps or is locked: put it in again
        Microsoft.Win32.SystemEvents.PowerModeChanged += (_, ev) => { if (ev.Mode == Microsoft.Win32.PowerModes.Resume) _shortcuts?.Refresh(); };
        Microsoft.Win32.SystemEvents.SessionSwitch += (_, _) => _shortcuts?.Refresh();
        _shortcuts.PausePressed += () => { if (_recordingPage != null) _ = _recordingPage.TogglePauseAsync(); };
        ApplyShortcuts();
        CreateTray();
        // clicking the "download complete" notice opens the folder with the file selected
        _manager.Completed += d => Dispatcher.BeginInvoke(() =>
        {
            string? path = d.FinalPathOrNull;
            Balloon(4000, "Download complete", (d.FileName ?? "") + "\nClick to open its folder", System.Windows.Forms.ToolTipIcon.Info, () => Reveal(path));
            AfterDownload(d.AfterDone, path);
        });
        _manager.Notice += (title, text, error) => Dispatcher.BeginInvoke(() =>
            Balloon(7000, title, text, error ? System.Windows.Forms.ToolTipIcon.Warning : System.Windows.Forms.ToolTipIcon.Info, null));
        SessionEnding += (_, _) => Quit();

        // let the browser extension start us when we're closed (registered for this user only; --no-register skips it in tests)
        // A copy started from a build folder (bin\Debug, bin\Release: tests, development) must not change the registrations of
        // the installed program (Explorer menus, browser link, Start with Windows) unless it is told to with --register.
        bool devBuild = (Environment.ProcessPath ?? "").Contains(@"\bin\Release\", StringComparison.OrdinalIgnoreCase) ||
                        (Environment.ProcessPath ?? "").Contains(@"\bin\Debug\", StringComparison.OrdinalIgnoreCase);
        NoRegister = e.Args.Contains("--no-register") || (devBuild && !e.Args.Contains("--register"));
        if (!NoRegister)
        {
            MigrateAutoStart();
            NativeHost.Register(dataDir, _manager.Config.AllowBrowserStart);
            ShellMenu.Register(dataDir, _manager.Config.ExplorerMenu);       // right-click -> Convert on pictures, videos, music
            ShellMenu.RegisterArchive(dataDir, _manager.Config.ExplorerArchiveMenu);   // right-click -> Extract / Add to ZIP
            ShellMenu.RegisterBackground(dataDir, _manager.Config.ExplorerBgMenu);     // right-click -> Remove background
            ShellMenu.RegisterPlayer(dataDir, _manager.Config.ExplorerPlayMenu);       // right-click -> Play with Utylix, and "Open with"
            ShellMenu.RegisterViewer(dataDir);                                         // "Open with" Utylix on pictures
            ShellMenu.RegisterPdf(dataDir);                                            // "Open with" Utylix PDF on .pdf files
            ShellMenu.RegisterPdfTools(dataDir, _manager.Config.ExplorerPdfMenu);       // right-click -> Reduce file size, Combine into one PDF, Convert to PDF
            ShellMenu.RegisterMemory(dataDir, _manager.Config.ExplorerMemoryMenu);      // desktop right-click -> Free up memory
            Installer.RefreshAppsEntry();                                              // the version shown in Settings > Apps
            ShellMenu.HidePlainExeFromOpenWith();                                      // (only the named entries: Utylix Editor, Utylix Photos, ...)
            ShellMenu.RegisterTorrent(_manager.Config.TorrentHandler);                 // magnet links and .torrent files can be opened with Utylix
        }
        MemoryGuard.Ensure(dataDir);                                                   // limits chosen in "Memory limits": watched while Utylix runs
        FpsOverlay.Apply(dataDir);                                                     // (and the "Show FPS" counters, only when a row asks for one)
        // (and looked at every half minute: a guard that ended, for example while Utylix was restarting, is started again; nothing happens when the list is empty)
        _guardTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _guardTimer.Tick += (_, _) => MemoryGuard.Ensure(dataDir);
        _guardTimer.Start();
        _quickBackground = new QuickBackground((title, text, error, reveal) => Dispatcher.BeginInvoke(() =>
            Balloon(error ? 7000 : 5000, title, reveal != null ? text + "\nClick to open its folder" : text,
                    error ? System.Windows.Forms.ToolTipIcon.Warning : System.Windows.Forms.ToolTipIcon.Info, reveal != null ? () => Reveal(reveal) : null)),
            () => Dispatcher.Invoke(EnsureBackgroundModel));
        _quickSmall = new QuickPdfSmall((title, text, error, reveal) => Dispatcher.BeginInvoke(() =>
            Balloon(error ? 7000 : 6000, title, reveal != null ? text + "\nClick to open its folder" : text,
                    error ? System.Windows.Forms.ToolTipIcon.Warning : System.Windows.Forms.ToolTipIcon.Info, reveal != null ? () => Reveal(reveal) : null)));
        _quick = new QuickConverter((title, text, error, reveal) => Dispatcher.BeginInvoke(() =>
            Balloon(error ? 7000 : 4000, title, reveal != null ? text + "\nClick to open its folder" : text,
                    error ? System.Windows.Forms.ToolTipIcon.Warning : System.Windows.Forms.ToolTipIcon.Info, reveal != null ? () => Reveal(reveal) : null)));

        // copied a link to a file or a video page? offer to download it
        ClipboardWatch = new ClipboardWatcher(_manager, offer => new ToastWindow(offer, () => AcceptOffer(offer)).Show());
        ClipboardWatch.Start();

        // now and then: is there a newer Utylix? (asks before installing anything)
        new AppUpdateWatcher(_manager, release => Dispatcher.BeginInvoke(() =>
            Balloon(10000, "Utylix " + release.Version.ToString(3) + " is available", "Click to see what's new and update",
                    System.Windows.Forms.ToolTipIcon.Info, () => AppUpdateWindow.ShowWindow(_manager, release))),
            now: e.Args.Contains("--updates-now")).Start();
        if (e.Args.Contains("--updated"))
            Dispatcher.BeginInvoke(() => Balloon(5000, "Utylix updated", "You now have Utylix " + AppUpdater.CurrentText, System.Windows.Forms.ToolTipIcon.Info, null));

        // now and then: is there a newer yt-dlp? (asks before installing anything)
        new YtDlpUpdater(_manager, (latest, installed) => Dispatcher.BeginInvoke(() => new UpdateWindow(latest, installed).ShowOnTop()),
                         now: e.Args.Contains("--updates-now")).Start();

        if (toolCmd != null)                                                               // started by the right-click menu: no main window
        {
            if (toolCmd.Value.Op == "view") { _ephemeral = true; ViewerWindow.AnyClosed += MaybeQuitAfterArchive; }            // a double-clicked picture: go away when the viewer is closed
            if (toolCmd.Value.Op is "pdf" or "pdf-reduce" or "pdf-combine" or "pdf-batch")                                                   // a double-clicked PDF, or a PDF tool from the right-click menu: go away when its window is closed
            {
                _ephemeral = true;
                PdfWindow.AnyClosed += MaybeQuitAfterArchive; PdfReduceWindow.AnyClosed += MaybeQuitAfterArchive; PdfCombineWindow.AnyClosed += MaybeQuitAfterArchive; PdfBatchWindow.AnyClosed += MaybeQuitAfterArchive;
            }
            if (toolCmd.Value.Op.StartsWith("pdf-small")) { _ephemeral = true; QuickPdfSmall.Idle += () => Dispatcher.BeginInvoke(MaybeQuitAfterArchive); }   // a small copy from the right-click menu: go away when all are made
            if (toolCmd.Value.Op == "office-pdf") { _ephemeral = true; OfficePdfQueue.Idle += () => Dispatcher.BeginInvoke(MaybeQuitAfterArchive); }   // converting a Word / Excel file: go away when all are done
            if (toolCmd.Value.Op == "play") { _ephemeral = true; PlayerWindow.AnyClosed += MaybeQuitAfterArchive; MusicWindow.AnyClosed += MaybeQuitAfterArchive; }   // a double-clicked video: go away when the player is closed
            HandleTool(toolCmd.Value.Op, toolCmd.Value.Files);
        }
        else if (convert != null) HandleConvert(convert.Value.Files, convert.Value.Format);   // started by the right-click menu: no main window
        else if (archiveCmd != null)
        {
            _ephemeral = archiveCmd.Value.Op is "open" or "add";               // double-clicked a .zip: show it, and go away when it is closed
            ArchiveWindow.AnyClosed += MaybeQuitAfterArchive;
            HandleArchive(archiveCmd.Value.Op, archiveCmd.Value.Files);
        }
        else if (!e.Args.Contains("--minimized")) ShowTab("downloads");
    }

    [System.Runtime.InteropServices.DllImport("shlwapi.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int StrCmpLogicalW(string a, string b);

    // ---------- Remove background / Play (Explorer right-click) ----------
    private QuickBackground? _quickBackground;
    private QuickPdfSmall? _quickSmall;
    private System.Windows.Threading.DispatcherTimer? _guardTimer;

    /// <summary>"Utylix.exe a.pdf" (no command): the command that file needs (--pdf, --view, --play, --torrent, --archive-open), or null.</summary>
    private static string[]? PlainFile(string[] args)
    {
        if (args.Length == 0 || args.Any(a => a.StartsWith("--", StringComparison.Ordinal))) return null;
        if (args.All(TorrentSource.IsMagnet)) return new[] { "--torrent" }.Concat(args).ToArray();
        // a shortcut (.lnk, e.g. from Recent) is followed to the file; a .pdf is passed on even when File.Exists says no (a server that answers late):
        // the PDF window then shows the real reason instead of Utylix just opening its own window
        var files = args.Where(a => a.Length > 0).Select(Engine.OpenPath.Resolve).Where(a => PdfWindow.IsPdf(a) || File.Exists(a)).ToArray();
        if (files.Length == 0) return null;
        string f = files[0], ext = Path.GetExtension(f).TrimStart('.');
        string? flag = PdfWindow.IsPdf(f) ? "--pdf"
                     : ViewerWindow.IsViewable(f) ? "--view"
                     : PlayerMedia.IsPlayable(f) ? "--play"
                     : ext.Equals("torrent", StringComparison.OrdinalIgnoreCase) ? "--torrent"
                     : ArchiveService.Extensions.Contains(ext, StringComparer.OrdinalIgnoreCase) ? "--archive-open"
                     : null;
        return flag == null ? null : new[] { flag }.Concat(files).ToArray();
    }

    private static (string Op, List<string> Files)? ParseTool(string[] args)
    {
        if (args.Contains("--extension-help")) return ("extension", new List<string>());    // shows how to add the browser extension
        if (args.Contains("--snip")) return ("snip", new List<string>());                  // opens the Snip window
        if (args.Contains("--brightness")) return ("brightness", new List<string>());       // opens the brightness panel
        if (args.Contains("--memory-limits")) return ("memory-limits", new List<string>()); // opens the Memory limits window
        int i = Array.FindIndex(args, a => a is "--remove-bg" or "--play" or "--torrent" or "--view" or "--pdf" or "--pdf-small5" or "--pdf-small2" or "--pdf-small1" or "--pdf-reduce" or "--pdf-combine" or "--pdf-batch" or "--to-pdf" or "--office-pdf");
        if (i < 0) return null;
        // (a shortcut from Explorer's Recent list is followed to the file it points at before the running copy is asked to open it)
        var files = args.Skip(i + 1).Where(a => !a.StartsWith("--", StringComparison.Ordinal) && a.Length > 0).Select(OpenPath.Resolve).ToList();
        // "Convert to PDF" on pictures and "Combine into one PDF" on PDFs end up in the same window
        return files.Count == 0 ? null : (args[i] == "--to-pdf" ? "pdf-combine" : args[i].TrimStart('-'), files);
    }

    private void HandleTool(string op, List<string> files, bool batched = false)
    {
        if (!batched && op is "pdf-reduce" or "pdf-combine" or "pdf-batch") { BatchPack(op, files); return; }     // the whole selection in one window
        if (op == "pdf-batch") { PdfBatchWindow.ShowFiles(files.Where(PdfWindow.IsPdf)); return; }
        if (op is "pdf-reduce" or "pdf-combine")
        {
            // in the order Explorer shows them (by name, numbers counted as numbers): page1, page2, … page10
            files.Sort((a, b) => StrCmpLogicalW(Path.GetFileName(a), Path.GetFileName(b)));
            if (op == "pdf-reduce") PdfReduceWindow.Show(files);
            else PdfCombineWindow.Show(files);
        }
        else if (op is "pdf-small5" or "pdf-small2" or "pdf-small1") _quickSmall?.Enqueue(files.Where(PdfWindow.IsPdf), op == "pdf-small5" ? 5L * 1024 * 1024 : op == "pdf-small2" ? 2L * 1024 * 1024 : 1024L * 1024);
        else if (op == "office-pdf") OfficePdfQueue.Enqueue(files.Where(OfficeToPdf.IsOffice));
        else if (op == "remove-bg") _quickBackground?.Enqueue(files.Where(BackgroundRemover.IsPicture));
        else if (op == "play")
        {
            // songs go to the music player, videos to the video player (a mix: each to its own)
            var songs = files.Where(PlayerMedia.IsAudio).ToList();
            var videos = files.Where(f => !PlayerMedia.IsAudio(f)).ToList();
            if (songs.Count > 0) MusicWindow.Open(songs);
            if (videos.Count > 0) PlayerWindow.Open(videos);
        }
        else if (op == "view") ViewerWindow.Open(files);
        else if (op == "pdf") PdfWindow.Open(files);
        else if (op == "torrent") { foreach (var source in files.Where(TorrentSource.Is)) _manager!.Add(source, null, null); ShowTab("downloads"); }
        else if (op == "brightness") BrightnessWindow.ShowPanel();
        else if (op == "update") AppUpdateWindow.ShowWindow(_manager!);
        else if (op == "snip") SnipWindow.Get(_manager!).Open();
        else if (op == "memory-limits") MemoryLimitsWindow.ShowPanel();
        else if (op == "extension") ExtensionFiles.ShowHelp();
    }

    /// <summary>Asks before the one-time download of the AI model; true when the model is there.</summary>
    public static bool EnsureBackgroundModel()
    {
        if (BackgroundRemover.HasModel) return true;
        var window = new ToolDownloadWindow("Background Remover",
            "Background Remover needs an AI model",
            "It is downloaded once (about 170 MB) from the rembg project's GitHub page, checked against its fingerprint, and kept on this PC. " +
            "Everything runs on your computer: your pictures are never uploaded.",
            "Download (170 MB)", BackgroundRemover.InstallModelAsync);
        return window.ShowDialog() == true && BackgroundRemover.HasModel;
    }

    private static void SendTool(int port, string op, List<string> files)
    {
        string json = System.Text.Json.JsonSerializer.Serialize(new { op, files });
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        for (int attempt = 0; attempt < 40; attempt++)
        {
            try
            {
                var r = http.PostAsync($"http://127.0.0.1:{port}/api/tool", new StringContent(json, System.Text.Encoding.UTF8, "application/json")).GetAwaiter().GetResult();
                if (r.IsSuccessStatusCode) return;
                if (r.StatusCode == System.Net.HttpStatusCode.BadRequest)
                {
                    // the running copy is an older Utylix that can't do this yet: say so (instead of silently doing nothing)
                    UMessage.Show("An older Utylix is running and can't do this yet.\n\nExit it (right-click the Utylix icon by the clock > Exit), then try again.",
                                    "Utylix " + AppUpdater.CurrentText, MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
            }
            catch (Exception) { /* not listening yet */ }
            Thread.Sleep(250);
        }
    }

    // ---------- Image Converter ----------
    private QuickConverter? _quick;
    private QuickArchive? _quickArchive;
    private bool _ephemeral;         // started only to show an archive: quit again when its window closes

    private void MaybeQuitAfterArchive()
    {
        if (!_ephemeral || OfficePdfQueue.IsBusy || QuickPdfSmall.IsBusy || ArchiveWindow.Count > 0 || PlayerWindow.Count > 0 || ViewerWindow.Count > 0 || MusicWindow.Count > 0 || PdfWindow.Count > 0 || PdfReduceWindow.Count > 0 || PdfCombineWindow.Count > 0 || PdfBatchWindow.Count > 0 || (_shell?.IsVisible ?? false) || _manager == null) return;
        if (_manager.All().Any(d => d.Status is DlStatus.Downloading or DlStatus.Queued)) return;      // it is doing something else too
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (_ephemeral && !OfficePdfQueue.IsBusy && !QuickPdfSmall.IsBusy && ArchiveWindow.Count == 0 && PlayerWindow.Count == 0 && ViewerWindow.Count == 0 && MusicWindow.Count == 0 && PdfWindow.Count == 0 && PdfReduceWindow.Count == 0 && PdfCombineWindow.Count == 0 && PdfBatchWindow.Count == 0 && !(_shell?.IsVisible ?? false)) Quit();
        };
        timer.Start();
    }

    // ---------- archives (Explorer right-click, "Open with", drag onto the exe) ----------
    private static (string Op, List<string> Files)? ParseArchive(string[] args)
    {
        int i = Array.FindIndex(args, a => a is "--archive-open" or "--archive-add" or "--extract-here" or "--extract-to" or "--extract-files" or "--zip-add");
        if (i < 0) return null;
        string op = args[i] switch { "--archive-open" => "open", "--archive-add" => "add", "--extract-here" => "extract-here", "--extract-to" => "extract-to", "--extract-files" => "extract-ask", _ => "zip-add" };
        // (only "open" follows a shortcut from Explorer's Recent list: "Add to archive" packs the shortcut itself)
        var files = args.Skip(i + 1).Where(a => !a.StartsWith("--", StringComparison.Ordinal) && a.Length > 0).Select(a => op == "open" ? OpenPath.Resolve(a) : a).ToList();
        return files.Count == 0 ? null : (op, files);
    }

    // Explorer starts one Utylix process PER selected file; each hands its file over here. Wait until they have all arrived, so the
    // whole selection ends up in ONE archive (the wait restarts with every arrival, and never lasts longer than a few seconds).
    private readonly Dictionary<string, List<string>> _packBatch = new();
    private System.Windows.Threading.DispatcherTimer? _packTimer;
    private DateTime _packFirst;

    private void BatchPack(string op, List<string> files)
    {
        if (!_packBatch.TryGetValue(op, out var list)) _packBatch[op] = list = new List<string>();
        foreach (var f in files) if (!list.Contains(f, StringComparer.OrdinalIgnoreCase)) list.Add(f);
        if (_packTimer == null)
        {
            _packFirst = DateTime.UtcNow;
            _packTimer = new System.Windows.Threading.DispatcherTimer();
            _packTimer.Tick += (_, _) =>
            {
                _packTimer!.Stop();
                var ready = _packBatch.ToList();
                _packBatch.Clear();
                _packTimer = null;
                foreach (var (o, fs) in ready)
                    if (o is "pdf-reduce" or "pdf-combine" or "pdf-batch") HandleTool(o, fs, batched: true);
                    else HandleArchive(o, fs, batched: true);
            };
        }
        _packTimer.Stop();
        _packTimer.Interval = (DateTime.UtcNow - _packFirst).TotalSeconds > 5 ? TimeSpan.FromMilliseconds(50) : TimeSpan.FromMilliseconds(1800);
        _packTimer.Start();
    }

    private void HandleArchive(string op, List<string> files, bool batched = false)
    {
        if (!batched && op is "add" or "zip-add") { BatchPack(op, files); return; }
        if (op == "open") ArchiveWindow.OpenArchive(files[0]);            // its own window, like WinRAR: no main Utylix window
        else if (op == "add") ArchiveWindow.NewArchive(files);
        else if (op == "extract-ask") AskWhereToExtract(files);
        else
        {
            _quickArchive ??= NewQuickArchive();
            _quickArchive.Enqueue(op, files);
        }
    }

    private readonly List<string> _askPending = new();
    private bool _asking;

    /// <summary>"Extract files…": ask for a folder once, then extract every archive of the selection into it.</summary>
    private void AskWhereToExtract(List<string> files)
    {
        _askPending.AddRange(files);
        if (_asking) return;                       // the folder question is already open: these join the same answer
        _asking = true;
        try
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Extract to…", InitialDirectory = Path.GetDirectoryName(files[0]) };
            bool ok = dlg.ShowDialog() == true;
            var chosen = _askPending.ToList();
            _askPending.Clear();
            if (!ok) return;
            _quickArchive ??= NewQuickArchive();
            _quickArchive.Enqueue("extract-to-folder", chosen, dlg.FolderName);
        }
        finally { _asking = false; }
    }

    private QuickArchive NewQuickArchive() => new(
        (title, text, error, reveal) => Dispatcher.BeginInvoke(() =>
            Balloon(error ? 7000 : 5000, title, reveal != null ? text + "\nClick to open its folder" : text,
                    error ? System.Windows.Forms.ToolTipIcon.Warning : System.Windows.Forms.ToolTipIcon.Info, reveal != null ? () => Reveal(reveal) : null)),
        file => Dispatcher.BeginInvoke(() => HandleArchive("open", new List<string> { file })));     // needs a password: continue in its window

    private static void SendArchive(int port, string op, List<string> files)
    {
        string json = System.Text.Json.JsonSerializer.Serialize(new { op, files });
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        for (int attempt = 0; attempt < 40; attempt++)
        {
            try
            {
                var r = http.PostAsync($"http://127.0.0.1:{port}/api/archive", new StringContent(json, System.Text.Encoding.UTF8, "application/json")).GetAwaiter().GetResult();
                if (r.IsSuccessStatusCode) return;
            }
            catch (Exception) { /* not listening yet */ }
            Thread.Sleep(250);
        }
    }

    private static (List<string> Files, string? Format)? ParseConvert(string[] args)
    {
        int i = Array.FindIndex(args, a => a is "--convert-to" or "--convert");
        if (i < 0) return null;
        string? format = null;
        int start = i + 1;
        if (args[i] == "--convert-to")
        {
            if (i + 1 >= args.Length) return null;
            format = args[i + 1].Trim().TrimStart('.').ToLowerInvariant();
            if (format == "jpeg") format = "jpg";
            if (format == "tif") format = "tiff";
            if (!MediaConverter.IsTarget(format)) return null;
            start = i + 2;
        }
        var files = args.Skip(start).Where(a => !a.StartsWith("--", StringComparison.Ordinal) && a.Length > 0).ToList();
        return files.Count == 0 ? null : (files, format);
    }

    /// <summary>Right-click -> Convert: a format means "just do it in the background", none means "open the converter window".</summary>
    private void HandleConvert(List<string> files, string? format)
    {
        if (format != null) _quick?.Enqueue(files.Where(MediaConverter.IsSupported), format);
        else OpenConverter(files);
    }

    /// <summary>Opens the Image Converter tab, optionally with pictures already in its list.</summary>
    public static void OpenConverter(IEnumerable<string>? files)
    {
        var app = (App)Current;
        app.ShowTab("converter");
        if (files != null && app._shell != null) app._shell.Page<ConverterPage>("converter").AddFiles(files);
    }

    /// <summary>
    /// The copy of the program that Explorer started hands its file to the running one. The running one may still be
    /// starting up (first click after boot), so try for a few seconds.
    /// </summary>
    private static void SendConvert(int port, List<string> files, string? format)
    {
        string json = System.Text.Json.JsonSerializer.Serialize(new { files, to = format });
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        for (int attempt = 0; attempt < 40; attempt++)
        {
            try
            {
                var r = http.PostAsync($"http://127.0.0.1:{port}/api/convert", new StringContent(json, System.Text.Encoding.UTF8, "application/json")).GetAwaiter().GetResult();
                if (r.IsSuccessStatusCode) return;
            }
            catch (Exception) { /* not listening yet */ }
            Thread.Sleep(250);
        }
    }

    public static ClipboardWatcher? ClipboardWatch { get; private set; }
    public static string DataDir { get; private set; } = "";
    public static bool NoRegister { get; private set; }

    /// <summary>The user clicked "Download" on the copied-link popup.</summary>
    private async void AcceptOffer(ClipboardOffer offer)
    {
        if (_manager == null) return;
        bool confirm = _manager.Config.ConfirmCaptured;
        if (offer.Kind == OfferKind.File)
        {
            if (TorrentSource.Is(offer.Url)) { _manager.Add(offer.Url, null, null); ShowTab("downloads"); return; }    // a magnet link / .torrent: the torrent engine takes it, nothing to confirm
            if (confirm) new CaptureWindow(_manager, _manager.AddAwaiting(offer.Url, null, null)).ShowOnTop();
            else _manager.Add(offer.Url, null, null);
            return;
        }

        // a video page (YouTube, Facebook, ...): yt-dlp reads it, then the usual "New download" window opens
        if (!Tools.HasYtDlp)
        {
            _tray?.ShowBalloonTip(6000, "Video support isn't installed",
                "Open Utylix > Settings > Video sites and click Install.", System.Windows.Forms.ToolTipIcon.Warning);
            return;
        }
        _tray?.ShowBalloonTip(3000, "Reading the video…", offer.Title, System.Windows.Forms.ToolTipIcon.Info);
        try
        {
            var info = await MediaService.GetInfoAsync(offer.Url, null, null, null, System.Threading.CancellationToken.None);
            // best quality up to 1080p, picture and sound in one file
            var best = info.Options.Where(o => o.Available && o.Id.StartsWith("h:") && int.Parse(o.Id[2..]) <= 1080)
                                   .OrderByDescending(o => int.Parse(o.Id[2..])).FirstOrDefault()
                       ?? info.Options.FirstOrDefault(o => o.Available && (o.Id == "best" || o.Id.StartsWith("h:")))
                       ?? info.Options.First(o => o.Available);
            var d = _manager.AddMedia(offer.Url, best.Id, info.Title, best.Size, null, null, awaiting: confirm);
            if (confirm) new CaptureWindow(_manager, d).ShowOnTop();
        }
        catch (Exception ex)
        {
            _tray?.ShowBalloonTip(7000, "Couldn't read that video", ex.Message, System.Windows.Forms.ToolTipIcon.Warning);
        }
    }

    // ---------- window / tray ----------
    private static void Bring(Window? w)
    {
        if (w == null) return;
        w.Show();
        if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
        w.Activate();
        w.Topmost = true;      // reliably bring to front, then let go
        w.Topmost = false;
    }

    /// <summary>true while a screen capture is being taken (Utylix hides itself, and must not announce that).</summary>
    public static bool Capturing { get; set; }

    /// <summary>Show Utylix on a tool from anywhere in the program.</summary>
    public static void Show(string key) => ((App)Current).ShowTab(key);

    /// <summary>A notice from the tray icon; clicking it shows the file in Explorer when a path is given.</summary>
    public static void Notify(string title, string text, string? revealPath) =>
        ((App)Current).Balloon(4000, title, revealPath != null ? text + "\nClick to open its folder" : text,
                               System.Windows.Forms.ToolTipIcon.Info, revealPath != null ? () => Reveal(revealPath) : null);

    // ---------- screen capture shortcuts ----------
    private Shortcuts? _shortcuts;

    /// <summary>Turn the capture shortcuts on/off to match the settings (also called after Settings are saved).</summary>
    public static void ApplyShortcuts()
    {
        var app = (App)Current;
        if (app._manager == null || app._shortcuts == null) return;
        var c = app._manager.Config;
        var (ctrlAlt, win, record, pause) = app._shortcuts.Apply(c.ShotCtrlAltS, c.ShotWinS, c.RecHotkey, c.OpenWinF);
        var refused = new List<string>();
        if (!ctrlAlt) refused.Add("Ctrl + Alt + S");
        if (!win) refused.Add(c.OpenWinF && !c.ShotWinS ? "Win + F" : "Win + S / Win + F");
        if (!record) refused.Add("Ctrl + Alt + R");
        if (!pause) refused.Add("Ctrl + Alt + P");
        if (refused.Count > 0)
            Notify("Shortcut not available", string.Join(" and ", refused) + " couldn't be used: another program already has it.", null);
    }

    // ---------- screen recorder: tray icon shows that it is recording ----------
    private RecorderPage? _recordingPage;
    private System.Windows.Forms.ToolStripItem? _stopRecordingItem;

    public static void SetRecordingState(bool recording, RecorderPage page)
    {
        var app = (App)Current;
        app._recordingPage = recording ? page : null;
        if (app._stopRecordingItem != null) app._stopRecordingItem.Enabled = recording;
        if (app._tray != null) app._tray.Text = recording ? "Utylix - recording…" : "Utylix";
    }

    /// <summary>Win + S / Ctrl + Alt + S / the tray entry: take a snip (the Snip window comes up afterwards with the picture).</summary>
    private void StartCaptureFromShortcut()
    {
        if (_manager == null || Capturing) return;
        SnipWindow.StartCapture(_manager);
    }

    /// <summary>Hides every Utylix window that is showing (so a capture never contains Utylix); the returned action shows them again.</summary>
    public static Action HideForCapture()
    {
        // the video player, the photo viewer and the PDF editor always stay: what they show is exactly what a snip of the screen is for.
        // The snip window itself (and notices) always get out of the way; the other Utylix windows only when Settings says so.
        bool hideAll = ((App)Current)._manager?.Config.ShotHideWindows == true;
        var shown = Current.Windows.Cast<Window>().Where(w => w.IsVisible && w is not (CaptureOverlay or PlayerWindow or ViewerWindow or PdfWindow)
                                                              && (hideAll || w is SnipWindow or ToastWindow)).ToList();
        foreach (var w in shown) w.Hide();
        return () => { foreach (var w in shown) { try { w.Show(); } catch (InvalidOperationException) { /* closed meanwhile */ } } };
    }

    /// <summary>Bring the window forward on the given tool ("downloads", "converter", "capture", "recorder", "player").</summary>
    /// <summary>Win + F: bring Utylix up on the tool it was on; pressed again while it is in front, it goes back to the tray.</summary>
    private void OpenUtylix()
    {
        if (_shell == null) return;
        if (_shell.IsVisible && _shell.IsActive && _shell.WindowState != WindowState.Minimized) { _shell.Hide(); return; }
        ShowTab(string.IsNullOrEmpty(_shell.CurrentKey) ? "downloads" : _shell.CurrentKey);
    }

    private void ShowTab(string key)
    {
        if (_shell == null) return;
        _ephemeral = false;                    // the main window was asked for: Utylix stays
        _shell.SelectTab(key);
        Bring(_shell);
    }

    // ---------- notices from the tray icon (a click can do something) ----------
    private Action? _balloonClick;

    private void Balloon(int ms, string title, string text, System.Windows.Forms.ToolTipIcon icon, Action? onClick)
    {
        _balloonClick = onClick;
        _tray?.ShowBalloonTip(ms, title, text, icon);
    }

    /// <summary>What was chosen in the New download window: open the file, or show it in its folder.</summary>
    private void AfterDownload(string? what, string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
        if (what == "folder") { Reveal(path); return; }
        if (what != "open") return;
        if (Util.IsRunnable(path))          // opening a program or script would run it: show it instead, and say why
        {
            Reveal(path);
            Balloon(6000, "Not opened automatically", "Programs and scripts are never run by themselves. It is selected in its folder.",
                    System.Windows.Forms.ToolTipIcon.Info, null);
            return;
        }
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { Reveal(path); }   // nothing installed to open it
    }

    /// <summary>Show a file (or folder) in Explorer.</summary>
    private static void Reveal(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            if (File.Exists(path)) System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{path}\"");
            else if (Directory.Exists(path)) System.Diagnostics.Process.Start("explorer.exe", $"\"{path}\"");
            else if (Directory.Exists(Path.GetDirectoryName(path) ?? "")) System.Diagnostics.Process.Start("explorer.exe", $"\"{Path.GetDirectoryName(path)}\"");
        }
        catch (Exception) { /* nothing more to do */ }
    }

    internal static void LogError(Exception? e)
    {
        try { File.AppendAllText(Path.Combine(string.IsNullOrEmpty(DataDir) ? Path.GetTempPath() : DataDir, "error.log"), $"{DateTime.Now:s} {e}{Environment.NewLine}"); }
        catch (Exception) { /* nowhere to write it: nothing more to do */ }
    }

    // ---------- coming from the old name (IDM Clone) ----------
    /// <summary>First start after the rename: bring settings, history and the yt-dlp/ffmpeg tools over from the old folder.</summary>
    private static void MigrateLegacyData(string oldDir, string newDir)
    {
        if (!Directory.Exists(oldDir) || Directory.Exists(newDir)) return;
        try { Directory.Move(oldDir, newDir); return; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* still in use? copy instead */ }
        try { CopyDirectory(oldDir, newDir); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* start fresh rather than fail */ }
    }

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var f in Directory.GetFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)), true);
        foreach (var d in Directory.GetDirectories(from)) CopyDirectory(d, Path.Combine(to, Path.GetFileName(d)));
    }

    /// <summary>"Start with Windows" was set under the old name, or the exe moved: point the entry at this exe.</summary>
    private static void MigrateAutoStart()
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            bool wasOn = key.GetValue(LegacyRunValue) != null || key.GetValue(RunValue) != null;
            key.DeleteValue(LegacyRunValue, false);
            if (wasOn) key.SetValue(RunValue, $"\"{Environment.ProcessPath}\" --minimized");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { /* not fatal */ }
    }

    private void CreateTray()
    {
        var iconStream = GetResourceStream(new Uri("pack://application:,,,/app.ico")).Stream;
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("Open Utylix", null, (_, _) => Dispatcher.Invoke(() => ShowTab("downloads")));
        menu.Items.Add("About Utylix Pro…", null, (_, _) => Dispatcher.Invoke(() => AboutWindow.ShowIt(null)));
        menu.Items.Add("Video Editor", null, (_, _) => Dispatcher.Invoke(() => OpenVidEditor()));
        menu.Items.Add("Memory limits…", null, (_, _) => Dispatcher.Invoke(MemoryLimitsWindow.ShowPanel));
        menu.Items.Add("PDF editor…", null, (_, _) => Dispatcher.Invoke(PdfWindow.Browse));
        menu.Items.Add("Screen Recorder", null, (_, _) => Dispatcher.Invoke(() => ShowTab("recorder")));
        menu.Items.Add("Check for updates…", null, (_, _) => Dispatcher.Invoke(() => AppUpdateWindow.ShowWindow(_manager!)));
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("Brightness", null, (_, _) => Dispatcher.Invoke(BrightnessWindow.ShowPanel));      // right above Exit
        menu.Items.Add("Exit", null, (_, _) => Dispatcher.Invoke(Quit));
        _tray = new System.Windows.Forms.NotifyIcon
        {
            Icon = new System.Drawing.Icon(iconStream),
            Text = "Utylix",
            Visible = true,
            ContextMenuStrip = menu,
        };
        _tray.MouseClick += (_, ev) =>
        {
            if (ev.Button == System.Windows.Forms.MouseButtons.Left) Dispatcher.Invoke(() => ShowTab("downloads"));
        };
        _tray.BalloonTipClicked += (_, _) =>
        {
            var click = _balloonClick;
            _balloonClick = null;
            if (click != null) Dispatcher.BeginInvoke(click);
        };
        if (_shell != null)
            _shell.IsVisibleChanged += (_, _) =>
            {
                if (!_shell.IsVisible && !_hintShown && !_exiting && !Capturing && _manager?.Config.TrayNotice == true)
                {
                    _hintShown = true;
                    _tray.ShowBalloonTip(3000, "Utylix is still running",
                        "It keeps running in the tray so it can take downloads from your browser.",
                        System.Windows.Forms.ToolTipIcon.Info);
                }
            };
    }

    /// <summary>false (with the reason) while something should not be interrupted by a restart.</summary>
    public bool CanRestartNow(out string reason)
    {
        reason = "";
        if (_recordingPage != null) { reason = "A screen recording is running. Stop it first, then update."; return false; }
        return true;
    }

    public void QuitForUpdate() => Quit();

    private void Quit()
    {
        if (_exiting) return;
        _exiting = true;
        _recordingPage?.StopForExit();                 // finish a recording in progress: nothing is lost
        _shortcuts?.Dispose();
        if (_shell != null) _shell.AllowClose = true;
        _api?.Stop();
        try { FanSettings.Client.StopAsync().Wait(TimeSpan.FromSeconds(3)); } catch (Exception) { /* the helper also hands the fans back by itself when we are gone */ }
        ApiPort.Clear(DataDir);
        _manager?.Shutdown();
        if (_tray != null)
        {
            _tray.Visible = false;
            _tray.Dispose();
        }
        Shutdown();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int processId);

    private static void AskRunningInstanceToShow(int port)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            http.PostAsync($"http://127.0.0.1:{port}/api/show", new StringContent("{\"window\":\"hub\"}")).GetAwaiter().GetResult();
        }
        catch (Exception) { /* nothing to do: it may still be starting */ }
    }

    // ---------- theme ----------
    /// <summary>The accent colours to choose from (key, name, for the dark theme, for the light one): all dark enough for white text on them.</summary>
    public static readonly (string Key, string Name, string Dark, string Light)[] Accents =
    {
        ("blue", "Blue", "#4F7DE8", "#2563EB"), ("purple", "Purple", "#8B5CF6", "#6D28D9"), ("teal", "Teal", "#0F9D91", "#0D7F76"),
        ("green", "Green", "#1F9D55", "#15803D"), ("orange", "Orange", "#D9680F", "#C2410C"), ("pink", "Pink", "#D6336C", "#BE185D"),
        ("red", "Red", "#D64550", "#B91C1C"),
    };

    private void ApplyTheme() => ApplyTheme(_manager?.Config.Theme ?? "system", _manager?.Config.Accent ?? "blue");

    /// <summary>Tries a theme and accent now (Settings shows the choice while it is being made); nothing is stored.</summary>
    public static void PreviewTheme(string theme, string accent)
    {
        ((App)Current).ApplyTheme(theme, accent);
        foreach (Window w in Current.Windows) WindowTheme.RefreshTitleBar(w);
    }

    /// <summary>Puts the saved theme and accent back (Settings was cancelled, or they were just saved).</summary>
    public static void ReapplyTheme()
    {
        var app = (App)Current;
        app.ApplyTheme();
        foreach (Window w in Current.Windows) WindowTheme.RefreshTitleBar(w);
    }

    private void ApplyTheme(string theme, string accent)
    {
        bool windowsDark;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            windowsDark = key?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch (Exception) { windowsDark = false; }
        IsDarkTheme = theme == "dark" || theme == "premiere" || (theme != "light" && windowsDark);

        // WPF freezes a brush kept in the resources, so its colour can't be changed: a new brush replaces it. What looks the brush up by name
        // (DynamicResource) follows by itself; what took the brush itself when it was built (code like `Background = (Brush)R("BgBrush")`) is found
        // and given the new brush below.
        var old = new Dictionary<object, string>(ReferenceEqualityComparer.Instance);
        foreach (string n in BrushNames) if (Resources[n] is SolidColorBrush b) old[b] = n;
        void Set(string name, string hex) => Resources[name] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));

        var pick = Array.Find(Accents, a => a.Key == accent);
        if (pick.Key == null) pick = Accents[0];
        if (theme == "premiere")
        {
            // the video editor's default: the flat dark grey of Premiere Pro (panels #232323 on #181818, light grey text, blue accent)
            Set("BgBrush", "#181818"); Set("CardBrush", "#232323"); Set("TextBrush", "#D4D4D4");
            Set("MutedBrush", "#8E8E8E"); Set("LineBrush", "#3A3A3A"); Set("AccentBrush", accent == "blue" ? "#2D8CEB" : pick.Dark);
            Set("OkBrush", "#4ADE80"); Set("ErrBrush", "#F87171"); Set("TrackBrush", "#333333");
            Set("ConnBrush", "#2DD4BF");
        }
        else if (IsDarkTheme)
        {
            Set("BgBrush", "#12151C"); Set("CardBrush", "#1A1F2B"); Set("TextBrush", "#E6E9F0");
            Set("MutedBrush", "#8B93A5"); Set("LineBrush", "#2A3142"); Set("AccentBrush", pick.Dark);
            Set("OkBrush", "#4ADE80"); Set("ErrBrush", "#F87171"); Set("TrackBrush", "#2A3142");
            Set("ConnBrush", "#2DD4BF");
        }
        else
        {
            Set("BgBrush", "#F5F6F8"); Set("CardBrush", "#FFFFFF"); Set("TextBrush", "#1C2333");
            Set("MutedBrush", "#6B7280"); Set("LineBrush", "#E3E6EC"); Set("AccentBrush", pick.Light);
            Set("OkBrush", "#16A34A"); Set("ErrBrush", "#DC2626"); Set("TrackBrush", "#E5E7EB");
            Set("ConnBrush", "#0D9488");
        }
        if (old.Count > 0) foreach (Window w in Current.Windows) RemapBrushes(w, old);
    }

    private static readonly string[] BrushNames = { "BgBrush", "CardBrush", "TextBrush", "MutedBrush", "LineBrush", "AccentBrush", "OkBrush", "ErrBrush", "TrackBrush", "ConnBrush" };

    /// <summary>Gives every element of the window that holds one of the old palette brushes (itself, by reference) the new brush of the same name.</summary>
    private void RemapBrushes(DependencyObject root, Dictionary<object, string> old)
    {
        var seen = new HashSet<DependencyObject>();
        void Visit(DependencyObject d)
        {
            if (!seen.Add(d)) return;
            var changes = new List<(DependencyProperty Property, string Name)>();
            var values = d.GetLocalValueEnumerator();
            while (values.MoveNext())
                if (values.Current.Value is SolidColorBrush brush && old.TryGetValue(brush, out var name)) changes.Add((values.Current.Property, name));
            foreach (var (property, name) in changes)
            {
                try { d.SetValue(property, Resources[name]); }
                catch (Exception e) when (e is InvalidOperationException or ArgumentException) { /* read-only or another type: leave it */ }
            }
            if (d is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D)
                for (int i = 0, n = System.Windows.Media.VisualTreeHelper.GetChildrenCount(d); i < n; i++) Visit(System.Windows.Media.VisualTreeHelper.GetChild(d, i));
            foreach (var child in LogicalTreeHelper.GetChildren(d).OfType<DependencyObject>()) Visit(child);
        }
        Visit(root);
    }

    // ---------- start with Windows ----------
    public static bool AutoStartEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(RunValue) != null;
        }
    }

    public static void SetAutoStart(bool enable)
    {
        if (NoRegister) return;                    // a test/development copy must not point "Start with Windows" at itself
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enable) key.SetValue(RunValue, $"\"{Environment.ProcessPath}\" --minimized");
        else key.DeleteValue(RunValue, false);
    }
}
