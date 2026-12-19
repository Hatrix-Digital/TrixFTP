using TrixFTP.Models;

namespace TrixFTP.Services;

/// <summary>Local filesystem helpers.</summary>
public static class LocalFs
{
    public static readonly bool IsWin = OperatingSystem.IsWindows();

    public static Task<List<FileItem>> ListDirAsync(string dir)
    {
        return Task.Run(() =>
        {
            var result = new List<FileItem>();
            var di = new DirectoryInfo(dir);
            foreach (var info in di.EnumerateFileSystemInfos())
            {
                try
                {
                    bool isLink = (info.Attributes & FileAttributes.ReparsePoint) != 0;
                    bool isDir = (info.Attributes & FileAttributes.Directory) != 0;
                    long size = 0;
                    long mtime = 0;
                    if (info is FileInfo fi)
                    {
                        size = fi.Length;
                        mtime = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeSeconds();
                    }
                    else if (info is DirectoryInfo d2)
                    {
                        mtime = new DateTimeOffset(d2.LastWriteTimeUtc).ToUnixTimeSeconds();
                    }
                    result.Add(new FileItem
                    {
                        Name = info.Name,
                        IsDir = isDir && !isLink,
                        IsLink = isLink,
                        Size = size,
                        Mtime = mtime
                    });
                }
                catch
                {
                    // inaccessible entry: skip
                }
            }
            return result;
        });
    }

    public static long? StatSize(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists ? fi.Length : null;
        }
        catch { return null; }
    }

    public static (bool Exists, bool IsDir, long Size, long Mtime)? StatPath(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                var d = new DirectoryInfo(path);
                return (true, true, 0, new DateTimeOffset(d.LastWriteTimeUtc).ToUnixTimeSeconds());
            }
            var f = new FileInfo(path);
            if (f.Exists) return (true, false, f.Length, new DateTimeOffset(f.LastWriteTimeUtc).ToUnixTimeSeconds());
        }
        catch { }
        return null;
    }

    public static Task EnsureDirAsync(string path) => Task.Run(() => Directory.CreateDirectory(path));

    public static Task RemoveAsync(string path, bool isDir) => Task.Run(() =>
    {
        if (isDir)
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }
        else
        {
            if (File.Exists(path)) File.Delete(path);
        }
    });

    public static Task RenameAsync(string from, string to) => Task.Run(() => { if (Directory.Exists(from)) Directory.Move(from, to); else File.Move(from, to); });

    public static Task TouchAsync(string path) => Task.Run(() => { using var fs = File.Open(path, FileMode.Append, FileAccess.Write); });

    public static Task SetTimesAsync(string path, long mtime)
    {
        return Task.Run(() =>
        {
            try
            {
                var dt = DateTimeOffset.FromUnixTimeSeconds(mtime).UtcDateTime;
                if (File.Exists(path)) File.SetLastWriteTimeUtc(path, dt);
                else if (Directory.Exists(path)) Directory.SetLastWriteTimeUtc(path, dt);
            }
            catch { }
        });
    }

    public static Task CopyAsync(string[] srcs, string dstDir) => Task.Run(() =>
    {
        foreach (var src in srcs)
        {
            string name = Path.GetFileName(src.TrimEnd('\\', '/'));
            string dst = Path.Combine(dstDir, name);
            if (Directory.Exists(src))
            {
                CopyDir(src, dst);
            }
            else if (File.Exists(src))
            {
                File.Copy(src, dst, false);
            }
        }
    });

    private static void CopyDir(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.GetFiles(src))
            File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), false);
        foreach (var d in Directory.GetDirectories(src))
            CopyDir(d, Path.Combine(dst, Path.GetFileName(d)));
    }

    public static List<DriveInfoItem> ListDrives()
    {
        var list = new List<DriveInfoItem>();
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (!d.IsReady) continue;
                    string label = string.IsNullOrWhiteSpace(d.VolumeLabel) ? d.Name : $"{d.Name}  {d.VolumeLabel}";
                    list.Add(new DriveInfoItem { Label = label, Path = d.Name });
                }
                catch { }
            }
        }
        catch { }
        return list;
    }

    public static string Join(string dir, string name)
    {
        if (string.IsNullOrEmpty(dir)) return name;
        return Path.Combine(dir, name);
    }

    public static string Parent(string path)
    {
        if (string.IsNullOrEmpty(path)) return path;
        string p = path.TrimEnd('\\', '/');
        if (p.Length == 0) return path[..1];
        if (p.Length == 2 && p[1] == ':') return p + "\\";
        int i = Math.Max(p.LastIndexOf('\\'), p.LastIndexOf('/'));
        if (i < 0) return "";
        if (i == 0) return p[..1];
        if (i == 2 && p[1] == ':') return p[..3];
        return p[..i];
    }
}
