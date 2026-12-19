using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace TrixFTP.Models;

public sealed class Site
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Proto { get; set; } = "ftp";
    public string Host { get; set; } = "";
    public int? Port { get; set; }
    public string User { get; set; } = "";
    public string? Pwd { get; set; }
    [JsonIgnore] public bool HasPwd { get; set; }
    public string? KeyPath { get; set; }
    public string? KeyPass { get; set; }
    public string? Dir { get; set; }
    public bool VerifyTls { get; set; }
    public long LastUsed { get; set; }
    [JsonIgnore] public string Subtitle => string.IsNullOrEmpty(User) ? Host : $"{User}@{Host}";
    [JsonIgnore] public string ProtoBadge => (Proto ?? "ftp").ToUpperInvariant();
}

public sealed class AppSettings
{
    public bool VerifyTls { get; set; }
    public int MaxParallel { get; set; } = 2;
    public int SpeedLimit { get; set; }
    public string AskOverwrite { get; set; } = "ask";
    public bool Resume { get; set; } = true;
    public bool PreserveTimes { get; set; } = true;
    public bool KeepAlive { get; set; } = true;
    public bool ShowHidden { get; set; }
    public bool SavePasswords { get; set; } = true;
    public string Theme { get; set; } = "system";
}

/// <summary>Connection parameters (serializable, kept for reconnect).</summary>
public sealed class ConnectConfig
{
    public string Proto { get; set; } = "ftp";
    public string Host { get; set; } = "";
    public int? Port { get; set; }
    public string User { get; set; } = "anonymous";
    public string Password { get; set; } = "";
    public string? KeyPath { get; set; }
    public string? KeyPass { get; set; }
    public string? Dir { get; set; }
    public bool VerifyTls { get; set; }
    public int TimeoutSec { get; set; } = 30;
    public string? SiteName { get; set; }
}

public sealed class ConnMeta
{
    public string Host { get; set; } = "";
    public string User { get; set; } = "anonymous";
    public string Proto { get; set; } = "ftp";
    public ConnectConfig Cfg { get; set; } = new();
}

/// <summary>One entry in a local or remote directory listing.</summary>
public sealed class FileItem
{
    public string Name { get; set; } = "";
    public bool IsDir { get; set; }
    public bool IsLink { get; set; }
    public bool IsParent { get; set; }
    public long Size { get; set; }
    public long Mtime { get; set; }
    public string Perms { get; set; } = "";
    public string Target { get; set; } = "";
    public string Owner { get; set; } = "";

    [JsonIgnore] public string SizeText => IsDir || IsParent ? "" : Fmt.Size(Size);
    [JsonIgnore] public string DateText => Fmt.Date(Mtime);
    [JsonIgnore] public string KindText => IsParent ? "Parent folder" : Fmt.Kind(this);
    [JsonIgnore] public string Glyph => IsParent ? "\u2191" : Fmt.Glyph(this);
}

/// <summary>An item in the transfer queue.</summary>
public sealed class TransferJob
{
    public int Id { get; set; }
    public int? RootId { get; set; }
    public int? ParentId { get; set; }
    public string Sid { get; set; } = "";
    public ConnMeta? Meta { get; set; }
    public string Dir { get; set; } = "up";
    public bool IsContainer { get; set; }
    public string Src { get; set; } = "";
    public string Dst { get; set; } = "";
    public string Name { get; set; } = "";
    public long Size { get; set; }
    public long Bytes { get; set; }
    public long ResumeOffset { get; set; }
    public long Mtime { get; set; }
    public long LastProgSent { get; set; }
    public string State { get; set; } = "queued";
    public string Error { get; set; } = "";
    public int ChildTotal { get; set; }
    public int ChildDone { get; set; }
    public int Attempts { get; set; }
    public bool UserCancel { get; set; }
    public bool Expanded { get; set; }
    public bool HasRun { get; set; }
    public long ParentSize { get; set; }
    public long ParentBytes { get; set; }
}

public sealed class TransferSpec
{
    public string Direction { get; set; } = "up";
    public string Src { get; set; } = "";
    public string Dst { get; set; } = "";
    public long Size { get; set; }
    public long Mtime { get; set; }
    public long ResumeOffset { get; set; }
    public long ThrottleBytes { get; set; }
    public Action<long>? OnProgress { get; set; }
}

public interface ITransferHandle
{
    Task Done { get; }
    void Abort();
}

public sealed class AskRequest
{
    public required TransferJob Job { get; init; }
    public required string FileName { get; init; }
    public long NewSize { get; init; }
    public long NewMtime { get; init; }
    public long CurSize { get; init; }
    public long CurMtime { get; init; }
    public bool IsDir { get; init; }
    public required string DefaultAction { get; init; }
    public TaskCompletionSource<AskAnswer> Tcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public sealed class AskAnswer
{
    public string Action { get; set; } = "cancel";
    public bool ApplyAll { get; set; }
    public string? NewDst { get; set; }
}

/// <summary>View model for one queue row (notifies the list UI).</summary>
public sealed class JobVm : INotifyPropertyChanged
{
    public int Id { get; }
    public string Dir { get; }
    private long _size;
    private long _bytes;
    private int _childTotal;
    private int _childDone;
    private string _state = "queued";
    private string _error = "";
    private string _speed = "";
    private string _eta = "";

    private readonly Queue<(long Ticks, long Bytes)> _ring = new();
    private long _speedBytes;

    public JobVm(TransferJob j)
    {
        Id = j.Id;
        Dir = j.Dir;
        _size = j.Size;
        _bytes = j.Bytes;
        _childTotal = j.ChildTotal;
        _childDone = j.ChildDone;
        _state = j.State;
        _error = j.Error;
    }

    public string Name { get; private set; } = "";
    public string Src { get; private set; } = "";
    public string Dst { get; private set; } = "";
    public string State => _state;
    public string Error => _error;
    public long SpeedBytes => _speedBytes;
    public double Percent => _size > 0 ? Math.Clamp((double)_bytes / _size * 100.0, 0, 100) : (_state == "done" ? 100 : 0);
    public bool IsActive => _state == "active";
    public bool IsIndeterminate => _size <= 0 && _state == "active";

    public string NameText => (Dir == "up" ? "\u2191  " : "\u2193  ") + Name;

    public string StateText => _state switch
    {
        "queued" => "Queued",
        "paused" => "Paused",
        "starting" => "Starting\u2026",
        "active" => "Transferring",
        "canceling" => "Canceling\u2026",
        "done" => "Done",
        "skipped" => "Skipped (exists)",
        "canceled" => "Canceled",
        "error" => "Error: " + _error,
        "parent" => "Folder",
        _ => _state
    };

    public string ProgressText
    {
        get
        {
            if (_size > 0) return $"{Fmt.Size(_bytes)} / {Fmt.Size(_size)} ({Percent:0}%)";
            if (_state == "done") return "Done";
            if (_childTotal > 0) return $"{_childDone}/{_childTotal} items";
            return _bytes > 0 ? Fmt.Size(_bytes) : "";
        }
    }

    public string SpeedText => IsActive ? _speed : "";
    public string EtaText => IsActive ? _eta : "";
    public bool IsError => _state == "error";
    public bool IsDone => _state == "done";

    public void Apply(TransferJob j, bool isProgress)
    {
        Name = j.Name;
        Src = j.Src;
        Dst = j.Dst;
        _size = j.Size;
        _bytes = j.Bytes;
        _childTotal = j.ChildTotal;
        _childDone = j.ChildDone;
        _state = j.State;
        _error = j.Error;
        if (isProgress && _state == "active") SampleSpeed();
        if (_state != "active") { _ring.Clear(); _speedBytes = 0; _speed = ""; _eta = ""; }
        RaiseAll();
    }

    private void SampleSpeed()
    {
        long now = Environment.TickCount64;
        _ring.Enqueue((now, _bytes));
        while (_ring.Count > 2 && now - _ring.Peek().Ticks > 4000) _ring.Dequeue();
        if (_ring.Count >= 2)
        {
            var a = _ring.Peek();
            double dt = (now - a.Ticks) / 1000.0;
            if (dt > 0.15)
            {
                _speedBytes = (long)Math.Max(0, (_bytes - a.Bytes) / dt);
                _speed = _speedBytes > 0 ? Fmt.Size(_speedBytes) + "/s" : "";
                _eta = _size > _bytes && _speedBytes > 0 ? Fmt.Time((_size - _bytes) / (double)_speedBytes) : "";
            }
        }
    }

    private void RaiseAll()
    {
        foreach (var p in new[] { nameof(NameText), nameof(State), nameof(Error), nameof(StateText), nameof(ProgressText),
                     nameof(Percent), nameof(IsActive), nameof(IsIndeterminate), nameof(SpeedText), nameof(EtaText),
                     nameof(IsError), nameof(IsDone), nameof(Percent), nameof(SpeedBytes) })
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class LogEntry
{
    public string Text { get; init; } = "";
    public string Level { get; init; } = "info";
}

public sealed class DriveInfoItem
{
    public string Label { get; set; } = "";
    public string Path { get; set; } = "";
}
