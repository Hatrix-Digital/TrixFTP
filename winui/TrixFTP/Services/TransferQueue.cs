using TrixFTP.Models;

namespace TrixFTP.Services;

public sealed class QueueSpec
{
    public string Sid { get; set; } = "";
    public ConnMeta? Meta { get; set; }
    public string Dir { get; set; } = "up";
    public string Src { get; set; } = "";
    public string Dst { get; set; } = "";
    public bool IsDir { get; set; }
    public long Size { get; set; }
    public long Mtime { get; set; }
}

/// <summary>Transfer queue: parallel jobs, resume, conflict policies, pause/retry/clear.</summary>
public sealed class TransferQueue
{
    private readonly object _sync = new();
    private readonly List<TransferJob> _jobs = new();
    private readonly Dictionary<int, ITransferHandle> _handles = new();
    private readonly SessionManager _sessions;
    private readonly Store _store;
    private int _seq = 1;
    private bool _globalPaused;
    private string? _askAllPolicy;

    public event Action<TransferJob, bool>? JobUpdated;
    public event Action<AskRequest>? AskRequested;
    public event Action? Cleared;
    public event Action? AllDone;

    public TransferQueue(SessionManager sessions, Store store)
    {
        _sessions = sessions;
        _store = store;
        _sessions.SessionClosed += OnSessionClosed;
    }

    private void Send(TransferJob j, bool progress = false) => JobUpdated?.Invoke(j, progress);

    // ---------------- public API ----------------
    public IReadOnlyList<int> Add(IEnumerable<QueueSpec> specs)
    {
        var ids = new List<int>();
        var added = new List<TransferJob>();
        lock (_sync)
        {
            foreach (var s in specs)
            {
                var job = new TransferJob
                {
                    Id = _seq++,
                    Sid = s.Sid,
                    Meta = s.Meta,
                    Dir = s.Dir,
                    IsContainer = s.IsDir,
                    Src = s.Src,
                    Dst = s.Dst,
                    Name = RemotePath.BaseName(s.Dst),
                    Size = s.Size,
                    Mtime = s.Mtime,
                    State = "queued"
                };
                _jobs.Add(job);
                added.Add(job);
                ids.Add(job.Id);
            }
        }
        foreach (var j in added) Send(j);
        Pump();
        return ids;
    }

    public void Pause(int id)
    {
        TransferJob? j; lock (_sync) j = _jobs.FirstOrDefault(x => x.Id == id);
        if (j == null) return;
        lock (_sync) { if (j.State == "queued") j.State = "paused"; else return; }
        Send(j);
    }

    public void ResumeJob(int id)
    {
        TransferJob? j; lock (_sync) j = _jobs.FirstOrDefault(x => x.Id == id);
        if (j == null) return;
        lock (_sync) { if (j.State == "paused") j.State = "queued"; else return; }
        Send(j);
        Pump();
    }

    public void PauseAll()
    {
        var changed = new List<TransferJob>();
        lock (_sync)
        {
            _globalPaused = true;
            foreach (var j in _jobs) if (j.State == "queued") { j.State = "paused"; changed.Add(j); }
        }
        foreach (var j in changed) Send(j);
    }

    public void ResumeAll()
    {
        var changed = new List<TransferJob>();
        lock (_sync)
        {
            _globalPaused = false;
            foreach (var j in _jobs) if (j.State == "paused") { j.State = "queued"; changed.Add(j); }
        }
        foreach (var j in changed) Send(j);
        Pump();
    }

    public void Cancel(int id)
    {
        TransferJob? j; lock (_sync) j = _jobs.FirstOrDefault(x => x.Id == id);
        if (j == null) return;
        bool abort = false; ITransferHandle? h = null;
        lock (_sync)
        {
            if (j.State is "queued" or "paused" or "starting")
            {
                j.State = "canceled";
            }
            else if (j.State == "active")
            {
                j.UserCancel = true;
                _handles.TryGetValue(j.Id, out h);
                j.State = "canceling";
                abort = true;
            }
            else return;
        }
        Send(j);
        if (abort) { try { h?.Abort(); } catch { } }
        if (!abort) { Pump(); MaybeAllDone(); }
    }

    public void Retry(int id)
    {
        TransferJob? j; lock (_sync) j = _jobs.FirstOrDefault(x => x.Id == id);
        if (j == null) return;
        lock (_sync)
        {
            if (j.State != "error" && j.State != "canceled") return;
            j.State = "queued"; j.Error = ""; j.Bytes = 0; j.ResumeOffset = 0;
            j.Expanded = false; j.ChildTotal = 0; j.ChildDone = 0; j.Attempts = 0; j.UserCancel = false;
            j.ParentSize = 0; j.ParentBytes = 0;
        }
        Send(j);
        Pump();
    }

    public bool Clear(bool force)
    {
        bool hasActive;
        lock (_sync) hasActive = _jobs.Any(j => j.State is "starting" or "active" or "canceling");
        if (!force && hasActive) return false;
        List<int> toCancel;
        lock (_sync)
        {
            toCancel = _jobs.Where(j => j.State is "queued" or "paused").Select(j => j.Id).ToList();
        }
        foreach (var id in toCancel) Cancel(id);
        lock (_sync)
        {
            _jobs.RemoveAll(j => j.State is "done" or "skipped" or "error" or "canceled" or "canceling");
        }
        Cleared?.Invoke();
        return true;
    }

    public void ClearTerminal()
    {
        lock (_sync)
        {
            _jobs.RemoveAll(j => j.State is "done" or "skipped");
        }
        Cleared?.Invoke();
    }

    public int ActiveCount() { lock (_sync) return _jobs.Count(j => j.State is "starting" or "active" or "canceling"); }

    public bool IsBusy()
    {
        lock (_sync) return _jobs.Any(j => j.State is "starting" or "active" or "canceling" or "queued");
    }

    public List<TransferJob> Snapshot()
    {
        lock (_sync) return _jobs.ToList();
    }

    public TransferJob? Find(int id)
    {
        lock (_sync) return _jobs.FirstOrDefault(j => j.Id == id);
    }

    // ---------------- pump ----------------
    private void Pump()
    {
        var started = new List<TransferJob>();
        lock (_sync)
        {
            if (_globalPaused) return;
            int max = Math.Clamp(_store.GetSettings().MaxParallel, 1, 6);
            while (_jobs.Count(j => j.State is "starting" or "active" or "canceling") < max)
            {
                var j = _jobs.FirstOrDefault(x => x.State == "queued");
                if (j == null) break;
                // Reserve the slot synchronously before any await.
                j.State = "starting";
                started.Add(j);
            }
        }
        foreach (var j in started)
        {
            Send(j);
            _ = Task.Run(() => StartJobAsync(j));
        }
    }

    private async Task StartJobAsync(TransferJob j)
    {
        if (_globalPaused)
        {
            bool changed = false;
            lock (_sync) { if (j.State == "starting") { j.State = "queued"; changed = true; } }
            if (changed) Send(j);
            return;
        }
        ISession? ses = null;
        try
        {
            ses = await GetLiveSessionAsync(j).ConfigureAwait(false);
        }
        catch { ses = null; }

        lock (_sync) { if (j.State != "starting") return; }
        if (ses == null)
        {
            lock (_sync) { j.State = "error"; j.Error = "session disconnected"; }
            Send(j);
            Pump();
            MaybeAllDone();
            return;
        }
        try
        {
            if (j.IsContainer)
            {
                bool expanded;
                lock (_sync) expanded = j.Expanded;
                if (!expanded)
                {
                    await ExpandDirAsync(j, ses).ConfigureAwait(false);
                    bool nowExpanded;
                    lock (_sync) nowExpanded = j.Expanded;
                    if (nowExpanded) return;
                }
                return;
            }
            await RunFileAsync(j, ses).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            string msg = ex.Message;
            bool retriable;
            lock (_sync)
            {
                retriable = !j.UserCancel && j.Attempts < 1 && IsConnectionLoss(msg);
                if (retriable)
                {
                    j.Attempts++;
                    j.State = "queued"; j.Error = ""; j.Bytes = 0; j.ResumeOffset = 0;
                    if (j.IsContainer) j.Expanded = false;
                }
                else
                {
                    j.State = "error"; j.Error = msg;
                }
            }
            Send(j);
            if (retriable) { Pump(); MaybeAllDone(); }
            else { Pump(); MaybeAllDone(); }
        }
    }

    private static bool IsConnectionLoss(string msg) =>
        System.Text.RegularExpressions.Regex.IsMatch(msg,
            "not connected|disconnected|closed|aborted|ECONNRESET|ECONNREFUSED|EPIPE|ETIMEDOUT|timeout|socket|connection lost|broken pipe",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private async Task<ISession?> GetLiveSessionAsync(TransferJob j)
    {
        var s = _sessions.Get(j.Sid);
        if (s != null && s.IsConn) return s;
        try
        {
            s = await _sessions.EnsureSessionAsync(j).ConfigureAwait(false);
        }
        catch { s = null; }
        if (s != null && s.IsConn)
        {
            j.Sid = s.Id;
            return s;
        }
        return null;
    }

    private async Task ExpandDirAsync(TransferJob j, ISession ses)
    {
        lock (_sync) j.Expanded = true; // try marker
        List<FileItem> entries;
        try
        {
            entries = j.Dir == "dn"
                ? await ses.ListAsync(j.Src).ConfigureAwait(false)
                : await LocalFs.ListDirAsync(j.Src).ConfigureAwait(false);
        }
        catch
        {
            lock (_sync) j.Expanded = false;
            throw;
        }
        lock (_sync) j.RootId ??= j.Id;
        int rootId = j.RootId!.Value;
        var kids = new List<TransferJob>();
        foreach (var ent in entries)
        {
            string childSrc = j.Dir == "dn" ? RemotePath.Join(j.Src, ent.Name) : LocalFs.Join(j.Src, ent.Name);
            string childDst = j.Dir == "dn" ? LocalFs.Join(j.Dst, ent.Name) : RemotePath.Join(j.Dst, ent.Name);
            kids.Add(new TransferJob
            {
                Id = _seq++,
                RootId = rootId,
                ParentId = j.Id,
                Sid = j.Sid,
                Meta = j.Meta,
                Dir = j.Dir,
                IsContainer = ent.IsDir,
                Src = childSrc,
                Dst = childDst,
                Name = ent.Name,
                Size = ent.IsDir ? 0 : ent.Size,
                Mtime = ent.Mtime,
                State = "queued"
            });
        }
        try
        {
            if (j.Dir == "dn") await LocalFs.EnsureDirAsync(j.Dst).ConfigureAwait(false);
            else await ses.MkdirpAsync(j.Dst).ConfigureAwait(false);
        }
        catch
        {
            lock (_sync) j.Expanded = false;
            throw;
        }
        lock (_sync)
        {
            int idx = _jobs.FindIndex(x => x.Id == j.Id);
            if (idx < 0) idx = _jobs.Count;
            _jobs.InsertRange(idx, kids);
            j.ChildTotal = kids.Count;
            j.ChildDone = 0;
            j.State = "parent";
            j.Size = 0; j.Bytes = 0;
            j.ParentSize = 0; j.ParentBytes = 0;
        }
        foreach (var k in kids) Send(k);
        Send(j);
        if (kids.Count == 0)
        {
            FinalizeContainer(j);
            return;
        }
        Pump();
    }

    private async Task RunFileAsync(TransferJob j, ISession ses)
    {
        lock (_sync)
        {
            j.State = "active"; j.Error = ""; j.HasRun = true;
        }
        Send(j);

        var st = _store.GetSettings();
        long throttleBytes = Math.Max(0, (long)st.SpeedLimit) * 1024;

        bool isRoot;
        lock (_sync) isRoot = j.RootId == null;
        if (isRoot)
        {
            await ResolvePolicyAsync(j, ses, st).ConfigureAwait(false);
            bool stillActive;
            lock (_sync) stillActive = j.State == "active";
            if (!stillActive) { Settle(j); return; }
        }

        // Tree children: implicit resume semantics (sizes known from listing)
        bool rootIdSet;
        lock (_sync) rootIdSet = j.RootId != null;
        if (rootIdSet && st.Resume && j.Size > 0)
        {
            try
            {
                var dstStat = j.Dir == "dn" ? LocalFs.StatPath(j.Dst) : await ses.StatAsync(j.Dst).ConfigureAwait(false);
                if (dstStat != null && !dstStat.Value.IsDir && dstStat.Value.Size == j.Size)
                {
                    lock (_sync) { j.State = "skipped"; j.Bytes = j.Size; }
                    Send(j); Settle(j); return;
                }
                if (dstStat != null && !dstStat.Value.IsDir && dstStat.Value.Size < j.Size)
                {
                    lock (_sync) j.ResumeOffset = dstStat.Value.Size;
                }
            }
            catch { /* fresh copy */ }
        }

        var handle = await ses.TransferAsync(new TransferSpec
        {
            Direction = j.Dir,
            Src = j.Src,
            Dst = j.Dst,
            Size = j.Size,
            Mtime = j.Mtime,
            ResumeOffset = j.ResumeOffset,
            ThrottleBytes = throttleBytes,
            OnProgress = bytes =>
            {
                long clamped = Math.Max(0, Math.Min(bytes, j.Size > 0 ? j.Size : bytes));
                if (clamped == j.Bytes) return;
                lock (_sync) j.Bytes = clamped;
                long now = Environment.TickCount64;
                if (now - j.LastProgSent >= 100)
                {
                    j.LastProgSent = now;
                    Send(j, true);
                }
            }
        }).ConfigureAwait(false);

        lock (_sync) _handles[j.Id] = handle;
        try
        {
            await handle.Done.ConfigureAwait(false);
        }
        finally
        {
            lock (_sync) _handles.Remove(j.Id);
        }

        if (st.PreserveTimes && j.Mtime > 0)
        {
            try
            {
                if (j.Dir == "dn") await LocalFs.SetTimesAsync(j.Dst, j.Mtime).ConfigureAwait(false);
                else await ses.SetTimesAsync(j.Dst, j.Mtime).ConfigureAwait(false);
            }
            catch { }
        }

        try
        {
            var v = j.Dir == "dn" ? LocalFs.StatPath(j.Dst) : await ses.StatAsync(j.Dst).ConfigureAwait(false);
            if (v != null && j.Size > 0 && v.Value.Size != j.Size)
                throw new InvalidOperationException($"size mismatch ({v.Value.Size} != {j.Size})");
        }
        catch (Exception ex)
        {
            string msg = ex.Message;
            bool dropped = IsConnectionLoss(msg);
            if (dropped && j.Size > 0 && j.Bytes >= j.Size)
            {
                lock (_sync) { j.Bytes = j.Size; j.State = "done"; }
                Send(j); Settle(j); return;
            }
            lock (_sync) { j.State = "error"; j.Error = "verify: " + msg; }
            Send(j); Settle(j); return;
        }

        lock (_sync) { j.Bytes = j.Size > 0 ? j.Size : j.Bytes; j.State = "done"; }
        Send(j);
        Settle(j);
    }

    private void Settle(TransferJob j)
    {
        FinishChild(j);
        Pump();
        MaybeAllDone();
    }

    private async Task ResolvePolicyAsync(TransferJob j, ISession ses, AppSettings st)
    {
        if (j.ResumeOffset > 0) return;
        (bool Exists, bool IsDir, long Size, long Mtime)? dstStat;
        try
        {
            dstStat = j.Dir == "dn" ? LocalFs.StatPath(j.Dst) : await ses.StatAsync(j.Dst).ConfigureAwait(false);
        }
        catch { dstStat = null; }
        if (dstStat == null) return;

        if (_askAllPolicy == null)
        {
            string def = st.AskOverwrite == "skip" || st.AskOverwrite == "resume" ? st.AskOverwrite : "overwrite";
            var req = new AskRequest
            {
                Job = j,
                FileName = j.Name,
                NewSize = j.Size,
                NewMtime = j.Mtime,
                CurSize = dstStat.Value.Size,
                CurMtime = dstStat.Value.Mtime,
                IsDir = dstStat.Value.IsDir,
                DefaultAction = def
            };
            AskRequested?.Invoke(req);
            var answer = await req.Tcs.Task.ConfigureAwait(false);
            if (answer == null || answer.Action == "cancel")
            {
                lock (_sync) { j.State = "canceled"; j.Error = "canceled by user"; }
                Send(j);
                return;
            }
            if (answer.ApplyAll) _askAllPolicy = answer.Action;
            if (answer.Action == "skip") { lock (_sync) j.State = "skipped"; Send(j); return; }
            if (answer.Action == "resume" && dstStat.Value.Size < j.Size)
            {
                lock (_sync) j.ResumeOffset = dstStat.Value.Size;
                return;
            }
            if (answer.Action == "rename")
            {
                lock (_sync)
                {
                    if (!string.IsNullOrEmpty(answer.NewDst))
                    {
                        j.Dst = answer.NewDst!;
                        j.Name = RemotePath.BaseName(j.Dst);
                    }
                }
                return;
            }
            return; // overwrite -> fresh copy
        }

        string policy = _askAllPolicy;
        if (policy == "resume")
        {
            if (dstStat.Value.Size == j.Size && j.Size > 0) { lock (_sync) j.State = "skipped"; Send(j); return; }
            if (dstStat.Value.Size < j.Size) { lock (_sync) j.ResumeOffset = dstStat.Value.Size; return; }
            return;
        }
        if (policy == "skip")
        {
            lock (_sync)
            {
                if (j.Size > 0 && dstStat.Value.Size == j.Size) j.State = "skipped";
                else { j.State = "error"; j.Error = "target exists"; }
            }
            Send(j);
            return;
        }
        if (policy == "overwrite")
        {
            if (j.Size > 0 && dstStat.Value.Size == j.Size) { lock (_sync) j.State = "skipped"; Send(j); return; }
            return;
        }
    }

    private void FinishChild(TransferJob j)
    {
        if (j.ParentId == null) return;
        TransferJob? parent; List<TransferJob>? kidsToCheck = null;
        lock (_sync)
        {
            parent = _jobs.FirstOrDefault(x => x.Id == j.ParentId);
            if (parent == null) return;
            parent.ChildDone++;
            parent.ParentSize += j.Size;
            parent.ParentBytes += j.State is "done" or "skipped" ? j.Size : 0;
            parent.Size = parent.ParentSize;
            parent.Bytes = parent.ParentBytes;
        }
        Send(parent);
        lock (_sync) kidsToCheck = _jobs.Where(x => x.ParentId == parent.Id).ToList();
        bool allFinished;
        lock (_sync) allFinished = parent.ChildDone >= parent.ChildTotal;
        if (allFinished) FinalizeContainer(parent);
    }

    private void FinalizeContainer(TransferJob c)
    {
        List<TransferJob> kids;
        lock (_sync)
        {
            kids = _jobs.Where(x => x.ParentId == c.Id).ToList();
            if (kids.Any(k => k.State == "error")) { c.State = "error"; c.Error = "some files failed"; }
            else if (kids.Count > 0 && kids.All(k => k.State == "skipped")) c.State = "skipped";
            else c.State = "done";
            c.Bytes = c.ParentBytes;
            c.Size = c.ParentSize;
        }
        Send(c);
        FinishChild(c);
        Pump();
        MaybeAllDone();
    }

    private void MaybeAllDone()
    {
        if (IsBusy()) return;
        _askAllPolicy = null;
        AllDone?.Invoke();
    }

    private void OnSessionClosed(string sid)
    {
        var toSend = new List<TransferJob>();
        lock (_sync)
        {
            foreach (var j in _jobs)
            {
                if (j.Sid != sid) continue;
                if (j.State == "active")
                {
                    _handles.TryGetValue(j.Id, out var h);
                    try { h?.Abort(); } catch { }
                    j.State = "canceling";
                    toSend.Add(j);
                }
            }
        }
        foreach (var j in toSend) Send(j);
    }
}
