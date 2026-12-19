using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TrixFTP.Models;
using TrixFTP.Services;
using Windows.System;

namespace TrixFTP;

/// <summary>Programmatic Fluent dialogs (prompt, confirm, conflict, site manager, settings).</summary>
public static class Dialogs
{
    private static Style? AccentStyle => Application.Current.Resources.TryGetValue("AccentButtonStyle", out var s) ? s as Style : null;

    private static ContentDialog NewDialog(XamlRoot root, string title)
    {
        return new ContentDialog
        {
            XamlRoot = root,
            Title = title,
            Style = Application.Current.Resources.TryGetValue("DefaultContentDialogStyle", out var st) ? st as Style : null
        };
    }

    // ---------------- prompt ----------------
    public static async Task<string?> PromptAsync(XamlRoot root, string title, string defaultValue, string primary = "OK", string placeholder = "")
    {
        var box = new TextBox { Text = defaultValue, PlaceholderText = placeholder, SelectionStart = 0, SelectionLength = defaultValue.Length };
        var dlg = NewDialog(root, title);
        dlg.Content = box;
        dlg.PrimaryButtonText = primary;
        dlg.CloseButtonText = "Cancel";
        dlg.DefaultButton = ContentDialogButton.Primary;
        box.Loaded += (_, _) => { box.Focus(FocusState.Programmatic); box.SelectAll(); };
        box.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                dlg.Hide();
            }
        };
        var res = await dlg.ShowAsync();
        return res == ContentDialogResult.Primary ? box.Text.Trim() : null;
    }

    // ---------------- confirm ----------------
    public static async Task<bool> ConfirmAsync(XamlRoot root, string title, string text, string primary = "Delete")
    {
        var dlg = NewDialog(root, title);
        dlg.Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        dlg.PrimaryButtonText = primary;
        dlg.CloseButtonText = "Cancel";
        dlg.DefaultButton = ContentDialogButton.Close;
        return await dlg.ShowAsync() == ContentDialogResult.Primary;
    }

    // ---------------- message ----------------
    public static async Task MessageAsync(XamlRoot root, string title, string text)
    {
        var dlg = NewDialog(root, title);
        dlg.Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        dlg.CloseButtonText = "Close";
        await dlg.ShowAsync();
    }

    // ---------------- conflict (file exists) ----------------
    public static async Task<AskAnswer> AskConflictAsync(XamlRoot root, AskRequest req)
    {
        var answer = new AskAnswer { Action = "cancel" };
        var dlg = NewDialog(root, "File already exists");
        dlg.Resources["ContentDialogMaxWidth"] = 560d;

        string info =
            $"The file already exists on the destination.\n\n" +
            $"File:  {req.FileName}\n" +
            $"Existing:  {Fmt.Size(req.CurSize)}  (modified {Fmt.Date(req.CurMtime)})\n" +
            $"New:  {Fmt.Size(req.NewSize)}  (modified {Fmt.Date(req.NewMtime)})";

        var panel = new StackPanel { Spacing = 12, MinWidth = 460 };
        panel.Children.Add(new TextBlock { Text = info, TextWrapping = TextWrapping.Wrap, FontSize = 13 });

        int dot = req.FileName.LastIndexOf('.');
        string renameDefault = dot > 0 ? req.FileName[..dot] + "-1" + req.FileName[dot..] : req.FileName + "-1";
        var renameBox = new TextBox { Header = "New name (for Rename)", Text = renameDefault, PlaceholderText = "new name" };
        panel.Children.Add(renameBox);

        var applyAll = new CheckBox { Content = "Apply to all remaining files in this session" };
        panel.Children.Add(applyAll);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        Button MakeBtn(string text, string action, bool accent = false)
        {
            var b = new Button { Content = text };
            if (accent && AccentStyle != null) b.Style = AccentStyle;
            b.Click += (_, _) =>
            {
                answer.Action = action;
                answer.ApplyAll = applyAll.IsChecked == true;
                if (action == "rename") answer.NewDst = renameBox.Text.Trim();
                dlg.Hide();
            };
            return b;
        }
        buttons.Children.Add(MakeBtn("Overwrite", "overwrite", req.DefaultAction == "overwrite"));
        buttons.Children.Add(MakeBtn("Resume", "resume", req.DefaultAction == "resume"));
        buttons.Children.Add(MakeBtn("Rename", "rename"));
        buttons.Children.Add(MakeBtn("Skip", "skip", req.DefaultAction == "skip"));
        buttons.Children.Add(MakeBtn("Cancel", "cancel"));
        panel.Children.Add(buttons);
        dlg.Content = panel;
        await dlg.ShowAsync();
        return answer;
    }

    // ---------------- settings ----------------
    public static async Task<bool> SettingsAsync(XamlRoot root, Store store)
    {
        var s = store.GetSettings();
        var dlg = NewDialog(root, "Settings");
        dlg.PrimaryButtonText = "Save";
        dlg.CloseButtonText = "Cancel";
        dlg.DefaultButton = ContentDialogButton.Primary;
        dlg.Resources["ContentDialogMaxWidth"] = 560d;

        var panel = new StackPanel { Spacing = 10, MinWidth = 460 };
        var resume = new ToggleSwitch { Header = "Resume interrupted transfers", IsOn = s.Resume, OnContent = "On", OffContent = "Off" };
        var preserve = new ToggleSwitch { Header = "Preserve modification times", IsOn = s.PreserveTimes, OnContent = "On", OffContent = "Off" };
        var overwrite = new ComboBox { Header = "If target already exists", HorizontalAlignment = HorizontalAlignment.Stretch };
        overwrite.Items.Add(new ComboBoxItem { Content = "Ask every time", Tag = "ask" });
        overwrite.Items.Add(new ComboBoxItem { Content = "Overwrite", Tag = "overwrite" });
        overwrite.Items.Add(new ComboBoxItem { Content = "Skip", Tag = "skip" });
        overwrite.Items.Add(new ComboBoxItem { Content = "Attempt resume", Tag = "resume" });
        int idx = overwrite.Items.Cast<ComboBoxItem>().ToList().FindIndex(i => (string)i.Tag == s.AskOverwrite);
        overwrite.SelectedIndex = idx < 0 ? 0 : idx;
        var keepAlive = new ToggleSwitch { Header = "Keep-alive ping while idle", IsOn = s.KeepAlive, OnContent = "On", OffContent = "Off" };
        var verify = new ToggleSwitch { Header = "FTPS certificate verification (strict)", IsOn = s.VerifyTls, OnContent = "Strict", OffContent = "Accept any" };

        panel.Children.Add(new TextBlock { Text = "Transfers", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 0) });
        panel.Children.Add(resume);
        panel.Children.Add(preserve);
        panel.Children.Add(overwrite);
        panel.Children.Add(new TextBlock { Text = "Connection & security", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 0) });
        panel.Children.Add(keepAlive);
        panel.Children.Add(verify);
        dlg.Content = new ScrollViewer { Content = panel, MaxHeight = 520 };

        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return false;
        string ow = (overwrite.SelectedItem as ComboBoxItem)?.Tag as string ?? "ask";
        store.SetSettings(x =>
        {
            x.Resume = resume.IsOn;
            x.PreserveTimes = preserve.IsOn;
            x.AskOverwrite = ow;
            x.KeepAlive = keepAlive.IsOn;
            x.VerifyTls = verify.IsOn;
        });
        return true;
    }

    // ---------------- site manager ----------------
    public sealed class SiteManagerResult
    {
        public ConnectConfig? Config { get; set; }
        public string? Title { get; set; }
    }

    public static async Task<SiteManagerResult?> SiteManagerAsync(XamlRoot root, Store store)
    {
        var result = new SiteManagerResult();
        var dlg = NewDialog(root, "Site Manager");
        dlg.PrimaryButtonText = "Save";
        dlg.SecondaryButtonText = "Connect";
        dlg.CloseButtonText = "Close";
        dlg.Resources["ContentDialogMaxWidth"] = 900d;

        var sites = store.SitesForUi();
        string? selectedId = null;
        bool suppressList = false;

        // ---- left list ----
        var list = new ListView { SelectionMode = ListViewSelectionMode.Single, Width = 240, Height = 400 };
        var newBtn = new Button { Content = "New", HorizontalAlignment = HorizontalAlignment.Stretch };
        var delBtn = new Button { Content = "Delete", HorizontalAlignment = HorizontalAlignment.Stretch };
        var leftBtns = new Grid { ColumnSpacing = 6 };
        leftBtns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        leftBtns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(delBtn, 1);
        leftBtns.Children.Add(newBtn);
        leftBtns.Children.Add(delBtn);
        var left = new StackPanel { Spacing = 8, Width = 240 };
        left.Children.Add(new TextBlock { Text = "Saved sites", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        left.Children.Add(list);
        left.Children.Add(leftBtns);

        // ---- right form ----
        var nameBox = new TextBox { Header = "Name" };
        var protoBox = new ComboBox { Header = "Protocol", HorizontalAlignment = HorizontalAlignment.Stretch };
        protoBox.Items.Add(new ComboBoxItem { Content = "FTP", Tag = "ftp" });
        protoBox.Items.Add(new ComboBoxItem { Content = "FTPS (explicit TLS)", Tag = "ftpes" });
        protoBox.Items.Add(new ComboBoxItem { Content = "SFTP", Tag = "sftp" });
        var hostBox = new TextBox { Header = "Host", PlaceholderText = "ftp.example.com" };
        var portBox = new TextBox { Header = "Port", PlaceholderText = "auto", InputScope = new Microsoft.UI.Xaml.Input.InputScope { Names = { new Microsoft.UI.Xaml.Input.InputScopeName(Microsoft.UI.Xaml.Input.InputScopeNameValue.Number) } } };
        var userBox = new TextBox { Header = "User" };
        var pwdBox = new PasswordBox { Header = "Password", PasswordRevealMode = PasswordRevealMode.Peek };
        var keyBox = new TextBox { Header = "SFTP key file", PlaceholderText = "C:\\Users\\me\\.ssh\\id_rsa" };
        var dirBox = new TextBox { Header = "Remote directory", PlaceholderText = "/" };
        var verifyBox = new CheckBox { Content = "Verify TLS certificate (strict)" };
        var statusText = new TextBlock { FontSize = 12, Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 220, 80, 80)), TextWrapping = TextWrapping.Wrap };

        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(hostBox, 0); Grid.SetColumn(portBox, 1);
        grid.Children.Add(hostBox); grid.Children.Add(portBox);

        var right = new StackPanel { Spacing = 8, Width = 440 };
        right.Children.Add(nameBox);
        right.Children.Add(protoBox);
        right.Children.Add(grid);
        right.Children.Add(userBox);
        right.Children.Add(pwdBox);
        right.Children.Add(keyBox);
        right.Children.Add(dirBox);
        right.Children.Add(verifyBox);
        right.Children.Add(statusText);

        var layout = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
        layout.Children.Add(left);
        layout.Children.Add(new ScrollViewer { Content = right, MaxHeight = 430 });
        dlg.Content = layout;

        void SetProto(string proto)
        {
            for (int i = 0; i < protoBox.Items.Count; i++)
                if (protoBox.Items[i] is ComboBoxItem ci && (string)ci.Tag == proto) { protoBox.SelectedIndex = i; break; }
        }
        string GetProto() => (protoBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "ftp";

        void FillForm(Site? s)
        {
            nameBox.Text = s?.Name ?? "";
            SetProto(s?.Proto ?? "ftp");
            hostBox.Text = s?.Host ?? "";
            portBox.Text = s?.Port?.ToString() ?? "";
            userBox.Text = s?.User ?? "";
            pwdBox.Password = "";
            pwdBox.PlaceholderText = s != null && s.HasPwd ? "******** (saved)" : "";
            keyBox.Text = s?.KeyPath ?? "";
            dirBox.Text = s?.Dir ?? "";
            verifyBox.IsChecked = s?.VerifyTls ?? false;
            statusText.Text = "";
        }

        void RenderList()
        {
            suppressList = true;
            list.Items.Clear();
            foreach (var s in sites)
            {
                var sp = new StackPanel { Padding = new Thickness(2, 4, 2, 4) };
                sp.Children.Add(new TextBlock { Text = string.IsNullOrEmpty(s.Name) ? s.Host : s.Name, FontSize = 13 });
                sp.Children.Add(new TextBlock { Text = $"{s.ProtoBadge}  {s.Subtitle}", FontSize = 11, Opacity = 0.7 });
                var item = new ListViewItem { Content = sp, Tag = s.Id };
                list.Items.Add(item);
                if (s.Id == selectedId) list.SelectedItem = item;
            }
            suppressList = false;
        }

        Site ReadForm()
        {
            int.TryParse(portBox.Text.Trim(), out int port);
            return new Site
            {
                Id = selectedId ?? "",
                Name = nameBox.Text.Trim(),
                Proto = GetProto(),
                Host = hostBox.Text.Trim(),
                Port = port > 0 ? port : null,
                User = userBox.Text.Trim(),
                Pwd = pwdBox.Password,
                KeyPath = string.IsNullOrWhiteSpace(keyBox.Text) ? null : keyBox.Text.Trim(),
                Dir = string.IsNullOrWhiteSpace(dirBox.Text) ? null : dirBox.Text.Trim(),
                VerifyTls = verifyBox.IsChecked == true
            };
        }

        list.SelectionChanged += (_, _) =>
        {
            if (suppressList) return;
            if (list.SelectedItem is ListViewItem li && li.Tag is string id)
            {
                selectedId = id;
                var s = sites.FirstOrDefault(x => x.Id == id);
                if (s != null) FillForm(store.SiteForConnect(id) ?? s);
            }
        };
        newBtn.Click += (_, _) =>
        {
            selectedId = null;
            suppressList = true;
            list.SelectedItem = null;
            suppressList = false;
            FillForm(new Site { Proto = "ftp" });
            nameBox.Focus(FocusState.Programmatic);
        };
        delBtn.Click += (_, _) =>
        {
            if (selectedId == null) return;
            store.DeleteSite(selectedId);
            sites = store.SitesForUi();
            selectedId = null;
            FillForm(new Site { Proto = "ftp" });
            RenderList();
        };

        // Save
        dlg.PrimaryButtonClick += async (_, args) =>
        {
            args.Cancel = true; // keep dialog open
            var site = ReadForm();
            if (string.IsNullOrEmpty(site.Host))
            {
                statusText.Text = "Host is required.";
                return;
            }
            if (site.Pwd == "********") site.Pwd = "";
            store.UpsertSite(site);
            sites = store.SitesForUi();
            selectedId = site.Id;
            RenderList();
            statusText.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 80, 180, 110));
            statusText.Text = $"Site \"{site.Name}\" saved.  ({sites.Count} sites)";
            await Task.CompletedTask;
        };

        // Connect
        dlg.SecondaryButtonClick += (_, args) =>
        {
            var site = ReadForm();
            if (string.IsNullOrEmpty(site.Host))
            {
                args.Cancel = true;
                statusText.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 220, 80, 80));
                statusText.Text = "Host is required to connect.";
                return;
            }
            string pwd = site.Pwd;
            if (selectedId != null && string.IsNullOrEmpty(pwd))
            {
                var stored = store.SiteForConnect(selectedId);
                if (stored != null) pwd = stored.Pwd ?? "";
                if (string.IsNullOrEmpty(site.KeyPath) && stored?.KeyPath != null) site.KeyPath = stored.KeyPath;
                if (site.Port == null && stored?.Port != null) site.Port = stored.Port;
                if (string.IsNullOrEmpty(site.Name) && stored != null) site.Name = stored.Name;
            }
            result.Config = new ConnectConfig
            {
                Proto = site.Proto,
                Host = site.Host,
                Port = site.Port,
                User = string.IsNullOrEmpty(site.User) ? "anonymous" : site.User,
                Password = pwd,
                KeyPath = site.KeyPath,
                Dir = site.Dir,
                VerifyTls = site.VerifyTls,
                SiteName = string.IsNullOrEmpty(site.Name) ? site.Host : site.Name
            };
            result.Title = result.Config.SiteName;
        };

        RenderList();
        FillForm(sites.FirstOrDefault());
        if (sites.Count > 0) { selectedId = sites[0].Id; RenderList(); FillForm(store.SiteForConnect(sites[0].Id) ?? sites[0]); }
        await dlg.ShowAsync();
        return result.Config != null ? result : null;
    }
}
