using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using TrixFTP.Models;
using TrixFTP.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Windows.UI.Core;

namespace TrixFTP.Controls;

public static class DragDropState
{
    public static string? Side;
    public static string[]? Paths;
}

public sealed partial class FilePaneControl : UserControl
{
    private readonly List<FileItem> _items = new();
    private readonly HashSet<string> _selectedNames = new();
    private readonly Dictionary<string, string> _quickDirs = new();
    private string _path = "";
    private string _sortCol = "name";
    private int _sortDir = 1;
    private string _filter = "";
    private bool _suppressSelection;
    private bool _suppressDrive;
    private string _typeAhead = "";
    private long _typeAheadAt;
    private string _typeAheadLast = "";
    private bool _typeAheadTimerRunning;

    public string Side { get; private set; } = "local";
    public string CurrentPath => _path;
    public IReadOnlyList<FileItem> Items => _items;
    public bool ShowHidden { get; set; }

    public event Action<string>? NavigateRequested;
    public event Action<string, string, string[]>? ActionRequested;
    public event Action? PaneSelectionChanged;
    public event Action<string[], FileItem?, bool, string?>? PathsDropped;
    public Func<FileItem?, MenuFlyout>? MenuBuilder;

    public FilePaneControl()
    {
        InitializeComponent();
    }

    public void Init(string side)
    {
        Side = side;
        TitleText.Text = side == "local" ? "Local files" : "Remote";
        TransferLabel.Text = side == "local" ? "Upload" : "Download";
        TransferIcon.Glyph = side == "local" ? "\uE898" : "\uE896";
        BtnTransfer.ToolTipServiceToolTip(side == "local" ? "Upload selected" : "Download selected");
        if (side == "remote")
        {
            DrivesBox.Visibility = Visibility.Collapsed;
            QuickDirsPanel.Visibility = Visibility.Collapsed;
            PathBox.PlaceholderText = "Not connected";
            ShowEmptyState("No connection", "Use Quick Connect above, press F8 for Site Manager or Ctrl+S. Then browse and transfer files.");
        }
        else
        {
            PathBox.PlaceholderText = "Path";
        }
        UpdateHeaders();
        UpdateFoot();
    }

    public void SetQuickDirs(string home, string downloads, string desktop, string documents)
    {
        _quickDirs["home"] = home;
        _quickDirs["downloads"] = downloads;
        _quickDirs["desktop"] = desktop;
        _quickDirs["documents"] = documents;
    }

    public void SetDrives(List<DriveInfoItem> drives)
    {
        _suppressDrive = true;
        DrivesBox.Items.Clear();
        foreach (var d in drives) DrivesBox.Items.Add(new ComboBoxItem { Content = d.Label, Tag = d.Path });
        _suppressDrive = false;
    }

    public void SyncDriveSelection()
    {
        if (Side != "local" || _path.Length < 2) return;
        string root = char.ToUpperInvariant(_path[0]) + ":\\";
        for (int i = 0; i < DrivesBox.Items.Count; i++)
        {
            if (DrivesBox.Items[i] is ComboBoxItem ci && ci.Tag is string tag && tag == root)
            {
                _suppressDrive = true;
                DrivesBox.SelectedIndex = i;
                _suppressDrive = false;
                break;
            }
        }
    }

    public void SetPath(string path)
    {
        _path = path ?? "";
        PathBox.Text = _path;
    }

    public void SetTitle(string title)
    {
        TitleText.Text = title;
    }

    public void SetItems(List<FileItem> items, bool keepSelection = true)
    {
        EmptyPanel.Visibility = Visibility.Collapsed;
        List.Visibility = Visibility.Visible;
        _items.Clear();
        if (items != null) _items.AddRange(items);
        if (!keepSelection) _selectedNames.Clear();
        else
        {
            var names = new HashSet<string>(_items.Select(i => i.Name));
            _selectedNames.RemoveWhere(n => !names.Contains(n));
        }
        Render();
    }

    public void ShowEmptyState(string title, string text)
    {
        _items.Clear();
        _selectedNames.Clear();
        List.ItemsSource = null;
        List.Visibility = Visibility.Collapsed;
        EmptyTitle.Text = title;
        EmptyText.Text = text;
        EmptyPanel.Visibility = Visibility.Visible;
        UpdateFoot();
    }

    public void FocusList() => List.Focus(FocusState.Programmatic);

    public List<FileItem> SelectedItems()
    {
        var list = new List<FileItem>();
        foreach (var o in List.SelectedItems) if (o is FileItem it) list.Add(it);
        return list;
    }

    public FileItem? SingleSelected() => SelectedItems().Count == 1 ? SelectedItems()[0] : null;

    public string PathJoin(string name)
    {
        if (string.IsNullOrEmpty(name)) return _path;
        return Side == "local" ? LocalFs.Join(_path, name) : RemotePath.Join(_path, name);
    }

    // ---------------- rendering ----------------
    private List<FileItem> VisibleItems()
    {
        IEnumerable<FileItem> arr = _items.Where(it =>
        {
            if (!ShowHidden && it.Name.StartsWith('.')) return false;
            if (_filter.Length > 0 && !it.Name.Contains(_filter, StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        });
        var list = arr.ToList();
        int mul = _sortDir;
        list.Sort((a, b) =>
        {
            if (a.IsDir != b.IsDir) return a.IsDir ? -1 : 1;
            int r = _sortCol switch
            {
                "size" => a.Size.CompareTo(b.Size),
                "mtime" => a.Mtime.CompareTo(b.Mtime),
                "kind" => string.Compare(Fmt.Kind(a), Fmt.Kind(b), StringComparison.OrdinalIgnoreCase),
                _ => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase)
            };
            if (r == 0) r = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            return r * mul;
        });
        return list;
    }

    public void Render()
    {
        var visible = VisibleItems();
        var rows = new List<FileItem>();
        if (Side == "remote" || _path.Length > 0)
        {
            rows.Add(new FileItem { Name = "..", IsParent = true });
        }
        rows.AddRange(visible);

        _suppressSelection = true;
        List.ItemsSource = rows;
        List.SelectedItems.Clear();
        foreach (var it in rows)
        {
            if (!it.IsParent && _selectedNames.Contains(it.Name)) List.SelectedItems.Add(it);
        }
        _suppressSelection = false;
        UpdateFoot();
        UpdateHeaders();
    }

    private void UpdateHeaders()
    {
        string Arrow(string col) => _sortCol == col ? (_sortDir > 0 ? "  \u25B2" : "  \u25BC") : "";
        ColName.Content = "Name" + Arrow("name");
        ColSize.Content = "Size" + Arrow("size");
        ColMtime.Content = "Changed" + Arrow("mtime");
        ColKind.Content = "Type" + Arrow("kind");
    }

    private void UpdateFoot()
    {
        var visible = VisibleItems();
        long allBytes = visible.Where(i => !i.IsDir).Sum(i => i.Size);
        int dirs = visible.Count(i => i.IsDir);
        int files = visible.Count - dirs;
        long selBytes = 0;
        foreach (var it in _items)
        {
            if (_selectedNames.Contains(it.Name) && !it.IsDir) selBytes += it.Size;
        }
        string txt = $"{visible.Count} items ({dirs} folders, {files} files) | {Fmt.Size(allBytes)}";
        if (_selectedNames.Count > 0) txt += $" | {_selectedNames.Count} selected ({Fmt.Size(selBytes)})";
        FootText.Text = txt;
    }

    private void RefreshSelectionFromList()
    {
        _selectedNames.Clear();
        foreach (var o in List.SelectedItems) if (o is FileItem it && !it.IsParent) _selectedNames.Add(it.Name);
        UpdateFoot();
    }

    public void SelectAll()
    {
        if (List.ItemsSource is not List<FileItem> rows) return;
        _suppressSelection = true;
        List.SelectedItems.Clear();
        foreach (var it in rows)
        {
            if (it.IsParent) continue;
            List.SelectedItems.Add(it);
            _selectedNames.Add(it.Name);
        }
        _suppressSelection = false;
        UpdateFoot();
        PaneSelectionChanged?.Invoke();
    }

    public void InvertSelection()
    {
        if (List.ItemsSource is not List<FileItem> rows) return;
        _suppressSelection = true;
        List.SelectedItems.Clear();
        _selectedNames.Clear();
        foreach (var it in rows)
        {
            if (it.IsParent) continue;
            // everything visible becomes selected (inverse of a cleared selection)
            List.SelectedItems.Add(it);
            _selectedNames.Add(it.Name);
        }
        _suppressSelection = false;
        UpdateFoot();
        PaneSelectionChanged?.Invoke();
    }

    public void ClearSelection()
    {
        _suppressSelection = true;
        List.SelectedItems.Clear();
        _suppressSelection = false;
        _selectedNames.Clear();
        UpdateFoot();
        PaneSelectionChanged?.Invoke();
    }

    // ---------------- event handlers ----------------
    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelection) return;
        RefreshSelectionFromList();
        PaneSelectionChanged?.Invoke();
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e) => NavigateRequested?.Invoke(_path);
    private void OnMkdirClick(object sender, RoutedEventArgs e) => ActionRequested?.Invoke("mkdir", "", Array.Empty<string>());
    private void OnNewFileClick(object sender, RoutedEventArgs e) => ActionRequested?.Invoke("touch", "", Array.Empty<string>());
    private void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        var names = SelectedItems().Select(i => i.Name).ToArray();
        if (names.Length > 0) ActionRequested?.Invoke("delete", names[0], names);
    }
    private void OnTransferClick(object sender, RoutedEventArgs e) => ActionRequested?.Invoke(Side == "local" ? "upload" : "download", "", Array.Empty<string>());

    private void OnHiddenClick(object sender, RoutedEventArgs e)
    {
        ShowHidden = !ShowHidden;
        Render();
    }

    private void OnQuickDirClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string key && _quickDirs.TryGetValue(key, out var dir) && !string.IsNullOrEmpty(dir))
            NavigateRequested?.Invoke(dir);
    }

    private void OnDriveChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressDrive) return;
        if (DrivesBox.SelectedItem is ComboBoxItem ci && ci.Tag is string p) NavigateRequested?.Invoke(p);
    }

    private void OnPathKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            NavigateRequested?.Invoke(PathBox.Text);
        }
    }

    private void OnFilterChanged(object sender, TextChangedEventArgs e)
    {
        _filter = (FilterBox.Text ?? "").Trim();
        Render();
    }

    private void OnSortClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string col)
        {
            if (_sortCol == col) _sortDir *= -1;
            else { _sortCol = col; _sortDir = 1; }
            Render();
        }
    }

    private FileItem? ItemFrom(object? originalSource)
    {
        var fe = originalSource as FrameworkElement;
        while (fe != null && fe != this)
        {
            if (fe.DataContext is FileItem it) return it;
            fe = fe.Parent as FrameworkElement;
        }
        return null;
    }

    private void OnListDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        var it = ItemFrom(e.OriginalSource);
        if (it == null) return;
        OpenItem(it);
    }

    private void OpenItem(FileItem it)
    {
        if (it.IsParent)
        {
            NavigateParent();
        }
        else if (it.IsDir)
        {
            NavigateRequested?.Invoke(PathJoin(it.Name));
        }
        else
        {
            ActionRequested?.Invoke("open", it.Name, new[] { it.Name });
        }
    }

    private void NavigateParent()
    {
        string parent = Side == "local" ? LocalFs.Parent(_path) : RemotePath.Parent(_path);
        if (!string.IsNullOrEmpty(parent) && parent != _path) NavigateRequested?.Invoke(parent);
    }

    private static bool IsDown(VirtualKey key) => (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;

    private void OnListKeyDown(object sender, KeyRoutedEventArgs e)
    {
        bool ctrl = IsDown(VirtualKey.Control);
        if (e.Key == VirtualKey.F5) { e.Handled = true; NavigateRequested?.Invoke(_path); return; }
        if (e.Key == VirtualKey.F2)
        {
            var one = SingleSelected();
            if (one != null) { ActionRequested?.Invoke("rename", one.Name, new[] { one.Name }); e.Handled = true; }
            return;
        }
        if (e.Key == VirtualKey.Delete)
        {
            var names = SelectedItems().Select(i => i.Name).ToArray();
            if (names.Length > 0) { ActionRequested?.Invoke("delete", names[0], names); e.Handled = true; }
            return;
        }
        if (e.Key == VirtualKey.Back) { e.Handled = true; NavigateParent(); return; }
        if (e.Key == VirtualKey.Enter)
        {
            var one = SingleSelected();
            if (one != null) { OpenItem(one); e.Handled = true; }
            return;
        }
        if (ctrl && e.Key == VirtualKey.A) { e.Handled = true; SelectAll(); return; }

        // Type-ahead: jump to the item whose name starts with the typed prefix
        if (!ctrl && !IsDown(VirtualKey.Menu) && e.Key >= VirtualKey.A && e.Key <= VirtualKey.Z)
        {
            char ch = (char)('a' + (e.Key - VirtualKey.A));
            TypeAhead(ch.ToString());
            e.Handled = true;
        }
    }

    private void TypeAhead(string ch)
    {
        long now = Environment.TickCount64;
        if (_typeAheadLast == ch && now - _typeAheadAt < 800) _typeAhead = ch;
        else _typeAhead += ch;
        _typeAheadLast = ch;
        _typeAheadAt = now;
        if (!_typeAheadTimerRunning)
        {
            _typeAheadTimerRunning = true;
            _ = ResetTypeAheadAsync();
        }
        if (List.ItemsSource is not List<FileItem> rows) return;
        var candidates = rows.Where(r => !r.IsParent).ToList();
        if (candidates.Count == 0) return;
        string cur = _selectedNames.LastOrDefault() ?? "";
        int curIdx = candidates.FindIndex(i => i.Name == cur);
        int start = curIdx < 0 ? 0 : curIdx + 1;
        for (int off = 0; off < candidates.Count; off++)
        {
            var it = candidates[(start + off) % candidates.Count];
            if (it.Name.StartsWith(_typeAhead, StringComparison.OrdinalIgnoreCase))
            {
                _selectedNames.Clear();
                _selectedNames.Add(it.Name);
                _suppressSelection = true;
                List.SelectedItems.Clear();
                List.SelectedItems.Add(it);
                _suppressSelection = false;
                List.ScrollIntoView(it);
                UpdateFoot();
                PaneSelectionChanged?.Invoke();
                break;
            }
        }
    }

    private async Task ResetTypeAheadAsync()
    {
        await Task.Delay(850);
        _typeAhead = "";
        _typeAheadLast = "";
        _typeAheadTimerRunning = false;
    }

    private void OnListRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        var it = ItemFrom(e.OriginalSource);
        if (it != null && !it.IsParent && !_selectedNames.Contains(it.Name))
        {
            _suppressSelection = true;
            List.SelectedItems.Clear();
            List.SelectedItems.Add(it);
            _suppressSelection = false;
            RefreshSelectionFromList();
            PaneSelectionChanged?.Invoke();
        }
        if (MenuBuilder == null) return;
        var flyout = MenuBuilder(it);
        if (flyout == null) return;
        e.Handled = true;
        var pos = e.GetPosition(List);
        flyout.ShowAt(List, new FlyoutShowOptions { Position = pos });
    }

    private void OnDragStarting(UIElement sender, DragStartingEventArgs args)
    {
        var sel = SelectedItems();
        if (sel.Count == 0)
        {
            args.Cancel = true;
            return;
        }
        DragDropState.Side = Side;
        DragDropState.Paths = sel.Select(i => PathJoin(i.Name)).ToArray();
        args.AllowedOperations = DataPackageOperation.Copy;
        args.Data.SetText(string.Join("\n", DragDropState.Paths));
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.IsCaptionVisible = true;
        e.DragUIOverride.Caption = Side == "local" ? "Copy here / download" : "Upload here";
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        FileItem? target = ItemFrom(e.OriginalSource);
        if (target != null && !target.IsDir) target = null;
        try
        {
            if (e.DataView.Contains(StandardDataFormats.StorageItems))
            {
                var items = await e.DataView.GetStorageItemsAsync();
                var paths = items.Select(i => i.Path).Where(p => !string.IsNullOrEmpty(p)).ToArray();
                if (paths.Length > 0)
                {
                    PathsDropped?.Invoke(paths, target, false, null);
                    return;
                }
            }
        }
        catch { }
        if (DragDropState.Paths != null && DragDropState.Side != null && DragDropState.Side != Side)
        {
            PathsDropped?.Invoke(DragDropState.Paths, target, true, DragDropState.Side);
        }
    }
}

internal static class ButtonExtensions
{
    public static void ToolTipServiceToolTip(this Button b, string tip)
    {
        ToolTipService.SetToolTip(b, tip);
    }
}
