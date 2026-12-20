# TrixFTP

**Modern FTP / FTPS / SFTP client for Windows, Linux & macOS** — dual-pane browsing,
transfer queue, site manager, drag & drop, resume, speed limits and auto-reconnect.

Website: <https://Hatrix-Digital.github.io/TrixFTP/>

## Highlights

- Dual-pane browse with tabs, sorting, filtering, hidden files, directory compare
- Transfer queue — up to 6 parallel jobs, pause/resume/retry, live speed & ETA
- Auto-reconnect — queued jobs re-bind to a live session or open a new connection
- Site manager with OS-encrypted password storage (Electron safeStorage)
- Drag & drop files or whole folders from the OS
- Overwrite / skip / resume / rename policies with apply-to-all
- Per-queue speed limiting (KB/s)
- Keyboard-first: type-ahead jump, F5, F8, Ctrl+S …
- Windows also has a native WinUI 3 app (`winui/TrixFTP`, C# / XAML, .NET 9)
- Engines: [`basic-ftp`](https://github.com/patrickhildebrandt/basic-ftp) (FTP/FTPS) · [`ssh2`](https://github.com/mscdex/ssh2) (SFTP) · Electron 37

## Desktop app

This repository **is** the application: Electron main process (`main.js`), engines in `lib/`,
UI in `renderer/`, tests in `test/`. Latest installers are on the
[releases](https://github.com/Hatrix-Digital/TrixFTP/releases) page — see the root README for build instructions.

## Website (this folder)

Static landing page (plain HTML + CSS + small inline JavaScript, no external scripts;
web fonts load from Google Fonts with system fallbacks) with demo screenshots in `assets/`.
All data shown in the screenshots is demo data.

```bash
# local preview of the site
cd docs
npx http-server -p 4747
```

---

MIT License · © 2026 TrixFTP contributors
