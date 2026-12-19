using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TrixFTP.Models;

namespace TrixFTP.Services;

/// <summary>Persists sites and settings to %APPDATA%\TrixFTP\trixftp.json.</summary>
public sealed class Store
{
    private const string EncPrefix = "enc1:";
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private sealed class StoreData
    {
        public int Version { get; set; } = 2;
        public List<Site> Sites { get; set; } = new();
        public AppSettings Settings { get; set; } = new();
    }

    private StoreData _data = new();
    public string FilePath { get; }

    public Store()
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TrixFTP");
        FilePath = Path.Combine(dir, "trixftp-winui.json");
        Load();
    }

    public void Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return;
            var raw = JsonSerializer.Deserialize<StoreData>(File.ReadAllText(FilePath), JsonOpts);
            if (raw == null) return;
            _data.Sites = raw.Sites ?? new();
            _data.Settings = raw.Settings ?? new();
            foreach (var s in _data.Sites)
            {
                if (string.IsNullOrEmpty(s.Id)) s.Id = NewId();
                s.HasPwd = !string.IsNullOrEmpty(s.Pwd);
            }
            _data.Settings.MaxParallel = Math.Clamp(_data.Settings.MaxParallel, 1, 6);
            _data.Settings.SpeedLimit = Math.Max(0, _data.Settings.SpeedLimit);
        }
        catch (Exception ex)
        {
            AppLog.Warn("Cannot read settings file: " + ex.Message);
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(_data, JsonOpts), Encoding.UTF8);
        }
        catch (Exception ex)
        {
            AppLog.Warn("Cannot write settings file: " + ex.Message);
        }
    }

    private static string NewId() => "s" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString("x") + Guid.NewGuid().ToString("N")[..5];

    // ---------------- passwords ----------------
    public string EncodePwd(string plain)
    {
        if (string.IsNullOrEmpty(plain)) return "";
        try
        {
            byte[] enc = ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), null, DataProtectionScope.CurrentUser);
            return EncPrefix + Convert.ToBase64String(enc);
        }
        catch
        {
            return plain;
        }
    }

    public string DecodePwd(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return "";
        if (!stored.StartsWith(EncPrefix)) return stored;
        try
        {
            byte[] dec = ProtectedData.Unprotect(Convert.FromBase64String(stored[EncPrefix.Length..]), null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(dec);
        }
        catch
        {
            return "";
        }
    }

    // ---------------- sites ----------------
    public List<Site> SitesForUi() => _data.Sites
        .OrderByDescending(s => s.LastUsed)
        .Select(s => new Site
        {
            Id = s.Id, Name = s.Name, Proto = s.Proto, Host = s.Host, Port = s.Port, User = s.User,
            Pwd = string.IsNullOrEmpty(s.Pwd) ? "" : "********", HasPwd = !string.IsNullOrEmpty(s.Pwd),
            KeyPath = s.KeyPath, KeyPass = s.KeyPass, Dir = s.Dir, VerifyTls = s.VerifyTls, LastUsed = s.LastUsed
        }).ToList();

    public void UpsertSite(Site site)
    {
        if (string.IsNullOrEmpty(site.Host)) throw new InvalidOperationException("Host is required");
        if (string.IsNullOrEmpty(site.Id)) site.Id = NewId();
        site.Name = string.IsNullOrEmpty(site.Name) ? site.Host : site.Name;
        site.LastUsed = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var existing = _data.Sites.FirstOrDefault(s => s.Id == site.Id);
        bool hasNewPwd = !string.IsNullOrEmpty(site.Pwd) && site.Pwd != "********";
        site.Pwd = hasNewPwd ? EncodePwd(site.Pwd!) : existing?.Pwd ?? "";
        site.HasPwd = !string.IsNullOrEmpty(site.Pwd);
        if (existing != null) _data.Sites[_data.Sites.IndexOf(existing)] = site; else _data.Sites.Add(site);
        Save();
    }

    public void DeleteSite(string id)
    {
        if (_data.Sites.RemoveAll(s => s.Id == id) > 0) Save();
    }

    public Site? SiteForConnect(string id)
    {
        var s = _data.Sites.FirstOrDefault(x => x.Id == id);
        if (s == null) return null;
        return new Site
        {
            Id = s.Id, Name = s.Name, Proto = s.Proto, Host = s.Host, Port = s.Port, User = s.User,
            Pwd = DecodePwd(s.Pwd), HasPwd = !string.IsNullOrEmpty(s.Pwd), KeyPath = s.KeyPath,
            KeyPass = s.KeyPass, Dir = s.Dir, VerifyTls = s.VerifyTls, LastUsed = s.LastUsed
        };
    }

    // ---------------- settings ----------------
    public AppSettings GetSettings() => new()
    {
        VerifyTls = _data.Settings.VerifyTls,
        MaxParallel = _data.Settings.MaxParallel,
        SpeedLimit = _data.Settings.SpeedLimit,
        AskOverwrite = _data.Settings.AskOverwrite,
        Resume = _data.Settings.Resume,
        PreserveTimes = _data.Settings.PreserveTimes,
        KeepAlive = _data.Settings.KeepAlive,
        ShowHidden = _data.Settings.ShowHidden,
        SavePasswords = _data.Settings.SavePasswords,
        Theme = _data.Settings.Theme
    };

    public void SetSettings(Action<AppSettings> patch)
    {
        patch(_data.Settings);
        _data.Settings.MaxParallel = Math.Clamp(_data.Settings.MaxParallel, 1, 6);
        _data.Settings.SpeedLimit = Math.Max(0, _data.Settings.SpeedLimit);
        Save();
    }
}
