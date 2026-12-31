using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace ReelEdit;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        Log.Write("start v" + Application.ProductVersion + " " + string.Join(" ", args));
        Updater.AfterRestart(args);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Fatal(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Fatal(e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => { Log.Write("unobserved: " + e.Exception); e.SetObserved(); };
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm(args));
        Log.Write("exit");
    }
    static void Fatal(Exception ex)
    {
        Log.Write("FATAL: " + ex);
        MessageBox.Show("Reel Edit hit an unexpected error:\n\n" + ex?.Message + "\n\nDetails were written to " + Log.FilePath, "Reel Edit", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }
}

static class Log
{
    public static readonly string FilePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ReelEdit", "log.txt");
    public static void Write(string msg)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
            if (File.Exists(FilePath) && new FileInfo(FilePath).Length > 1_000_000) File.Delete(FilePath);
            File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {msg}{Environment.NewLine}");
        }
        catch { }
    }
}

/// <summary>
/// Native shell for the Reel Edit web app. Hosts it in WebView2 (the Edge/Chromium engine) on a
/// secure https origin so WebCodecs, hardware decode/encode and the GPU path are always available,
/// turns off background throttling so proxies and exports keep full speed when minimised, and swaps
/// browser downloads for native Save dialogs.
/// </summary>
sealed class MainForm : Form
{
    const string Host = "reeledit.local";
    const string FileHost = "files.reeledit.local"; // not folder-mapped, so WebResourceRequested owns it
    // REELEDIT_DATA_DIR lets a second (test) instance run with its own engine profile and storage
    internal static readonly string DataDir = Environment.GetEnvironmentVariable("REELEDIT_DATA_DIR") is { Length: > 0 } d ? d
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ReelEdit");

    readonly WebView2 web = new();
    readonly List<string> pendingOpen;
    readonly Dictionary<string, string> served = new(); // token → local file path, for files opened from Explorer
    readonly bool devTools;
    string lastSaveDir;

    public MainForm(string[] args)
    {
        devTools = args.Contains("--devtools");
        pendingOpen = args.Where(a => !a.StartsWith("--") && File.Exists(a)).Select(Path.GetFullPath).ToList();
        Text = "Reel Edit " + Application.ProductVersion;
        BackColor = Color.FromArgb(12, 13, 16);
        try { Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath); } catch { }
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(1600, 960);
        MinimumSize = new Size(1000, 640);
        WindowState = FormWindowState.Maximized;
        web.Dock = DockStyle.Fill;
        web.DefaultBackgroundColor = BackColor;
        Controls.Add(web);
        Load += async (_, _) =>
        {
            try { await InitAsync(); }
            catch (Exception ex) { Log.Write("init failed: " + ex); MessageBox.Show(this, "Reel Edit couldn't start its browser engine:\n\n" + ex.Message, "Reel Edit", MessageBoxButtons.OK, MessageBoxIcon.Error); Close(); }
        };
        FormClosed += (_, e) => Log.Write("closed: " + e.CloseReason);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int on = 1; // dark title bar to match the app
        DwmSetWindowAttribute(Handle, 20, ref on, sizeof(int));
    }

    async Task InitAsync()
    {
        var webDir = Path.Combine(DataDir, "web");
        Directory.CreateDirectory(webDir);
        ExtractPage(webDir);

        var flags = new List<string>
        {
            "--disable-background-timer-throttling",   // exports/proxies keep going when minimised
            "--disable-renderer-backgrounding",
            "--disable-backgrounding-occluded-windows",
            "--enable-gpu-rasterization",
            "--enable-zero-copy",
            "--ignore-gpu-blocklist",
            "--autoplay-policy=no-user-gesture-required",
            "--js-flags=--max-old-space-size=8192",      // room for in-RAM proxies on long projects
        };
        var dbgPort = Environment.GetEnvironmentVariable("REELEDIT_DEBUG_PORT");
        if (!string.IsNullOrEmpty(dbgPort)) flags.Add("--remote-debugging-port=" + dbgPort);

        CoreWebView2Environment env;
        try
        {
            env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(DataDir, "WebView2"),
                new CoreWebView2EnvironmentOptions(string.Join(" ", flags)));
            await web.EnsureCoreWebView2Async(env);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            if (MessageBox.Show(this, "Reel Edit needs the Microsoft Edge WebView2 Runtime, which isn't installed on this PC.\n\nOpen the download page now?",
                    "Reel Edit", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                Process.Start(new ProcessStartInfo("https://developer.microsoft.com/microsoft-edge/webview2/") { UseShellExecute = true });
            Close();
            return;
        }

        var cw = web.CoreWebView2;
        var s = cw.Settings;
        s.AreDefaultContextMenusEnabled = devTools;   // the app draws its own menus
        s.AreBrowserAcceleratorKeysEnabled = false;   // Ctrl+S/O/E/P etc. go to the editor, not the browser
        s.IsZoomControlEnabled = false;               // Ctrl+wheel zooms the timeline, not the page
        s.IsPinchZoomEnabled = false;
        s.IsStatusBarEnabled = false;
        s.IsSwipeNavigationEnabled = false;
        s.IsGeneralAutofillEnabled = false;
        s.IsPasswordAutosaveEnabled = false;
        s.AreDevToolsEnabled = devTools;

        cw.SetVirtualHostNameToFolderMapping(Host, webDir, CoreWebView2HostResourceAccessKind.Allow);
        cw.AddWebResourceRequestedFilter($"https://{FileHost}/*", CoreWebView2WebResourceContext.All);
        cw.WebResourceRequested += ServeOpenedFile;
        cw.DownloadStarting += OnDownloadStarting;
        cw.WebMessageReceived += OnWebMessage;
        cw.PermissionRequested += (_, e) =>
        {   // the app's own page asks for the mic only when you press Record
            if (e.PermissionKind == CoreWebView2PermissionKind.Microphone && e.Uri.StartsWith($"https://{Host}/", StringComparison.OrdinalIgnoreCase))
                e.State = CoreWebView2PermissionState.Allow;
        };
        cw.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var u) && (u.Scheme == "https" || u.Scheme == "http"))
                Process.Start(new ProcessStartInfo(e.Uri) { UseShellExecute = true });
        };
        cw.NavigationStarting += (_, e) =>
        {   // never navigate away from the app (e.g. a file dropped outside the drop zones)
            if (!e.Uri.StartsWith($"https://{Host}/", StringComparison.OrdinalIgnoreCase)) e.Cancel = true;
        };
        cw.NavigationCompleted += (_, e) => { Log.Write("page loaded: " + e.IsSuccess + " " + e.WebErrorStatus); if (e.IsSuccess) SendPendingFiles(); };
        cw.ProcessFailed += (_, e) =>
        {
            Log.Write($"webview process failed: {e.ProcessFailedKind} {e.Reason} exit={e.ExitCode} {e.ProcessDescription}");
            if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited || e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited || e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
                BeginInvoke(() =>
                {
                    if (MessageBox.Show(this, "The editor's browser engine stopped (" + e.ProcessFailedKind + ").\nYour timeline is autosaved. Reload now?", "Reel Edit", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                    { try { web.CoreWebView2.Reload(); } catch { Application.Restart(); } }
                });
        };
        Log.Write("webview ready " + env.BrowserVersionString);
        cw.Navigate($"https://{Host}/index.html");
    }

    static void ExtractPage(string webDir)
    {
        using var res = Assembly.GetExecutingAssembly().GetManifestResourceStream("ReelEdit.html");
        using var ms = new MemoryStream();
        res.CopyTo(ms);
        var bytes = ms.ToArray();
        var target = Path.Combine(webDir, "index.html");
        if (!File.Exists(target) || !File.ReadAllBytes(target).AsSpan().SequenceEqual(bytes))
            File.WriteAllBytes(target, bytes);
    }

    /* ---------- files passed on the command line / dropped on the exe ---------- */
    void SendPendingFiles()
    {
        if (pendingOpen.Count == 0) return;
        var files = pendingOpen.Select(p =>
        {
            var token = Guid.NewGuid().ToString("N");
            served[token] = p;
            return new { url = $"https://{FileHost}/{token}", name = Path.GetFileName(p), path = p };
        }).ToList();
        pendingOpen.Clear();
        Log.Write("open " + files.Count + " file(s)");
        web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "open", files }));
    }

    void ServeOpenedFile(object sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var token = e.Request.Uri.Split('/').Last();
        Log.Write("serve " + token + " " + (served.TryGetValue(token, out var lp) ? lp : "?"));
        if (!served.TryGetValue(token, out var path) || !File.Exists(path))
        {
            e.Response = web.CoreWebView2.Environment.CreateWebResourceResponse(null, 404, "Not Found", $"Access-Control-Allow-Origin: https://{Host}");
            return;
        }
        // the engine can hold the stream open long after reading it, which would block saving over a project: read those whole
        Stream fs = path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? new MemoryStream(File.ReadAllBytes(path))
            : new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 20, FileOptions.SequentialScan);
        e.Response = web.CoreWebView2.Environment.CreateWebResourceResponse(fs, 200, "OK",
            $"Content-Type: application/octet-stream\r\nContent-Length: {fs.Length}\r\nAccess-Control-Allow-Origin: https://{Host}");
    }

    /* ---------- messages from the page: self-update ---------- */
    void OnWebMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!e.Source.StartsWith($"https://{Host}/", StringComparison.OrdinalIgnoreCase)) return;
        JsonElement m;
        try { m = JsonDocument.Parse(e.WebMessageAsJson).RootElement; } catch { return; }
        var type = m.TryGetProperty("type", out var t) ? t.GetString() : null;
        if (type == "update") _ = InstallUpdate(m.GetProperty("url").GetString(), m.GetProperty("sha256").GetString());
        else if (type == "recents") _ = SendRecents();
        else if (type == "openRecent")
        {   // only files already on the list: the page can't ask for any other path
            var want = m.GetProperty("path").GetString();
            var hit = Recents.Load().FirstOrDefault(p => p.Equals(want, StringComparison.OrdinalIgnoreCase));
            if (hit != null) { pendingOpen.Add(hit); SendPendingFiles(); }
        }
        else if (type == "opened")
        {   // a project loaded fine: from a file we served, or one picked in the Open dialog
            if (m.TryGetProperty("url", out var u)) { if (served.TryGetValue(u.GetString().Split('/').Last(), out var p)) ProjectAt(p, "project"); }
            else if (e.AdditionalObjects.OfType<CoreWebView2File>().FirstOrDefault() is { } f && f.Path.Length > 0) ProjectAt(f.Path, "project");
        }
        else if (type == "save") SaveProject(m.GetProperty("path").GetString(), m.GetProperty("json").GetString());
        else if (type == "forget") { Recents.Remove(m.GetProperty("path").GetString()); _ = SendRecents(); }
        else if (type == "forgetAll") Recents.Clear();
        else if (type == "path")
        {   // empty for sounds made in the app (recordings, clean copies): they aren't files on disk
            var file = e.AdditionalObjects.OfType<CoreWebView2File>().FirstOrDefault()?.Path;
            if (!string.IsNullOrEmpty(file)) web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "path", id = m.GetProperty("id").GetString(), path = file }));
        }
        else if (type == "relink") _ = Relink(m.Clone());
        else if (type == "restart" && Updater.Installed) { Updater.Restart(); Close(); }
    }

    record Wanted(string id, string name, long size, string path);
    static readonly HashSet<string> MediaExt = new(StringComparer.OrdinalIgnoreCase) { ".mp4", ".m4v", ".mov", ".webm", ".mkv", ".ogv", ".avi",
        ".mp3", ".wav", ".ogg", ".oga", ".m4a", ".aac", ".flac", ".opus", ".weba", ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".avif", ".svg" };
    string projectDir; // where the open project was loaded from

    // hands the page readable handles (not copies, footage can be huge) for the media of a project that are still on disk
    async Task Relink(JsonElement m)
    {
        try
        {
            var items = m.GetProperty("items").Deserialize<List<Wanted>>();
            var dirs = new List<string> { m.GetProperty("dir").GetString(), projectDir };
            var found = await Task.Run(() =>
            {   // off the UI thread: a sleeping or missing drive can take seconds
                var hits = new Dictionary<string, string>();
                foreach (var w in items)
                    if (Usable(w.path)) { hits[w.id] = w.path; dirs.Add(Path.GetDirectoryName(w.path)); }
                foreach (var w in items.Where(w => !hits.ContainsKey(w.id) && !string.IsNullOrEmpty(w.name)))
                    foreach (var d in dirs.Where(d => !string.IsNullOrEmpty(d)).Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        var p = Path.Combine(d, Path.GetFileName(w.name));
                        if (Usable(p) && new FileInfo(p).Length == w.size) { hits[w.id] = p; break; }
                    }
                return hits.ToList();
            });
            Log.Write($"relink: {found.Count} of {items.Count} found");
            if (web.CoreWebView2 == null) return;
            var handles = found.Select(f => (object)web.CoreWebView2.Environment.CreateWebFileSystemFileHandle(f.Value, CoreWebView2FileSystemHandlePermission.ReadOnly)).ToList();
            var json = JsonSerializer.Serialize(new { type = "relink", items = found.Select(f => new { id = f.Key, path = f.Value }), onLoad = dirs[0] == null });
            if (handles.Count == 0) web.CoreWebView2.PostWebMessageAsJson(json); else web.CoreWebView2.PostWebMessageAsJson(json, handles);
        }
        catch (Exception ex) { Log.Write("relink failed: " + ex); }
    }

    // A project may come from someone else, so its paths aren't trusted: media files only, and no \\server
    // paths (just touching one sends your Windows login to that server). Mapped network drives are fine.
    static bool Usable(string p)
    {
        try { return !string.IsNullOrEmpty(p) && p.Length > 3 && char.IsAsciiLetter(p[0]) && p[1] == ':' && p[2] is '\\' or '/' && MediaExt.Contains(Path.GetExtension(p)) && File.Exists(p); }
        catch { return false; }
    }

    readonly HashSet<string> projectFiles = new(StringComparer.OrdinalIgnoreCase); // opened or saved in this window

    // tells the page which file its project lives in, so Ctrl+S goes back there
    void ProjectAt(string path, string type)
    {
        projectFiles.Add(path); projectDir = Path.GetDirectoryName(path); Recents.Add(path);
        web.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(new { type, path }));
    }

    void SaveProject(string path, string json)
    {
        var tmp = path + ".tmp";
        try
        {   // only over project files the user has opened or saved: the page can't pick any other path
            if (!projectFiles.Contains(path) && !Recents.Load().Contains(path, StringComparer.OrdinalIgnoreCase)) throw new Exception("this project's file isn't known any more.");
            File.WriteAllText(tmp, json); // written beside it first, so a failure can't leave half a project
            if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path);
            ProjectAt(path, "saved");
        }
        catch (Exception ex)
        {
            Log.Write("save failed: " + ex);
            try { File.Delete(tmp); } catch { }
            web.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "saveFailed", msg = ex.Message }));
        }
    }

    async Task SendRecents()
    {
        // off the UI thread: checking a file on a sleeping or missing drive can take seconds
        var list = await Task.Run(() => Recents.Load().Where(File.Exists)
            .Select(p => new { path = p, name = Path.GetFileName(p), dir = Path.GetDirectoryName(p) }).ToList());
        web.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "recents", list }));
    }

    async Task InstallUpdate(string url, string sha256)
    {
        void Post(object o) => BeginInvoke(() => web.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(o)));
        try
        {
            await Updater.Install(url, sha256, p => Post(new { type = "update", state = "progress", p }));
            Post(new { type = "update", state = "ready" });
        }
        catch (Exception ex) { Log.Write("update failed: " + ex); Post(new { type = "update", state = "failed", msg = ex.Message }); }
    }

    /* ---------- downloads → native Save dialog ---------- */
    void OnDownloadStarting(object sender, CoreWebView2DownloadStartingEventArgs e)
    {
        var deferral = e.GetDeferral();
        var suggested = Path.GetFileName(e.ResultFilePath);
        BeginInvoke(() =>
        {
            using (deferral)
            {
                var ext = Path.GetExtension(suggested).ToLowerInvariant();
                using var dlg = new SaveFileDialog
                {
                    FileName = suggested,
                    InitialDirectory = (ext == ".json" ? projectDir : null) ?? lastSaveDir ?? Environment.GetFolderPath(ext == ".json" ? Environment.SpecialFolder.MyDocuments : ext == ".png" ? Environment.SpecialFolder.MyPictures : Environment.SpecialFolder.MyVideos),
                    Filter = ext switch
                    {
                        ".mp4" => "MP4 video (*.mp4)|*.mp4",
                        ".webm" => "WebM video (*.webm)|*.webm",
                        ".json" => "Reel Edit project (*.reel.json)|*.reel.json;*.json",
                        ".png" => "PNG image (*.png)|*.png",
                        ".wav" => "WAV audio (*.wav)|*.wav",
                        ".m4a" => "M4A audio (*.m4a)|*.m4a",
                        ".mp3" => "MP3 audio (*.mp3)|*.mp3",
                        _ => "All files (*.*)|*.*",
                    },
                    OverwritePrompt = true,
                    AddExtension = true, // typing a name with no type still gets the right one
                    DefaultExt = ext.TrimStart('.'),
                    Title = ext == ".json" ? "Save project" : ext == ".png" ? "Save frame" : ext is ".wav" or ".m4a" or ".mp3" ? "Save audio" : "Save exported video",
                };
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    e.ResultFilePath = dlg.FileName;
                    e.Handled = true; // no browser download bubble
                    lastSaveDir = Path.GetDirectoryName(dlg.FileName);
                    if (ext == ".json")
                    {
                        var op = e.DownloadOperation; var file = dlg.FileName;
                        op.StateChanged += (_, _) =>
                        {
                            if (op.State != CoreWebView2DownloadState.Completed) return;
                            ProjectAt(file, "saved");
                        };
                    }
                }
                else e.Cancel = true;
            }
        });
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
}

/// <summary>Paths of the projects last opened or saved, newest first, in recent.json next to the log.</summary>
static class Recents
{
    const int Max = 10;
    static string FilePath => Path.Combine(MainForm.DataDir, "recent.json");
    public static List<string> Load()
    {
        try { return JsonSerializer.Deserialize<List<string>>(File.ReadAllText(FilePath)) ?? new(); }
        catch { return new(); } // none yet, or unreadable
    }
    public static void Add(string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        var list = Load();
        list.RemoveAll(p => p.Equals(path, StringComparison.OrdinalIgnoreCase));
        list.Insert(0, path);
        Store(list.Take(Max));
    }
    public static void Remove(string path) => Store(Load().Where(p => !p.Equals(path, StringComparison.OrdinalIgnoreCase)));
    public static void Clear() => Store(Array.Empty<string>());
    static void Store(IEnumerable<string> list)
    {
        try { File.WriteAllText(FilePath, JsonSerializer.Serialize(list)); }
        catch (Exception ex) { Log.Write("recent list not saved: " + ex.Message); }
    }
}

/// <summary>
/// Swaps in a new ReelEdit.exe from a release zip. Windows lets a running exe be renamed but not
/// overwritten, so the running one becomes ReelEdit.old.exe and the new one takes its name; the
/// current window keeps working and the next launch is the new version.
/// </summary>
static class Updater
{
    // only release downloads from this account are installed (REELEDIT_UPDATE_HOST adds a test server)
    static readonly string[] Trusted = new[] { "https://github.com/RobertRamsay/", Environment.GetEnvironmentVariable("REELEDIT_UPDATE_HOST") }
        .Where(x => !string.IsNullOrEmpty(x)).ToArray();
    static readonly string Exe = Environment.ProcessPath;
    static string Old => Path.Combine(Path.GetDirectoryName(Exe), Path.GetFileNameWithoutExtension(Exe) + ".old.exe");
    public static bool Installed { get; private set; }
    static bool busy;

    public static async Task Install(string url, string sha256, Action<double> progress)
    {
        if (Installed) return;
        if (busy) throw new Exception("an update is already downloading");
        if (!Trusted.Any(p => url.StartsWith(p, StringComparison.OrdinalIgnoreCase))) throw new Exception("untrusted download address");
        if (string.IsNullOrEmpty(sha256)) throw new Exception("the release has no checksum");
        busy = true;
        var dir = Path.Combine(Path.GetDirectoryName(Exe), "ReelEdit.update");
        try
        {
            Directory.CreateDirectory(dir);
            var zip = Path.Combine(dir, "ReelEdit.zip");
            using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(20) })
            using (var res = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead))
            {
                res.EnsureSuccessStatusCode();
                long total = res.Content.Headers.ContentLength ?? 0, got = 0, last = 0;
                using var src = await res.Content.ReadAsStreamAsync();
                using var dst = File.Create(zip);
                var buf = new byte[1 << 20];
                for (int n; (n = await src.ReadAsync(buf)) > 0;)
                {
                    await dst.WriteAsync(buf.AsMemory(0, n)); got += n;
                    if (total > 0 && got - last > total / 100) { last = got; progress((double)got / total); }
                }
            }
            string hash;
            using (var f = File.OpenRead(zip)) hash = Convert.ToHexString(SHA256.HashData(f));
            if (!hash.Equals(sha256, StringComparison.OrdinalIgnoreCase)) throw new Exception("the download is damaged (checksum mismatch)");

            var fresh = Path.Combine(dir, "ReelEdit.exe");
            using (var za = ZipFile.OpenRead(zip))
            {   // Compress-Archive on Windows PowerShell writes backslashes in entry names
                var entry = za.Entries.FirstOrDefault(x => x.FullName.Replace('\\', '/').Equals("ReelEdit/ReelEdit.exe", StringComparison.OrdinalIgnoreCase))
                    ?? throw new Exception("the zip has no ReelEdit.exe");
                entry.ExtractToFile(fresh, true);
            }
            if (FileVersionInfo.GetVersionInfo(fresh).ProductName != "Reel Edit") throw new Exception("the zip's exe isn't Reel Edit");

            if (File.Exists(Old)) File.Delete(Old); // left by an earlier update whose cleanup failed
            File.Move(Exe, Old);
            try { File.Move(fresh, Exe); }
            catch { File.Move(Old, Exe); throw; }
            Installed = true;
            Log.Write("update installed from " + url);
        }
        catch (UnauthorizedAccessException) { throw new Exception("no permission to replace " + Exe + " (move Reel Edit to a folder you own, e.g. Documents)"); }
        finally { busy = false; try { Directory.Delete(dir, true); } catch { } }
    }

    // the new exe waits for this window to close before it opens the shared browser profile
    public static void Restart() => Process.Start(new ProcessStartInfo(Exe, "--after-update " + Environment.ProcessId) { UseShellExecute = false });

    public static void AfterRestart(string[] args)
    {
        var i = Array.IndexOf(args, "--after-update");
        var pid = i >= 0 && i + 1 < args.Length && int.TryParse(args[i + 1], out var p) ? p : 0;
        var restarted = pid > 0;
        if (restarted) try { Process.GetProcessById(pid).WaitForExit(15000); } catch { }
        // a plain launch tries once: the old exe may still be running in another window
        for (var k = 0; k < (restarted ? 10 : 1) && File.Exists(Old); k++)
            try { File.Delete(Old); } catch { Thread.Sleep(300); }
    }
}
