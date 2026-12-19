using FluentFTP;
using TrixFTP.Models;

namespace TrixFTP.Services;

/// <summary>FTP / FTPS session built on FluentFTP.</summary>
public sealed class FtpSession : ISession
{
    private AsyncFtpClient _client;
    private readonly ConnectConfig _cfg;
    private readonly bool _keepAlive;
    private bool _alive;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Timer? _keepTimer;
    private bool _closedByUser;

    public string Id { get; set; } = "ftp" + Guid.NewGuid().ToString("N")[..7];
    public string Type => "ftp";
    public ConnectConfig Cfg => _cfg;
    public bool IsConn => _alive && !_closedByUser && _client.IsConnected;

    public FtpSession(ConnectConfig cfg, bool keepAlive)
    {
        _cfg = cfg;
        _keepAlive = keepAlive;
        _client = CreateClient(cfg);
    }

    private static AsyncFtpClient CreateClient(ConnectConfig cfg)
    {
        int timeoutMs = Math.Max(5, cfg.TimeoutSec) * 1000;
        var fc = new FtpConfig
        {
            ConnectTimeout = timeoutMs,
            ReadTimeout = timeoutMs,
            WriteTimeout = timeoutMs,
            DataConnectionConnectTimeout = timeoutMs,
            DataConnectionReadTimeout = timeoutMs,
            DataConnectionWriteTimeout = timeoutMs,
            DataConnectionType = FtpDataConnectionType.AutoPassive,
            ValidateAnyCertificate = !cfg.VerifyTls,
            RetryAttempts = 1
        };
        if (cfg.Proto == "ftpes" || cfg.Proto == "ftpes-implicit")
        {
            fc.EncryptionMode = cfg.Proto == "ftpes-implicit" ? FtpEncryptionMode.Implicit : FtpEncryptionMode.Explicit;
            fc.DataConnectionEncryption = true;
        }
        else
        {
            fc.EncryptionMode = FtpEncryptionMode.None;
            fc.DataConnectionEncryption = false;
        }
        int port = cfg.Port ?? (cfg.Proto == "ftpes-implicit" ? 990 : 21);
        string user = string.IsNullOrEmpty(cfg.User) ? "anonymous" : cfg.User;
        string pass = string.IsNullOrEmpty(cfg.Password) ? (user == "anonymous" ? "guest" : "") : cfg.Password;
        return new AsyncFtpClient(cfg.Host, user, pass, port, fc);
    }

    public async Task<string> InitAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await _client.Connect().ConfigureAwait(false);
            _alive = true;
            string cwd = "/";
            try
            {
                if (!string.IsNullOrEmpty(_cfg.Dir))
                {
                    try { await _client.SetWorkingDirectory(_cfg.Dir).ConfigureAwait(false); }
                    catch (Exception ex) { AppLog.Warn($"Cannot enter directory {_cfg.Dir}: {ex.Message}"); }
                }
                cwd = RemotePath.Normalize(await _client.GetWorkingDirectory().ConfigureAwait(false));
            }
            catch { }
            AppLog.Info($"Connected to {_cfg.Host}:{_cfg.Port ?? 21} as {(_cfg.User == "" ? "anonymous" : _cfg.User)}{(_cfg.Proto != "ftp" ? " (TLS)" : "")}");
            if (_keepAlive)
            {
                _keepTimer = new Timer(async _ =>
                {
                    if (!IsConn) return;
                    if (!await _gate.WaitAsync(0).ConfigureAwait(false)) return;
                    try { if (IsConn) await _client.Execute("NOOP").ConfigureAwait(false); }
                    catch { }
                    finally { _gate.Release(); }
                }, null, 20000, 20000);
            }
            return cwd;
        }
        catch
        {
            _alive = false;
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<T> RunAsync<T>(Func<Task<T>> fn)
    {
        if (!IsConn) throw new InvalidOperationException("not connected");
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!IsConn) throw new InvalidOperationException("not connected");
            return await fn().ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private async Task RunAsync(Func<Task> fn)
    {
        await RunAsync<bool>(async () => { await fn().ConfigureAwait(false); return true; }).ConfigureAwait(false);
    }

    public async Task CloseAsync()
    {
        _closedByUser = true;
        _alive = false;
        _keepTimer?.Dispose();
        _keepTimer = null;
        try { await _client.Disconnect().ConfigureAwait(false); } catch { }
        try { _client.Dispose(); } catch { }
    }

    public Task<List<FileItem>> ListAsync(string path) => RunAsync(async () =>
    {
        var list = await _client.GetListing(string.IsNullOrEmpty(path) ? "/" : path).ConfigureAwait(false);
        var result = new List<FileItem>();
        foreach (var f in list)
        {
            if (f.Name == "." || f.Name == "..") continue;
            result.Add(new FileItem
            {
                Name = f.Name,
                IsDir = f.Type == FtpObjectType.Directory,
                IsLink = f.Type == FtpObjectType.Link,
                Size = f.Type == FtpObjectType.Directory ? 0 : f.Size,
                Mtime = f.Modified != default ? new DateTimeOffset(f.Modified.ToUniversalTime()).ToUnixTimeSeconds() : 0,
                Perms = f.RawPermissions ?? "",
                Target = f.LinkTarget ?? "",
                Owner = f.RawOwner ?? ""
            });
        }
        return result;
    });

    public async Task<(bool Exists, bool IsDir, long Size, long Mtime)?> StatAsync(string path)
    {
        string p = RemotePath.Normalize(path);
        if (p == "/") return (true, true, 0, 0);
        return await RunAsync<(bool, bool, long, long)?>(async () =>
        {
            string parent = RemotePath.Parent(p);
            string name = RemotePath.BaseName(p);
            try
            {
                var list = await _client.GetListing(parent).ConfigureAwait(false);
                foreach (var f in list)
                {
                    if (f.Name != name) continue;
                    return (true, f.Type == FtpObjectType.Directory, f.Size,
                        f.Modified != default ? new DateTimeOffset(f.Modified.ToUniversalTime()).ToUnixTimeSeconds() : 0);
                }
                return null;
            }
            catch
            {
                return null;
            }
        }).ConfigureAwait(false);
    }

    public Task<string> GetwdAsync() => RunAsync(async () => RemotePath.Normalize(await _client.GetWorkingDirectory().ConfigureAwait(false)));

    public Task MkdirpAsync(string path) => RunAsync(() => _client.CreateDirectory(path, true));

    public Task RemoveAsync(string path, bool isDir) => RunAsync(async () =>
    {
        if (isDir) await _client.DeleteDirectory(path).ConfigureAwait(false);
        else await _client.DeleteFile(path).ConfigureAwait(false);
    });

    public Task RenameAsync(string from, string to) => RunAsync(() => _client.Rename(from, to));

    public Task<string> ChmodAsync(string path, string mode) => RunAsync(async () =>
    {
        int oct = ParseOctal(mode);
        var owner = PermOf((oct >> 6) & 7);
        var group = PermOf((oct >> 3) & 7);
        var other = PermOf(oct & 7);
        await _client.SetFilePermissions(path, owner, group, other).ConfigureAwait(false);
        return "OK";
    });

    private static int ParseOctal(string mode)
    {
        string m = (mode ?? "").Trim();
        if (m.Length >= 3 && m.All(c => c >= '0' && c <= '7')) return Convert.ToInt32(m, 8);
        return 0;
    }

    private static FtpPermission PermOf(int v)
    {
        var p = FtpPermission.None;
        if ((v & 4) != 0) p |= FtpPermission.Read;
        if ((v & 2) != 0) p |= FtpPermission.Write;
        if ((v & 1) != 0) p |= FtpPermission.Execute;
        return p;
    }

    public Task CreateEmptyAsync(string path) => RunAsync(async () =>
    {
        await using var s = await _client.OpenWrite(path, FtpDataType.Binary, 0).ConfigureAwait(false);
        await s.FlushAsync().ConfigureAwait(false);
    });

    public Task SetTimesAsync(string path, long mtimeSec) => RunAsync(async () =>
    {
        if (mtimeSec <= 0) return;
        try { await _client.SetModifiedTime(path, DateTimeOffset.FromUnixTimeSeconds(mtimeSec).UtcDateTime).ConfigureAwait(false); }
        catch { /* server may not support */ }
    });

    public Task<string> ExecLineAsync(string cmd) => RunAsync(async () =>
    {
        var forbidden = new[] { "LIST", "RETR", "STOR", "PASV", "PORT", "EPSV", "EPRT", "STOU", "APPE", "MLSD", "MLST" };
        string t = cmd.Trim();
        string verb = t.Split(' ')[0].ToUpperInvariant();
        if (forbidden.Contains(verb)) throw new InvalidOperationException("Transfer/data commands are executed by TrixFTP internally.");
        var reply = await _client.Execute(t).ConfigureAwait(false);
        return reply.Message;
    });

    public Task<ITransferHandle> TransferAsync(TransferSpec spec)
    {
        var cts = new CancellationTokenSource();
        AsyncFtpClient? client = null;
        var handle = new FtpTransferHandle(cts, () => { try { client?.Dispose(); } catch { } });
        handle.Done = Task.Run(async () =>
        {
            try
            {
                client = CreateClient(_cfg);
                await client.Connect(cts.Token).ConfigureAwait(false);
                long off = spec.ResumeOffset;
                long total = spec.Size;
                void Report(long abs)
                {
                    long v = total > 0 ? Math.Min(abs, total) : abs;
                    try { spec.OnProgress?.Invoke(Math.Max(0, v)); } catch { }
                }
                if (spec.Direction == "dn")
                {
                    await using var remote = await client.OpenRead(spec.Src, FtpDataType.Binary, off, false, cts.Token).ConfigureAwait(false);
                    await using var local = new FileStream(spec.Dst, off > 0 ? FileMode.OpenOrCreate : FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
                    if (off > 0) local.Seek(off, SeekOrigin.Begin);
                    await StreamCopy.CopyAsync(remote, local, off, spec.ThrottleBytes, Report, cts.Token).ConfigureAwait(false);
                    await local.FlushAsync(cts.Token).ConfigureAwait(false);
                }
                else
                {
                    await using var local = new FileStream(spec.Src, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
                    if (off > 0) local.Seek(off, SeekOrigin.Begin);
                    await using var remote = await client.OpenWrite(spec.Dst, FtpDataType.Binary, off, cts.Token).ConfigureAwait(false);
                    await StreamCopy.CopyAsync(local, remote, off, spec.ThrottleBytes, Report, cts.Token).ConfigureAwait(false);
                    await remote.FlushAsync(cts.Token).ConfigureAwait(false);
                }
                if (cts.IsCancellationRequested) throw new OperationCanceledException("aborted");
            }
            catch (Exception ex) when (cts.IsCancellationRequested)
            {
                throw new OperationCanceledException("aborted", ex);
            }
            finally
            {
                try { if (client != null && client.IsConnected) await client.Disconnect().ConfigureAwait(false); } catch { }
                try { client?.Dispose(); } catch { }
            }
        }, cts.Token);
        return Task.FromResult<ITransferHandle>(handle);
    }

    public void Dispose() => Dispose(true);

    private void Dispose(bool _)
    {
        try { _keepTimer?.Dispose(); } catch { }
        try { _client.Dispose(); } catch { }
    }

    private sealed class FtpTransferHandle : ITransferHandle
    {
        private readonly CancellationTokenSource _cts;
        private readonly Action _onAbort;
        public Task Done { get; set; } = Task.CompletedTask;
        public FtpTransferHandle(CancellationTokenSource cts, Action onAbort) { _cts = cts; _onAbort = onAbort; }
        public void Abort()
        {
            try { _cts.Cancel(); } catch { }
            _onAbort();
        }
    }
}
