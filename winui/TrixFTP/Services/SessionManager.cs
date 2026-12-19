using System.Collections.Concurrent;
using TrixFTP.Models;

namespace TrixFTP.Services;

/// <summary>Owns all live sessions and handles transparent reconnects.</summary>
public sealed class SessionManager
{
    private readonly Dictionary<string, ISession> _sessions = new();
    private readonly ConcurrentDictionary<string, Task<ISession>> _spawning = new();
    private readonly Func<bool> _keepAlive;

    public event Action<string>? SessionClosed;
    public event Action<string>? SessionReconnected;

    public SessionManager(Func<bool> keepAlive)
    {
        _keepAlive = keepAlive;
    }

    private ISession Create(ConnectConfig cfg)
    {
        return cfg.Proto == "sftp" ? new SftpSession(cfg) : new FtpSession(cfg, _keepAlive());
    }

    /// <summary>Open a new session for a tab.</summary>
    public async Task<ISession> ConnectAsync(ConnectConfig cfg)
    {
        var session = Create(cfg);
        try
        {
            await session.InitAsync();
        }
        catch
        {
            try { await session.CloseAsync(); } catch { }
            throw;
        }
        lock (_sessions)
        {
            _sessions[session.Id] = session;
        }
        return session;
    }

    public ISession? Get(string? sid)
    {
        if (string.IsNullOrEmpty(sid)) return null;
        lock (_sessions) return _sessions.TryGetValue(sid, out var s) ? s : null;
    }

    public async Task CloseAsync(string sid)
    {
        ISession? s;
        lock (_sessions)
        {
            if (!_sessions.TryGetValue(sid, out s)) return;
            _sessions.Remove(sid);
        }
        try { await s.CloseAsync(); } catch { }
        SessionClosed?.Invoke(sid);
    }

    /// <summary>Reconnect a dead session in place (keeps the same Id).</summary>
    public async Task<ISession?> ReconnectAsync(string sid)
    {
        ISession? old;
        lock (_sessions)
        {
            if (!_sessions.TryGetValue(sid, out old)) return null;
        }
        try { await old.CloseAsync(); } catch { }
        var fresh = await ConnectAsync(old.Cfg);
        lock (_sessions)
        {
            // remove the newly generated id and re-register under the old id
            _sessions.Remove(fresh.Id);
            if (fresh is FtpSession f) f.Id = sid;
            if (fresh is SftpSession sf) sf.Id = sid;
            _sessions[sid] = fresh;
        }
        SessionReconnected?.Invoke(sid);
        return fresh;
    }

    public ISession? FindLive(ConnMeta? meta)
    {
        if (meta == null || string.IsNullOrEmpty(meta.Host)) return null;
        lock (_sessions)
        {
            foreach (var s in _sessions.Values)
            {
                if (!s.IsConn || s.Cfg == null) continue;
                string u1 = string.IsNullOrEmpty(s.Cfg.User) ? "anonymous" : s.Cfg.User;
                string u2 = string.IsNullOrEmpty(meta.User) ? "anonymous" : meta.User;
                if (s.Cfg.Host == meta.Host && u1 == u2 && (s.Cfg.Proto ?? "ftp") == (meta.Proto ?? "ftp")) return s;
            }
        }
        return null;
    }

    /// <summary>Find or auto-open a session for a queued job.</summary>
    public async Task<ISession?> EnsureSessionAsync(TransferJob j)
    {
        var existing = Get(j.Sid);
        if (existing != null && existing.IsConn) return existing;
        var live = FindLive(j.Meta);
        if (live != null) return live;
        if (j.Meta?.Cfg == null) return null;
        string key = $"{j.Meta.Host}|{j.Meta.User}|{j.Meta.Proto}";
        var task = _spawning.GetOrAdd(key, k => Task.Run(async () =>
        {
            try
            {
                var s = Create(j.Meta.Cfg);
                await s.InitAsync();
                lock (_sessions) _sessions[s.Id] = s;
                return s;
            }
            finally
            {
                _spawning.TryRemove(key, out _);
            }
        }));
        try
        {
            return await task;
        }
        catch
        {
            return null;
        }
    }

    public async Task CloseAllAsync()
    {
        List<ISession> all;
        lock (_sessions) { all = _sessions.Values.ToList(); _sessions.Clear(); }
        foreach (var s in all)
        {
            try { await s.CloseAsync(); } catch { }
        }
    }
}
