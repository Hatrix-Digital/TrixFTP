using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Reflection;
using Microsoft.UI.Composition.SystemBackdrops;
using DispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Colors = Microsoft.UI.Colors;
using TrixFTP.Controls;
using TrixFTP.Models;
using TrixFTP.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Windows.UI;

namespace TrixFTP;

public sealed class LogVm
{
    public string Text { get; init; } = "";
    public Brush Brush { get; init; } = new SolidColorBrush(Colors.Gray);
}

public sealed partial class MainWindow : Window
{
    private sealed class TabState
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public ISession? Session;
        public ConnectConfig? Cfg;
        public bool Connected;
        public string Title = "Remote";
        public string Proto = "";
        public string Host = "";
        public string User = "";
        public string Cwd = "/";
        public List<FileItem> Items = new();
    }

    private readonly Store _store;
    private AppSettings _settings;
    private readonly SessionManager _sessions;
    private readonly TransferQueue _queue;
    private readonly Updater _updater = new();
    private readonly DispatcherQueue _dq;

    private readonly ObservableCollection<LogVm> _logs = new();
    private readonly ObservableCollection<JobVm> _jobs = new();
    private readonly Dictionary<int, JobVm> _jobVms = new();

    private readonly List<TabState> _tabs = new();
    private TabState? _active;

    private string _home = "";
    private string _downloads = "";
    private string _desktop = "";
    private string _documents = "";

    private bool _suppressQueueSettings;
    private bool _suppressQcProto;
    private bool _dockCollapsed;
    private bool _splitDragging;
    private bool _hadRealTransfer;
    private bool _manualUpdateChecked;

    private UpdateInfo? _updateInfo;
    private string? _updateFile;
    private string? _updateAction;
    private bool _updateBusy;

    private static readonly Brush[] LevelBrushes =
    {
        new SolidColorBrush(Color.FromArgb(255, 235, 100, 100)), // error
        new SolidColorBrush(Color.FromArgb(255, 230, 180, 70)),  // warn
        new SolidColorBrush(Color.FromArgb(255, 150, 160, 175)), // in/out
        new SolidColorBrush(Color.FromArgb(255, 200, 205, 215))  // info
    };

    public MainWindow()
    {
        InitializeComponent();
        Title = "TrixFTP";
        _dq = DispatcherQueue;
        ConfigureWindow();

        _store = new Store();
        _settings = _store.GetSettings();
        _sessions = new SessionManager(() => _settings.KeepAlive);
        _queue = new TransferQueue(_sessions, _store);

        LogList.ItemsSource = _logs;
        QueueList.ItemsSource = _jobs;

        InitPanes();
        WireEvents();
        _ = BootAsync();
    }

    private void ConfigureWindow()
    {
        try
        {
            AppWindow.Resize(new Windows.Graphics.SizeInt32(1440, 900));
            string ico = Path.Combine(AppContext.BaseDirectory, "Assets", "icon.ico");
            if (File.Exists(ico)) AppWindow.SetIcon(ico);
        }
        catch { }
        try
        {
            if (MicaController.IsSupported())
            {
                SystemBackdrop = new MicaBackdrop();
                Root.Background = new SolidColorBrush(Colors.Transparent);
            }
        }
        catch { }
        Closed += (_, _) =>
        {
            try { _ = _sessions.CloseAllAsync(); } catch { }
        };
    }

    private void Ui(Action a)
    {
        if (_dq.HasThreadAccess) a();
        else _dq.TryEnqueue(() => a());
    }

    private void InitPanes()
    {
        LocalPane.Init("local");
        RemotePane.Init("remote");
    }

    private void WireEvents()
    {
        AppLog.Line += e => Ui(() => AppendLog(e.Level, e.Text));

        LocalPane.NavigateRequested += p => _ = NavigateLocalAsync(p);
        LocalPane.ActionRequested += (act, name, names) => _ = RunLocalActionAsync(act, name, names);
        LocalPane.PaneSelectionChanged += UpdateStatus;
        LocalPane.MenuBuilder = item => BuildPaneMenu("local", item);
        LocalPane.PathsDropped += (paths, target, fromPane, srcSide) => _ = HandleDropAsync("local", paths, target, fromPane, srcSide);

        RemotePane.NavigateRequested += p => _ = NavigateRemoteAsync(p);
        RemotePane.ActionRequested += (act, name, names) => _ = RunRemoteActionAsync(act, name, names);
        RemotePane.PaneSelectionChanged += UpdateStatus;
        RemotePane.MenuBuilder = item => BuildPaneMenu("remote", item);
        RemotePane.PathsDropped += (paths, target, fromPane, srcSide) => _ = HandleDropAsync("remote", paths, target, fromPane, srcSide);

        _queue.JobUpdated += (j, prog) => Ui(() => OnJobUpdated(j, prog));
        _queue.AskRequested += req => Ui(() => _ = HandleAskAsync(req));
        _queue.Cleared += () => Ui(OnQueueCleared);
        _queue.AllDone += () => Ui(OnAllDone);
        _sessions.SessionClosed += sid => Ui(() => OnSessionClosed(sid));

        Root.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(OnRootKeyDown), true);
    }

    // ================= boot =================
    private async Task BootAsync()
    {
        try
        {
            _home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            _desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            _documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            _downloads = Path.Combine(_home, "Downloads");
            if (!Directory.Exists(_downloads)) _downloads = _home;

            LocalPane.SetQuickDirs(_home, _downloads, _desktop, _documents);
            LocalPane.SetDrives(LocalFs.ListDrives());
            _suppressQueueSettings = true;
            MaxParallelBox.Value = _settings.MaxParallel;
            SpeedBox.Value = _settings.SpeedLimit;
            _suppressQueueSettings = false;

            LocalPane.SetPath(_home);
            await NavigateLocalAsync(_home);

            CreateTab();
            UpdateDockTabStyles("log");
            UpdateStatus();

            string version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "2.0.0";
            AppLog.Info($"TrixFTP {version} (Windows) ready — Quick Connect above or Site Manager (F8).");

            _ = AutoCheckUpdatesAsync();
        }
        catch (Exception ex)
        {
            AppLog.Error("Startup error: " + ex.Message);
        }
    }

    private async Task AutoCheckUpdatesAsync()
    {
        await Task.Delay(12000);
        if (_manualUpdateChecked || _updateInfo != null) return;
        await CheckForUpdatesAsync(false);
    }

    // ================= log =================
    private void AppendLog(string level, string text)
    {
        Brush brush = level switch
        {
            "error" => LevelBrushes[0],
            "warn" => LevelBrushes[1],
            "in" or "out" => LevelBrushes[2],
            _ => LevelBrushes[3]
        };
        _logs.Add(new LogVm { Text = text, Brush = brush });
        while (_logs.Count > 800) _logs.RemoveAt(0);
        try { LogList.ScrollIntoView(_logs[^1]); } catch { }
    }

    private void UpdateStatus()
    {
        string path = LocalPane.CurrentPath;
        int sel = LocalPane.SelectedItems().Count;
        StLeft.Text = $"Local: {(string.IsNullOrEmpty(path) ? "—" : path)}" + (sel > 0 ? $" — {sel} selected" : "");
    }

    // ================= tabs =================
    private TabState CreateTab(string? title = null)
    {
        var t = new TabState { Title = title ?? "Remote " + (_tabs.Count + 1) };
        _tabs.Add(t);
        _active = t;
        RenderTabs();
        ShowRemoteForTab(t);
        return t;
    }

    private void ActivateTab(TabState t)
    {
        if (_active == t) return;
        SaveActiveTabState();
        _active = t;
        ShowRemoteForTab(t);
        RenderTabs();
    }

    private void SaveActiveTabState()
    {
        if (_active == null || !_active.Connected) return;
        _active.Cwd = string.IsNullOrEmpty(RemotePane.CurrentPath) ? _active.Cwd : RemotePane.CurrentPath;
        _active.Items = RemotePane.Items.Where(i => !i.IsParent).ToList();
    }

    private void ShowRemoteForTab(TabState t)
    {
        if (t.Connected && t.Session != null)
        {
            RemotePane.SetTitle("Remote — " + t.Title + "  ·  " + (t.Proto ?? "").ToUpperInvariant());
            RemotePane.SetPath(string.IsNullOrEmpty(t.Cwd) ? "/" : t.Cwd);
            RemotePane.SetItems(t.Items, false);
            if (RemotePane.Items.Count == 0) _ = NavigateRemoteAsync(string.IsNullOrEmpty(t.Cwd) ? "/" : t.Cwd);
        }
        else
        {
            RemotePane.SetTitle("Remote — not connected");
            RemotePane.SetPath("");
            RemotePane.ShowEmptyState("No connection", "Use Quick Connect above, press F8 for Site Manager or Ctrl+S. Then browse and transfer files.");
        }
    }

    private void CloseTab(TabState t)
    {
        int i = _tabs.IndexOf(t);
        if (i < 0) return;
        if (t.Session != null)
        {
            string sid = t.Session.Id;
            t.Session = null;
            t.Connected = false;
            _ = _sessions.CloseAsync(sid);
        }
        _tabs.RemoveAt(i);
        if (_active == t)
        {
            _active = _tabs.Count > 0 ? _tabs[Math.Max(0, i - 1)] : null;
            if (_active == null) { CreateTab(); return; }
            ShowRemoteForTab(_active);
        }
        RenderTabs();
    }

    private static readonly SolidColorBrush TransparentBrush = new(Colors.Transparent);

    private void RenderTabs()
    {
        TabStrip.Children.Clear();
        foreach (var t in _tabs)
        {
            bool active = t == _active;
            var dot = new Microsoft.UI.Xaml.Shapes.Ellipse
            {
                Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center,
                Fill = new SolidColorBrush(t.Connected ? Color.FromArgb(255, 70, 190, 120) : Color.FromArgb(255, 140, 145, 155))
            };
            var title = new TextBlock
            {
                Text = t.Title, FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
                MaxWidth = 150, TextTrimming = TextTrimming.CharacterEllipsis
            };
            var proto = new TextBlock
            {
                Text = string.IsNullOrEmpty(t.Proto) ? "·" : t.Proto.ToUpperInvariant(),
                FontSize = 10, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center
            };
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            sp.Children.Add(dot);
            sp.Children.Add(title);
            sp.Children.Add(proto);

            var tabBtn = new Button
            {
                Content = sp, Background = active ? new SolidColorBrush(Color.FromArgb(46, 110, 170, 255)) : TransparentBrush,
                BorderThickness = new Thickness(0), Padding = new Thickness(10, 4, 8, 4), CornerRadius = new CornerRadius(6),
                MinHeight = 30
            };
            ToolTipService.SetToolTip(tabBtn, t.Connected ? $"Connected to {t.Host} as {t.User} — {t.Cwd}" : "Disconnected");
            tabBtn.Click += (_, _) => ActivateTab(t);

            var closeBtn = new Button
            {
                Content = new FontIcon { Glyph = "\uE711", FontSize = 10 }, Background = TransparentBrush,
                BorderThickness = new Thickness(0), Padding = new Thickness(7, 4, 7, 4), CornerRadius = new CornerRadius(6),
                MinHeight = 30
            };
            ToolTipService.SetToolTip(closeBtn, "Close tab (Ctrl+W)");
            closeBtn.Click += (_, _) => CloseTab(t);

            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 0 };
            row.Children.Add(tabBtn);
            row.Children.Add(closeBtn);
            TabStrip.Children.Add(row);
        }
        var plus = new Button
        {
            Content = new FontIcon { Glyph = "\uE710", FontSize = 12 }, Background = TransparentBrush,
            BorderThickness = new Thickness(0), Padding = new Thickness(9, 4, 9, 4), CornerRadius = new CornerRadius(6),
            MinHeight = 30
        };
        ToolTipService.SetToolTip(plus, "New tab (Ctrl+T)");
        plus.Click += (_, _) => CreateTab();
        TabStrip.Children.Add(plus);
    }

    // ================= connections =================
    private string SelectedProto()
    {
        return (QcProto.SelectedItem as ComboBoxItem)?.Tag as string ?? "ftp";
    }

    private ConnectConfig ReadQuickConnect()
    {
        int.TryParse(QcPort.Text.Trim(), out int port);
        string user = QcUser.Text.Trim();
        return new ConnectConfig
        {
            Proto = SelectedProto(),
            Host = QcHost.Text.Trim(),
            User = string.IsNullOrEmpty(user) ? "anonymous" : user,
            Password = QcPass.Password,
            Port = port > 0 ? port : null,
            VerifyTls = _settings.VerifyTls,
            TimeoutSec = 30
        };
    }

    private async Task QuickConnectAsync()
    {
        var cfg = ReadQuickConnect();
        if (string.IsNullOrEmpty(cfg.Host))
        {
            AppLog.Warn("Enter a host first.");
            QcHost.Focus(FocusState.Programmatic);
            return;
        }
        cfg.SiteName = cfg.Host;
        var t = CreateTab(cfg.Host);
        await ConnectNowAsync(cfg, t);
    }

    private async Task ConnectNowAsync(ConnectConfig cfg, TabState t)
    {
        try
        {
            AppLog.Info($"Connecting to {cfg.Host} as {cfg.User} ({cfg.Proto})…");
            var session = await _sessions.ConnectAsync(cfg);
            t.Session = session;
            t.Cfg = cfg;
            t.Connected = true;
            t.Proto = cfg.Proto;
            t.Host = cfg.Host;
            t.User = cfg.User;
            if (!string.IsNullOrEmpty(cfg.SiteName)) t.Title = cfg.SiteName!;
            t.Cwd = "/";
            t.Items = new List<FileItem>();
            if (_active != t)
            {
                SaveActiveTabState();
                _active = t;
            }
            RenderTabs();
            string cwd = "/";
            try { cwd = await session.GetwdAsync(); } catch { }
            await NavigateRemoteAsync(string.IsNullOrEmpty(cwd) ? "/" : cwd);
            AppLog.Info($"Connected: {cfg.Host}");
        }
        catch (Exception ex)
        {
            AppLog.Error($"Connect failed: {ex.Message}");
            t.Connected = false;
            t.Session = null;
            RenderTabs();
            if (_active == t) ShowRemoteForTab(t);
        }
    }

    private async Task<bool> EnsureConnectedAsync(TabState? t)
    {
        if (t == null) return false;
        if (t.Connected && t.Session != null && t.Session.IsConn) return true;
        if (t.Cfg == null) return false;
        if (t.Session != null)
        {
            try
            {
                var fresh = await _sessions.ReconnectAsync(t.Session.Id);
                if (fresh != null && fresh.IsConn)
                {
                    t.Session = fresh;
                    t.Connected = true;
                    RenderTabs();
                    return true;
                }
            }
            catch { }
        }
        await ConnectNowAsync(t.Cfg, t);
        return t.Connected && t.Session != null;
    }

    private async Task DisconnectActiveAsync()
    {
        var t = _active;
        if (t?.Session == null) return;
        string sid = t.Session.Id;
        t.Session = null;
        t.Connected = false;
        await _sessions.CloseAsync(sid);
        RenderTabs();
        if (_active == t) ShowRemoteForTab(t);
    }

    private void OnSessionClosed(string sid)
    {
        var t = _tabs.FirstOrDefault(x => x.Session?.Id == sid);
        if (t == null) return;
        t.Connected = false;
        t.Session = null;
        if (_active == t) ShowRemoteForTab(t);
        RenderTabs();
        AppLog.Warn("Session ended (" + t.Title + ")");
    }

    private ConnMeta? MetaOf(TabState? t)
    {
        if (t?.Cfg == null) return null;
        return new ConnMeta
        {
            Host = t.Cfg.Host,
            User = string.IsNullOrEmpty(t.Cfg.User) ? "anonymous" : t.Cfg.User,
            Proto = t.Cfg.Proto,
            Cfg = t.Cfg
        };
    }

    /// <summary>Call a remote operation on the active tab, reconnecting once if the link dropped.</summary>
    private async Task<T> RemoteCallAsync<T>(Func<ISession, Task<T>> fn)
    {
        var t = _active ?? throw new InvalidOperationException("No active tab");
        if (!await EnsureConnectedAsync(t) || t.Session == null) throw new InvalidOperationException("Not connected");
        try
        {
            return await fn(t.Session);
        }
        catch (Exception ex) when (IsConnectionLoss(ex.Message))
        {
            if (!await EnsureConnectedAsync(t) || t.Session == null) throw;
            return await fn(t.Session);
        }
    }

    private static bool IsConnectionLoss(string msg) =>
        System.Text.RegularExpressions.Regex.IsMatch(msg,
            "not connected|session not found|disconnected|closed|socket|broken pipe|connection lost|timed out|timeout",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    // ================= navigation =================
    private async Task NavigateLocalAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) path = _home;
        string p = path.Trim();
        if (LocalFs.IsWin)
        {
            p = p.Replace('/', '\\');
            if (System.Text.RegularExpressions.Regex.IsMatch(p, @"^[a-zA-Z]:$")) p += "\\";
            if (p.Length > 3 && p.EndsWith('\\')) p = p.TrimEnd('\\');
        }
        try
        {
            var items = await LocalFs.ListDirAsync(p);
            LocalPane.SetPath(p);
            LocalPane.ShowHidden = _settings.ShowHidden;
            LocalPane.SetItems(items, false);
            LocalPane.SyncDriveSelection();
            UpdateStatus();
        }
        catch (Exception ex)
        {
            AppLog.Error($"Cannot open local \"{p}\": {ex.Message}");
        }
    }

    private async Task NavigateRemoteAsync(string path)
    {
        var t = _active;
        if (t == null) return;
        if (!t.Connected)
        {
            if (t.Cfg == null) { AppLog.Warn("Not connected. Use Quick Connect or Site Manager (F8)."); return; }
            await EnsureConnectedAsync(t);
            if (!t.Connected || t.Session == null) return;
        }
        string p = RemotePath.Normalize(path);
        try
        {
            var items = await RemoteCallAsync(s => s.ListAsync(p));
            RemotePane.SetPath(p);
            RemotePane.SetItems(items, false);
            t.Cwd = p;
            t.Items = items;
            RemotePane.SetTitle("Remote — " + t.Title + "  ·  " + (t.Proto ?? "").ToUpperInvariant());
            UpdateStatus();
        }
        catch (Exception ex)
        {
            AppLog.Error($"List \"{p}\": {ex.Message}");
        }
    }

    private async Task RefreshBothAsync()
    {
        await NavigateLocalAsync(LocalPane.CurrentPath);
        if (_active != null && _active.Connected) await NavigateRemoteAsync(RemotePane.CurrentPath);
    }

    private async Task DelayedRefreshAsync()
    {
        await Task.Delay(400);
        await RefreshBothAsync();
    }

    // ================= local actions =================
    private async Task RunLocalActionAsync(string act, string name, string[] names)
    {
        string join(string n) => LocalPane.PathJoin(n);
        try
        {
            switch (act)
            {
                case "open":
                    Process.Start(new ProcessStartInfo(join(name)) { UseShellExecute = true });
                    break;
                case "reveal":
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{join(name)}\"") { UseShellExecute = true });
                    break;
                case "mkdir":
                {
                    string? n = await Dialogs.PromptAsync(Root.XamlRoot, "New folder", "New folder");
                    if (string.IsNullOrWhiteSpace(n)) return;
                    await LocalFs.EnsureDirAsync(join(n));
                    await NavigateLocalAsync(LocalPane.CurrentPath);
                    break;
                }
                case "touch":
                {
                    string? n = await Dialogs.PromptAsync(Root.XamlRoot, "New file", "newfile.txt");
                    if (string.IsNullOrWhiteSpace(n)) return;
                    await LocalFs.TouchAsync(join(n));
                    await NavigateLocalAsync(LocalPane.CurrentPath);
                    break;
                }
                case "rename":
                {
                    string? to = await Dialogs.PromptAsync(Root.XamlRoot, "Rename to", name);
                    if (string.IsNullOrWhiteSpace(to) || to == name) return;
                    await LocalFs.RenameAsync(join(name), join(to));
                    await NavigateLocalAsync(LocalPane.CurrentPath);
                    break;
                }
                case "delete":
                {
                    if (names.Length == 0) return;
                    string list = string.Join("\n", names.Take(10)) + (names.Length > 10 ? $"\n… ({names.Length} total)" : "");
                    if (!await Dialogs.ConfirmAsync(Root.XamlRoot, "Delete", "Delete the selected item(s)?\n\n" + list)) return;
                    foreach (var n in names)
                    {
                        var it = LocalPane.Items.FirstOrDefault(i => i.Name == n);
                        await LocalFs.RemoveAsync(join(n), it?.IsDir == true);
                    }
                    await NavigateLocalAsync(LocalPane.CurrentPath);
                    break;
                }
                case "upload":
                {
                    var t = _active;
                    if (!await EnsureConnectedAsync(t)) { AppLog.Warn("Not connected. Connect to a server first."); return; }
                    await QueueTransferAsync(t!.Session!.Id, "up", LocalPane.SelectedItems(), RemotePane.CurrentPath, t);
                    break;
                }
                case "properties":
                {
                    var it = LocalPane.Items.FirstOrDefault(i => i.Name == name);
                    var st = LocalFs.StatPath(join(name));
                    string txt = $"Name: {name}\nType: {(it != null ? Fmt.Kind(it) : "?")}\nPath: {join(name)}";
                    if (st != null)
                        txt += $"\nSize: {Fmt.Size(st.Value.Size)} ({st.Value.Size} bytes)\nFolder: {(st.Value.IsDir ? "yes" : "no")}\nModified: {Fmt.Date(st.Value.Mtime)}";
                    await Dialogs.MessageAsync(Root.XamlRoot, "Properties", txt);
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Error($"{act} → local: {ex.Message}");
        }
    }

    // ================= remote actions =================
    private async Task RunRemoteActionAsync(string act, string name, string[] names)
    {
        try
        {
            if (act == "download")
            {
                var t = _active;
                if (!t!.Connected) { AppLog.Warn("Not connected."); return; }
                await QueueTransferAsync(t.Session!.Id, "dn", RemotePane.SelectedItems(), LocalPane.CurrentPath, t);
                return;
            }
            if (act == "open")
            {
                var it = RemotePane.Items.FirstOrDefault(i => i.Name == name);
                if (it != null && it.IsDir) return;
                await ViewRemoteAsync(name, it);
                return;
            }
            if (act == "properties")
            {
                var st = await RemoteCallAsync(s => s.StatAsync(RemotePath.Join(RemotePane.CurrentPath, name)));
                var it = RemotePane.Items.FirstOrDefault(i => i.Name == name);
                string txt = $"Name: {name}\nType: {(it != null ? Fmt.Kind(it) : "?")}\nPath: {RemotePath.Join(RemotePane.CurrentPath, name)}";
                if (st != null)
                    txt += $"\nSize: {Fmt.Size(st.Value.Size)} ({st.Value.Size} bytes)\nFolder: {(st.Value.IsDir ? "yes" : "no")}\nModified: {Fmt.Date(st.Value.Mtime)}";
                await Dialogs.MessageAsync(Root.XamlRoot, "Properties", txt);
                return;
            }

            if (!await EnsureConnectedAsync(_active)) { AppLog.Warn("Not connected."); return; }

            switch (act)
            {
                case "mkdir":
                {
                    string? n = await Dialogs.PromptAsync(Root.XamlRoot, "New remote folder", "New folder");
                    if (string.IsNullOrWhiteSpace(n)) return;
                    await RemoteCallAsync(async s => { await s.MkdirpAsync(RemotePath.Join(RemotePane.CurrentPath, n)); return true; });
                    await NavigateRemoteAsync(RemotePane.CurrentPath);
                    break;
                }
                case "touch":
                {
                    string? n = await Dialogs.PromptAsync(Root.XamlRoot, "New remote file", "newfile.txt");
                    if (string.IsNullOrWhiteSpace(n)) return;
                    await RemoteCallAsync(async s => { await s.CreateEmptyAsync(RemotePath.Join(RemotePane.CurrentPath, n)); return true; });
                    await NavigateRemoteAsync(RemotePane.CurrentPath);
                    break;
                }
                case "rename":
                {
                    string? to = await Dialogs.PromptAsync(Root.XamlRoot, "Rename to", name);
                    if (string.IsNullOrWhiteSpace(to) || to == name) return;
                    await RemoteCallAsync(async s =>
                    {
                        await s.RenameAsync(RemotePath.Join(RemotePane.CurrentPath, name), RemotePath.Join(RemotePane.CurrentPath, to));
                        return true;
                    });
                    await NavigateRemoteAsync(RemotePane.CurrentPath);
                    break;
                }
                case "delete":
                {
                    if (names.Length == 0) return;
                    string list = string.Join("\n", names.Take(10)) + (names.Length > 10 ? $"\n… ({names.Length} total)" : "");
                    if (!await Dialogs.ConfirmAsync(Root.XamlRoot, "Delete remote", "Delete the selected remote item(s)?\n\n" + list)) return;
                    foreach (var n in names)
                    {
                        var it = RemotePane.Items.FirstOrDefault(i => i.Name == n);
                        string p = RemotePath.Join(RemotePane.CurrentPath, n);
                        bool isDir = it?.IsDir == true;
                        await RemoteCallAsync(async s => { await s.RemoveAsync(p, isDir); return true; });
                    }
                    await NavigateRemoteAsync(RemotePane.CurrentPath);
                    break;
                }
                case "chmod":
                {
                    var t = _active;
                    if (t == null || t.Proto != "sftp") { AppLog.Warn("Changing permissions is available on SFTP sessions."); return; }
                    string? m = await Dialogs.PromptAsync(Root.XamlRoot, "Permissions (octal, e.g. 644)", "644");
                    if (string.IsNullOrWhiteSpace(m)) return;
                    string p = RemotePath.Join(RemotePane.CurrentPath, name);
                    await RemoteCallAsync(async s => { await s.ChmodAsync(p, m); return true; });
                    await NavigateRemoteAsync(RemotePane.CurrentPath);
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Error($"{act} → remote: {ex.Message}");
        }
    }

    private async Task ViewRemoteAsync(string name, FileItem? item)
    {
        var t = _active;
        if (t?.Session == null) return;
        string dest = LocalFs.Join(_downloads, "trixview_" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "_" + name);
        AppLog.Info("View: downloading " + name + " …");
        _queue.Add(new[]
        {
            new QueueSpec
            {
                Sid = t.Session.Id, Meta = MetaOf(t), Dir = "dn",
                Src = RemotePath.Join(RemotePane.CurrentPath, name), Dst = dest,
                Size = item?.Size ?? 0, Mtime = item?.Mtime ?? 0
            }
        });
        SwitchDock("queue");
        _ = Task.Run(async () =>
        {
            long want = item?.Size ?? 0;
            for (int i = 0; i < 600; i++)
            {
                await Task.Delay(500);
                var sz = LocalFs.StatSize(dest);
                if (sz != null && sz == want)
                {
                    try { Process.Start(new ProcessStartInfo(dest) { UseShellExecute = true }); } catch { }
                    break;
                }
            }
        });
    }

    // ================= queue =================
    private async Task QueueTransferAsync(string sid, string dir, List<FileItem> entries, string targetDir, TabState t)
    {
        if (entries.Count == 0) { AppLog.Warn("Nothing selected."); return; }
        var specs = new List<QueueSpec>();
        var meta = MetaOf(t);
        foreach (var e in entries)
        {
            string dst = dir == "up" ? RemotePath.Join(targetDir, e.Name) : LocalFs.Join(targetDir, e.Name);
            specs.Add(new QueueSpec
            {
                Sid = sid, Meta = meta, Dir = dir,
                Src = dir == "up" ? LocalFs.Join(LocalPane.CurrentPath, e.Name) : RemotePath.Join(RemotePane.CurrentPath, e.Name),
                Dst = dst,
                IsDir = e.IsDir, Size = e.Size, Mtime = e.Mtime
            });
        }
        _queue.Add(specs);
        AppLog.Info($"{specs.Count} transfer{(specs.Count > 1 ? "s" : "")} queued.");
        SwitchDock("queue");
    }

    private void OnJobUpdated(TransferJob j, bool progress)
    {
        if (j.State is "active" or "done" or "skipped") _hadRealTransfer = true;
        if (!_jobVms.TryGetValue(j.Id, out var vm))
        {
            vm = new JobVm(j);
            _jobVms[j.Id] = vm;
            _jobs.Add(vm);
        }
        vm.Apply(j, progress);
        UpdateQueueSummary();
    }

    private void OnQueueCleared()
    {
        _jobs.Clear();
        _jobVms.Clear();
        UpdateQueueSummary();
    }

    private void OnAllDone()
    {
        UpdateQueueSummary();
        AppLog.Info("All transfers finished.");
        if (_hadRealTransfer)
        {
            _hadRealTransfer = false;
            _ = DelayedRefreshAsync();
        }
    }

    private async Task HandleAskAsync(AskRequest req)
    {
        try
        {
            var ans = await Dialogs.AskConflictAsync(Root.XamlRoot, req);
            req.Tcs.TrySetResult(ans);
        }
        catch
        {
            req.Tcs.TrySetResult(new AskAnswer { Action = "cancel" });
        }
    }

    private void UpdateQueueSummary()
    {
        int active = 0, queued = 0;
        long speed = 0;
        foreach (var vm in _jobVms.Values)
        {
            if (vm.State == "active") { active++; speed += vm.SpeedBytes; }
            else if (vm.State is "queued" or "paused" or "starting") queued++;
        }
        QueueSummary.Text = $"{active} active, {queued} queued — {Fmt.Size(speed)}/s";
        bool busy = _jobVms.Values.Any(v => v.State is "active" or "queued" or "starting" or "canceling");
        StRight.Text = busy ? $"Queue: {active} active, {queued} waiting — {Fmt.Size(speed)}/s" : "Queue: idle";
        int total = _jobVms.Count;
        QueueBadge.Visibility = total > 0 ? Visibility.Visible : Visibility.Collapsed;
        QueueBadgeText.Text = total.ToString();
    }

    private void OnQueueRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        var fe = e.OriginalSource as FrameworkElement;
        JobVm? vm = null;
        while (fe != null && fe != QueueList)
        {
            if (fe.DataContext is JobVm j) { vm = j; break; }
            fe = fe.Parent as FrameworkElement;
        }
        if (vm == null) return;
        var menu = new MenuFlyout();
        void Add(string text, string glyph, Action act)
        {
            var mi = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
            mi.Click += (_, _) => act();
            menu.Items.Add(mi);
        }
        Add(vm.State == "paused" ? "Resume" : "Pause", vm.State == "paused" ? "\uE768" : "\uE769", () =>
        {
            if (vm.State == "paused") _queue.ResumeJob(vm.Id); else _queue.Pause(vm.Id);
        });
        Add("Cancel", "\uE711", () => _queue.Cancel(vm.Id));
        Add("Retry", "\uE72C", () => _queue.Retry(vm.Id));
        menu.Items.Add(new MenuFlyoutSeparator());
        Add("Clear finished", "\uE74D", () => _queue.ClearTerminal());
        menu.ShowAt(QueueList, new FlyoutShowOptions { Position = e.GetPosition(QueueList) });
        e.Handled = true;
    }

    // ================= dock =================
    private void SwitchDock(string which)
    {
        LogView.Visibility = which == "log" ? Visibility.Visible : Visibility.Collapsed;
        QueueView.Visibility = which == "queue" ? Visibility.Visible : Visibility.Collapsed;
        _dockCollapsed = false;
        DockBody.Visibility = Visibility.Visible;
        DockCollapseIcon.Glyph = "\uE70D";
        UpdateDockTabStyles(which);
    }

    private void UpdateDockTabStyles(string which)
    {
        void Style(Button b, bool on)
        {
            b.FontWeight = on ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
            b.Opacity = on ? 1.0 : 0.65;
        }
        Style(DockLogBtn, which == "log");
        Style(DockQueueBtn, which == "queue");
    }

    private void OnDockTabClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string which) SwitchDock(which);
    }

    private void OnDockCollapseClick(object sender, RoutedEventArgs e)
    {
        _dockCollapsed = !_dockCollapsed;
        DockBody.Visibility = _dockCollapsed ? Visibility.Collapsed : Visibility.Visible;
        DockCollapseIcon.Glyph = _dockCollapsed ? "\uE70E" : "\uE70D";
    }

    // ================= toolbar / dock / queue handlers =================
    private void OnQcProtoChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressQcProto || QcPort == null) return;
        string p = SelectedProto();
        QcPort.PlaceholderText = p == "sftp" ? "22" : p == "ftpes" ? "21/990" : "21";
    }

    private void OnQuickConnectKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            _ = QuickConnectAsync();
        }
    }

    private void OnConnectClick(object sender, RoutedEventArgs e) => _ = QuickConnectAsync();
    private void OnDisconnectClick(object sender, RoutedEventArgs e) => _ = DisconnectActiveAsync();

    private void OnSitesClick(object sender, RoutedEventArgs e) => _ = ShowSiteManagerAsync();

    private async Task ShowSiteManagerAsync()
    {
        try
        {
            var res = await Dialogs.SiteManagerAsync(Root.XamlRoot, _store);
            if (res?.Config != null)
            {
                var t = CreateTab(res.Title ?? res.Config.Host);
                await ConnectNowAsync(res.Config, t);
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("Site Manager: " + ex.Message);
        }
    }

    private async void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (await Dialogs.SettingsAsync(Root.XamlRoot, _store))
            {
                _settings = _store.GetSettings();
                _suppressQueueSettings = true;
                MaxParallelBox.Value = _settings.MaxParallel;
                SpeedBox.Value = _settings.SpeedLimit;
                _suppressQueueSettings = false;
                AppLog.Info("Settings saved.");
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("Settings: " + ex.Message);
        }
    }

    private void OnQueueSettingChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_suppressQueueSettings) return;
        if (double.IsNaN(args.NewValue)) return;
        if (sender == MaxParallelBox)
            _store.SetSettings(s => s.MaxParallel = (int)Math.Clamp(args.NewValue, 1, 6));
        else if (sender == SpeedBox)
            _store.SetSettings(s => s.SpeedLimit = (int)Math.Max(0, args.NewValue));
        _settings = _store.GetSettings();
    }

    private void OnPauseAllClick(object sender, RoutedEventArgs e) => _queue.PauseAll();
    private void OnResumeAllClick(object sender, RoutedEventArgs e) => _queue.ResumeAll();

    private void OnRetryFailedClick(object sender, RoutedEventArgs e)
    {
        int n = 0;
        foreach (var vm in _jobVms.Values.ToList())
        {
            if (vm.State is "error" or "canceled") { _queue.Retry(vm.Id); n++; }
        }
        AppLog.Info(n > 0 ? $"Requeued {n} failed transfer(s)." : "No failed transfers.");
    }

    private void OnClearDoneClick(object sender, RoutedEventArgs e) => _queue.ClearTerminal();

    private void OnClearAllClick(object sender, RoutedEventArgs e)
    {
        if (!_queue.Clear(true)) AppLog.Warn("Cannot clear: transfer in progress.");
    }

    private async void OnCmdSendClick(object sender, RoutedEventArgs e) => await SendCommandAsync();

    private async void OnCmdKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            await SendCommandAsync();
        }
    }

    private async Task SendCommandAsync()
    {
        string txt = CmdInput.Text.Trim();
        if (txt.Length == 0) return;
        CmdInput.Text = "";
        var t = _active;
        if (t == null || !t.Connected || t.Session == null) { AppLog.Warn("Not connected."); return; }
        try
        {
            string res = await RemoteCallAsync(s => s.ExecLineAsync(txt));
            AppLog.Info("\u2192 " + txt + " \u21D2 " + res);
        }
        catch (Exception ex)
        {
            AppLog.Error("command: " + ex.Message);
        }
    }

    // ================= drag & drop from OS / between panes =================
    private async Task HandleDropAsync(string side, string[] paths, FileItem? target, bool fromPane, string? srcSide)
    {
        try
        {
            if (side == "remote")
            {
                var t = _active;
                if (!await EnsureConnectedAsync(t)) { AppLog.Warn("Not connected."); return; }
                string dstDir = target != null ? RemotePath.Join(RemotePane.CurrentPath, target.Name) : RemotePane.CurrentPath;
                var specs = new List<QueueSpec>();
                var meta = MetaOf(t);
                foreach (var p in paths)
                {
                    var st = LocalFs.StatPath(p);
                    string nm = Path.GetFileName(p.TrimEnd('\\', '/'));
                    specs.Add(new QueueSpec
                    {
                        Sid = t!.Session!.Id, Meta = meta, Dir = "up", Src = p,
                        Dst = RemotePath.Join(dstDir, nm),
                        IsDir = st?.IsDir == true, Size = st?.Size ?? 0, Mtime = st?.Mtime ?? 0
                    });
                }
                if (specs.Count == 0) return;
                _queue.Add(specs);
                AppLog.Info($"{specs.Count} item(s) queued for upload.");
                SwitchDock("queue");
                return;
            }

            // local pane
            string localDst = target != null ? LocalPane.PathJoin(target.Name) : LocalPane.CurrentPath;
            if (fromPane && srcSide == "remote")
            {
                var t = _active;
                if (t == null || !t.Connected || t.Session == null) { AppLog.Warn("Not connected."); return; }
                var specs = new List<QueueSpec>();
                foreach (var p in paths)
                {
                    string nm = RemotePath.BaseName(p);
                    var it = RemotePane.Items.FirstOrDefault(i => i.Name == nm);
                    specs.Add(new QueueSpec
                    {
                        Sid = t.Session.Id, Meta = MetaOf(t), Dir = "dn", Src = p,
                        Dst = LocalFs.Join(localDst, nm),
                        IsDir = it?.IsDir == true, Size = it?.Size ?? 0, Mtime = it?.Mtime ?? 0
                    });
                }
                if (specs.Count == 0) return;
                _queue.Add(specs);
                SwitchDock("queue");
            }
            else
            {
                await LocalFs.CopyAsync(paths, localDst);
                await NavigateLocalAsync(localDst);
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("Drop: " + ex.Message);
        }
    }

    // ================= pane context menu =================
    private MenuFlyout BuildPaneMenu(string side, FileItem? clicked)
    {
        var pane = side == "local" ? LocalPane : RemotePane;
        var sel = pane.SelectedItems();
        var menu = new MenuFlyout();
        var t = _active;

        void Add(string text, string? glyph, Action act, bool enabled = true)
        {
            var mi = new MenuFlyoutItem { Text = text, IsEnabled = enabled };
            if (glyph != null) mi.Icon = new FontIcon { Glyph = glyph };
            mi.Click += (_, _) => act();
            menu.Items.Add(mi);
        }
        void Sep() => menu.Items.Add(new MenuFlyoutSeparator());

        bool onRow = sel.Count > 0;
        string first = sel.Count > 0 ? sel[0].Name : (clicked?.IsParent == true ? "" : clicked?.Name ?? "");

        if (side == "remote")
        {
            Add("Download", "\uE896", () => _ = RunRemoteActionAsync("download", "", Array.Empty<string>()), onRow);
            if (sel.Count == 1 && !sel[0].IsDir)
                Add("View file", "\uE7B3", () => _ = RunRemoteActionAsync("open", sel[0].Name, new[] { sel[0].Name }));
            if (sel.Count == 1 && t?.Proto == "sftp")
                Add("Change permissions (chmod)…", "\uE72E", () => _ = RunRemoteActionAsync("chmod", sel[0].Name, new[] { sel[0].Name }));
        }
        else
        {
            if (sel.Count == 1)
            {
                Add(sel[0].IsDir ? "Open folder" : "Open", "\uE8E5", () => _ = RunLocalActionAsync(sel[0].IsDir ? "open-dir" : "open", sel[0].Name, new[] { sel[0].Name }));
                Add("Show in Explorer", "\uE838", () => _ = RunLocalActionAsync("reveal", sel[0].Name, new[] { sel[0].Name }));
            }
            Add("Upload", "\uE898", () => _ = RunLocalActionAsync("upload", "", Array.Empty<string>()), onRow);
        }
        if (onRow && sel.Count == 1)
        {
            Sep();
            Add("Rename… (F2)", "\uE8AC", () => _ = (side == "local" ? RunLocalActionAsync("rename", first, new[] { first }) : RunRemoteActionAsync("rename", first, new[] { first })));
            Add("Delete (Del)", "\uE74D", () => _ = (side == "local" ? RunLocalActionAsync("delete", first, new[] { first }) : RunRemoteActionAsync("delete", first, new[] { first })));
            Add("Properties", "\uE946", () => _ = (side == "local" ? RunLocalActionAsync("properties", first, new[] { first }) : RunRemoteActionAsync("properties", first, new[] { first })));
        }
        Sep();
        Add("New folder…", "\uE8F4", () => _ = (side == "local" ? RunLocalActionAsync("mkdir", "", Array.Empty<string>()) : RunRemoteActionAsync("mkdir", "", Array.Empty<string>())));
        Add("New file…", "\uE7C3", () => _ = (side == "local" ? RunLocalActionAsync("touch", "", Array.Empty<string>()) : RunRemoteActionAsync("touch", "", Array.Empty<string>())));
        Sep();
        Add("Refresh (F5)", "\uE72C", () => _ = (side == "local" ? NavigateLocalAsync(pane.CurrentPath) : NavigateRemoteAsync(pane.CurrentPath)));
        Add("Select all (Ctrl+A)", null, () => pane.SelectAll());
        Add("Clear selection", null, () => pane.ClearSelection());
        if (first.Length > 0)
        {
            Sep();
            var dp = new DataPackage();
            dp.SetText(first);
            Add("Copy name", "\uE8C8", () => ClipBoardSet(first));
            Add("Copy path", "\uE71B", () => ClipBoardSet(pane.PathJoin(first)));
        }
        return menu;
    }

    private void ClipBoardSet(string text)
    {
        try
        {
            var dp = new DataPackage();
            dp.SetText(text);
            Clipboard.SetContent(dp);
        }
        catch { }
    }

    // ================= splitter =================
    private void OnSplitterPressed(object sender, PointerRoutedEventArgs e)
    {
        _splitDragging = true;
        Splitter.CapturePointer(e.Pointer);
    }

    private void OnSplitterMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_splitDragging) return;
        double x = e.GetCurrentPoint(PaneHost).Position.X;
        double w = Math.Max(1, PaneHost.ActualWidth);
        double ratio = Math.Clamp(x / w, 0.15, 0.85);
        PaneHost.ColumnDefinitions[0].Width = new GridLength(ratio, GridUnitType.Star);
        PaneHost.ColumnDefinitions[2].Width = new GridLength(1 - ratio, GridUnitType.Star);
    }

    private void OnSplitterReleased(object sender, PointerRoutedEventArgs e)
    {
        _splitDragging = false;
        Splitter.ReleasePointerCapture(e.Pointer);
    }

    // ================= global keys =================
    private void OnRootKeyDown(object sender, KeyRoutedEventArgs e)
    {
        bool ctrl = (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
        if (e.Key == VirtualKey.F8) { e.Handled = true; _ = ShowSiteManagerAsync(); }
        else if (e.Key == VirtualKey.F5 && Root.XamlRoot != null) { /* handled by panes; whole-window refresh */ }
        else if (ctrl && e.Key == VirtualKey.S) { e.Handled = true; _ = ShowSiteManagerAsync(); }
        else if (ctrl && e.Key == VirtualKey.T) { e.Handled = true; CreateTab(); }
        else if (ctrl && e.Key == VirtualKey.W) { e.Handled = true; if (_tabs.Count > 1 && _active != null) CloseTab(_active); }
        else if (ctrl && e.Key == VirtualKey.L) { e.Handled = true; OnDockCollapseClick(DockCollapseBtn, new RoutedEventArgs()); }
        else if (ctrl && e.Key == VirtualKey.B) { e.Handled = true; SwitchDock("queue"); }
        else if (ctrl && e.Key == VirtualKey.O) { e.Handled = true; SwitchDock("log"); }
    }

    // ================= updater =================
    private async void OnUpdatesClick(object sender, RoutedEventArgs e)
    {
        _manualUpdateChecked = true;
        await CheckForUpdatesAsync(true);
    }

    private string AppVersion => Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "2.0.0";

    private void ShowUpdateBar(string title, string text, string? actionText, bool progressVisible, double pct = 0, bool reveal = false, InfoBarSeverity severity = InfoBarSeverity.Informational)
    {
        UpdateBar.Severity = severity;
        UpdateBar.Title = title;
        UpdateBar.IsOpen = true;
        UpdateText.Text = text;
        UpdateProgress.Visibility = progressVisible ? Visibility.Visible : Visibility.Collapsed;
        UpdateProgress.Value = Math.Clamp(pct, 0, 100);
        UpdateActionBtn.Content = actionText ?? "";
        UpdateActionBtn.Visibility = string.IsNullOrEmpty(actionText) ? Visibility.Collapsed : Visibility.Visible;
        UpdateRevealBtn.Visibility = reveal ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task CheckForUpdatesAsync(bool manual)
    {
        if (_updateBusy) return;
        _updateBusy = true;
        _updateAction = "check";
        ShowUpdateBar("Checking for updates", "Looking for a newer release on GitHub…", null, false);
        try
        {
            var info = await _updater.CheckAsync(AppVersion);
            _updateInfo = info;
            if (!string.IsNullOrEmpty(info.Error))
            {
                _updateAction = "check";
                ShowUpdateBar("Update check failed", info.Error!, "Retry", false, 0, false, InfoBarSeverity.Error);
                return;
            }
            if (!info.Available)
            {
                if (manual)
                {
                    _updateAction = null;
                    ShowUpdateBar("You are up to date", $"Installed version: {info.Current}.", null, false, 0, false, InfoBarSeverity.Success);
                }
                else
                {
                    UpdateBar.IsOpen = false;
                }
                return;
            }
            _updateAction = "download";
            ShowUpdateBar($"TrixFTP update available — v{info.Version}",
                $"Installed version: {info.Current}.  New: {info.Version} ({info.Release}).  The Windows installer ({info.Asset}) will be downloaded.",
                "Download & install", false);
        }
        catch (Exception ex)
        {
            _updateAction = "check";
            ShowUpdateBar("Update failed", ex.Message, "Retry", false, 0, false, InfoBarSeverity.Error);
        }
        finally
        {
            _updateBusy = false;
        }
    }

    private async void OnUpdateActionClick(object sender, RoutedEventArgs e)
    {
        if (_updateAction == "check") { _manualUpdateChecked = true; await CheckForUpdatesAsync(true); }
        else if (_updateAction == "download") await DownloadUpdateAsync();
        else if (_updateAction == "install") await InstallUpdateAsync();
    }

    private async Task DownloadUpdateAsync()
    {
        if (_updateBusy || _updateInfo?.AssetUrl == null) return;
        _updateBusy = true;
        _updateAction = null;
        ShowUpdateBar($"Downloading update — v{_updateInfo.Version}", "Downloading the installer…", null, true, 0);
        try
        {
            string dir = Path.Combine(Path.GetTempPath(), "trixftp-update-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(dir);
            string safeName = System.Text.RegularExpressions.Regex.Replace(_updateInfo.Asset ?? "TrixFTP.Setup.exe", @"[^\w.()-]+", "_");
            string dest = Path.Combine(dir, safeName);
            await _updater.DownloadAsync(_updateInfo.AssetUrl, dest, pct =>
            {
                Ui(() =>
                {
                    UpdateProgress.Value = pct;
                    UpdateText.Text = $"Downloading the installer… {pct}%";
                });
            });
            _updateFile = dest;
            _updateAction = "install";
            ShowUpdateBar("Update ready", $"Download finished: {safeName}. Click Restart & install — the app quits and the setup runs.", "Restart & install", false, 0, true, InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            _updateAction = "download";
            ShowUpdateBar("Update failed", ex.Message, "Retry download", false, 0, false, InfoBarSeverity.Error);
        }
        finally
        {
            _updateBusy = false;
        }
    }

    private async Task InstallUpdateAsync()
    {
        if (_updateFile == null || !File.Exists(_updateFile)) return;
        try
        {
            Process.Start(new ProcessStartInfo(_updateFile, "/S") { UseShellExecute = true });
            ShowUpdateBar("Updating TrixFTP", "The update is starting — the app will close now.", null, false);
            await Task.Delay(600);
            Application.Current.Exit();
        }
        catch (Exception ex)
        {
            ShowUpdateBar("Update failed", ex.Message, null, false, 0, false, InfoBarSeverity.Error);
        }
    }

    private void OnUpdateRevealClick(object sender, RoutedEventArgs e)
    {
        if (_updateFile != null && File.Exists(_updateFile))
        {
            try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_updateFile}\"") { UseShellExecute = true }); } catch { }
        }
    }
}
