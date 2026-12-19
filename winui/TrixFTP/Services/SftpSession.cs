using Renci.SshNet;
using Renci.SshNet.Sftp;
using TrixFTP.Models;

namespace TrixFTP.Services;

/// <summary>SFTP session built on SSH.NET.</summary>
public sealed class SftpSession : ISession
{
    private readonly ConnectConfig _cfg;
    private ConnectionInfo? _connInfo;
    private SftpClient? _sftp;
    private bool _alive;
    private bool _closedByUser;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public string Id { get; set; } = "sftp" + Guid.NewGuid().ToString("N")[..7];
    public string Type => "sftp";
    public ConnectConfig Cfg => _cfg;
    public bool IsConn => _alive && !_closedByUser && _sftp != null && _sftp.IsConnected;
    private string _cwd = "/";

    public SftpSession(ConnectConfig cfg)
    {
        _cfg = cfg;
    }

    private ConnectionInfo BuildConnectionInfo()
    {
        int port = _cfg.Port ?? 22;
        string user = string.IsNullOrEmpty(_cfg.User) ? "anonymous" : _cfg.User;
        var methods = new List<AuthenticationMethod>();
        if (!string.IsNullOrEmpty(_cfg.KeyPath))
        {
            var key = string.IsNullOrEmpty(_cfg.KeyPass)
                ? new PrivateKeyFile(_cfg.KeyPath)
                : new PrivateKeyFile(_cfg.KeyPath, _cfg.KeyPass);
            methods.Add(new PrivateKeyAuthenticationMethod(user, key));
        }
        else
        {
            methods.Add(new PasswordAuthenticationMethod(user, _cfg.Password ?? ""));
        }
        var ci = new ConnectionInfo(_cfg.Host, port, user, methods.ToArray())
        {
            Timeout = TimeSpan.FromSeconds(Math.Max(5, _cfg.TimeoutSec)),
        };
        return ci;
    }

    private SftpClient NewClient()
    {
        var c = new SftpClient(BuildConnectionInfo());
        c.KeepAliveInterval = TimeSpan.FromSeconds(20);
        c.OperationTimeout = TimeSpan.FromSeconds(Math.Max(5, _cfg.TimeoutSec));
        return c;
    }

    public Task<string> InitAsync() => Task.Run(() =>
    {
        _connInfo = BuildConnectionInfo();
        _sftp = NewClient();
        _sftp.Connect();
        _alive = true;
        _cwd = "/";
        try
        {
            string wd = _sftp.WorkingDirectory;
            if (!string.IsNullOrEmpty(wd)) _cwd = RemotePath.Normalize(wd);
        }
        catch { }
        if (!string.IsNullOrEmpty(_cfg.Dir))
        {
            try
            {
                if (_sftp.Exists(_cfg.Dir)) _sftp.ChangeDirectory(_cfg.Dir);
                string wd2 = _sftp.WorkingDirectory;
                if (!string.IsNullOrEmpty(wd2)) _cwd = RemotePath.Normalize(wd2);
            }
            catch { }
        }
        AppLog.Info($"Connected (SFTP) to {_cfg.Host}:{_cfg.Port ?? 22} as {_cfg.User}");
        return _cwd;
    });

    public Task CloseAsync()
    {
        _closedByUser = true;
        _alive = false;
        return Task.Run(() =>
        {
            try { _sftp?.Disconnect(); } catch { }
            try { _sftp?.Dispose(); } catch { }
            _sftp = null;
        });
    }

    private async Task<T> RunAsync<T>(Func<SftpClient, T> fn)
    {
        if (!IsConn || _sftp == null) throw new InvalidOperationException("not connected");
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!IsConn || _sftp == null) throw new InvalidOperationException("not connected");
            var client = _sftp;
            return await Task.Run(() => fn(client)).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public Task<List<FileItem>> ListAsync(string path) => RunAsync(client =>
    {
        string p = string.IsNullOrEmpty(path) ? _cwd : path;
        var result = new List<FileItem>();
        foreach (var e in client.ListDirectory(p))
        {
            if (e.Name == "." || e.Name == "..") continue;
            var a = e.Attributes;
            result.Add(new FileItem
            {
                Name = e.Name,
                IsDir = e.IsDirectory,
                IsLink = e.IsSymbolicLink,
                Size = e.IsDirectory ? 0 : e.Length,
                Mtime = a.LastWriteTimeUtc == default ? 0 : new DateTimeOffset(DateTime.SpecifyKind(a.LastWriteTimeUtc, DateTimeKind.Utc)).ToUnixTimeSeconds(),
                Target = ""
            });
        }
        return result;
    });

    public async Task<(bool Exists, bool IsDir, long Size, long Mtime)?> StatAsync(string path)
    {
        try
        {
            return await RunAsync<(bool, bool, long, long)?>(client =>
            {
                var a = client.GetAttributes(path);
                long mt = a.LastWriteTimeUtc == default ? 0 : new DateTimeOffset(DateTime.SpecifyKind(a.LastWriteTimeUtc, DateTimeKind.Utc)).ToUnixTimeSeconds();
                return (true, a.IsDirectory, a.Size, mt);
            }).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    public Task<string> GetwdAsync() => Task.FromResult(_cwd);

    public Task MkdirpAsync(string path) => RunAsync(client =>
    {
        var parts = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        string cur = "";
        foreach (var part in parts)
        {
            cur += "/" + part;
            try { client.CreateDirectory(cur); }
            catch
            {
                if (!client.Exists(cur)) throw;
            }
        }
        return true;
    });

    public Task RemoveAsync(string path, bool isDir) => RunAsync(client =>
    {
        if (isDir) Rmrf(client, path);
        else client.DeleteFile(path);
        return true;
    });

    private static void Rmrf(SftpClient client, string path)
    {
        foreach (var e in client.ListDirectory(path))
        {
            if (e.Name == "." || e.Name == "..") continue;
            string child = path.TrimEnd('/') + "/" + e.Name;
            if (e.IsDirectory && !e.IsSymbolicLink) Rmrf(client, child);
            else { try { client.DeleteFile(child); } catch { } }
        }
        client.DeleteDirectory(path);
    }

    public Task RenameAsync(string from, string to) => RunAsync(client => { client.RenameFile(from, to, true); return true; });

    public Task<string> ChmodAsync(string path, string mode) => RunAsync(client =>
    {
        string m = (mode ?? "").Trim();
        int oct = m.Length >= 3 && m.All(c => c >= '0' && c <= '7') ? Convert.ToInt32(m, 8) : 644;
        client.ChangePermissions(path, (short)oct);
        return "OK";
    });

    public Task CreateEmptyAsync(string path) => RunAsync(client =>
    {
        using var s = client.Open(path, FileMode.Create, FileAccess.Write);
        s.Write(Array.Empty<byte>(), 0, 0);
        return true;
    });

    public Task SetTimesAsync(string path, long mtimeSec) => RunAsync(client =>
    {
        if (mtimeSec <= 0) return true;
        try
        {
            var a = client.GetAttributes(path);
            var dt = DateTimeOffset.FromUnixTimeSeconds(mtimeSec).UtcDateTime;
            a.LastWriteTimeUtc = dt;
            a.LastAccessTimeUtc = dt;
            client.SetAttributes(path, a);
        }
        catch { }
        return true;
    });

    public Task<string> ExecLineAsync(string cmd) => Task.FromException<string>(new InvalidOperationException("Manual server commands are available for FTP sessions only."));

    public Task<ITransferHandle> TransferAsync(TransferSpec spec)
    {
        var cts = new CancellationTokenSource();
        SftpClient? client = null;
        var handle = new SftpHandle(cts, () => { try { client?.Dispose(); } catch { } });
        handle.Done = Task.Run(async () =>
        {
            try
            {
                client = NewClient();
                client.Connect();
                long off = spec.ResumeOffset;
                long total = spec.Size;
                void Report(long abs)
                {
                    long v = total > 0 ? Math.Min(abs, total) : abs;
                    try { spec.OnProgress?.Invoke(Math.Max(0, v)); } catch { }
                }
                if (spec.Direction == "dn")
                {
                    using var remote = client.Open(spec.Src, FileMode.Open, FileAccess.Read);
                    if (off > 0) remote.Seek(off, SeekOrigin.Begin);
                    await using var local = new FileStream(spec.Dst, off > 0 ? FileMode.OpenOrCreate : FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
                    if (off > 0) local.Seek(off, SeekOrigin.Begin);
                    await StreamCopy.CopyAsync(remote, local, off, spec.ThrottleBytes, Report, cts.Token).ConfigureAwait(false);
                    await local.FlushAsync(cts.Token).ConfigureAwait(false);
                }
                else
                {
                    await using var local = new FileStream(spec.Src, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
                    if (off > 0) local.Seek(off, SeekOrigin.Begin);
                    using var remote = client.Open(spec.Dst, off > 0 ? FileMode.OpenOrCreate : FileMode.Create, FileAccess.Write);
                    if (off > 0) remote.Seek(off, SeekOrigin.Begin);
                    await StreamCopy.CopyAsync(local, remote, off, spec.ThrottleBytes, Report, cts.Token).ConfigureAwait(false);
                    remote.Flush();
                }
                if (cts.IsCancellationRequested) throw new OperationCanceledException("aborted");
            }
            catch (Exception ex) when (cts.IsCancellationRequested)
            {
                throw new OperationCanceledException("aborted", ex);
            }
            finally
            {
                try { if (client != null && client.IsConnected) client.Disconnect(); } catch { }
                try { client?.Dispose(); } catch { }
            }
        }, cts.Token);
        return Task.FromResult<ITransferHandle>(handle);
    }

    public void Dispose()
    {
        try { _sftp?.Dispose(); } catch { }
    }

    private sealed class SftpHandle : ITransferHandle
    {
        private readonly CancellationTokenSource _cts;
        private readonly Action _onAbort;
        public Task Done { get; set; } = Task.CompletedTask;
        public SftpHandle(CancellationTokenSource cts, Action onAbort) { _cts = cts; _onAbort = onAbort; }
        public void Abort()
        {
            try { _cts.Cancel(); } catch { }
            _onAbort();
        }
    }
}
