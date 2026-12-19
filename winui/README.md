# TrixFTP for Windows — WinUI 3

Native Windows port of TrixFTP (C# / XAML, Windows App SDK 1.8, .NET 9).
This is a standalone unpackaged WinUI 3 app; the Electron sources in the repo root stay untouched.

## Features

- Protocols: FTP, FTPS (explicit TLS), SFTP (password or private key)
- Quick Connect bar, multi-session tabs, Site Manager (F8 / Ctrl+S) with DPAPI-encrypted passwords
- Dual panes (local + remote): columns, sorting, filter, hidden files, parent row, type-ahead, F5/F2/Delete/Backspace, drag & drop between panes and from Explorer
- Transfer queue: 1–6 parallel jobs, pause/resume/retry/cancel/clear, live speed and ETA, KB/s limit, resume via offset, conflict policy (overwrite / resume / skip / rename, apply to all), auto-reconnect
- Log dock with server command input (FTP), status bar, auto-update check against GitHub Releases

## Layout

```
TrixFTP.csproj            project file (x64, unpackaged, self-contained Windows App SDK)
App.xaml / App.xaml.cs    application resources + startup
MainWindow.xaml(.cs)      toolbar, tabs, panes, dock (log + queue), status bar, updater UI
Dialogs.cs                prompt / confirm / conflict / Site Manager / Settings dialogs
Controls/FilePaneControl  one file pane (local or remote)
Models/Models.cs          Site, AppSettings, FileItem, TransferJob, JobVm, ...
Services/
  Store.cs                JSON store at %APPDATA%\TrixFTP\trixftp-winui.json + DPAPI
  LocalFs.cs              local filesystem helpers
  ISession.cs             session contract, remote path helpers, throttled stream copy
  FtpSession.cs           FluentFTP engine (FTP / FTPS)
  SftpSession.cs          SSH.NET engine (SFTP)
  SessionManager.cs       session registry, reconnect, auto-open for queue
  TransferQueue.cs        transfer queue
  Updater.cs              GitHub Releases check + download
```

## Build / run

Requires the .NET 9 SDK.

```bash
cd winui/TrixFTP
dotnet build -c Debug
# run:
bin/x64/Debug/net9.0-windows10.0.19041.0/win-x64/TrixFTP.exe
```

Packages: `Microsoft.WindowsAppSDK`, `Microsoft.Windows.SDK.BuildTools`, `FluentFTP`, `SSH.NET`, `System.Security.Cryptography.ProtectedData` (MIT).
