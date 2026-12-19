using System.Globalization;
using TrixFTP.Models;

namespace TrixFTP.Models;

public static class Fmt
{
    public static string Size(long n)
    {
        if (n < 1024) return n + " B";
        string[] u = { "KB", "MB", "GB", "TB" };
        double v = n;
        int i = -1;
        while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
        return (i == 0 ? Math.Round(v).ToString("0", CultureInfo.InvariantCulture) : v.ToString("0.0", CultureInfo.InvariantCulture)) + " " + u[i];
    }

    public static string Time(double sec)
    {
        if (double.IsNaN(sec) || double.IsInfinity(sec) || sec < 0) return "--:--";
        long s = (long)Math.Round(sec);
        if (s < 60) return s + " s";
        long m = s / 60, r = s % 60;
        if (m < 60) return m + ":" + r.ToString("00");
        long h = m / 60;
        return h + ":" + (m % 60).ToString("00") + ":" + r.ToString("00");
    }

    public static string Date(long epochSec)
    {
        if (epochSec <= 0) return "";
        var d = DateTimeOffset.FromUnixTimeSeconds(epochSec).LocalDateTime;
        return d.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    }

    public static string Kind(FileItem it)
    {
        if (it.IsLink) return "Link" + (string.IsNullOrEmpty(it.Target) ? "" : " \u2192 " + it.Target);
        if (it.IsDir) return "Folder";
        int dot = it.Name.LastIndexOf('.');
        if (dot > 0 && dot < it.Name.Length - 1) return it.Name[(dot + 1)..].ToUpperInvariant() + " file";
        return "File";
    }

    public static string Glyph(FileItem it)
    {
        if (it.IsLink) return "\uE71B";
        if (it.IsDir) return "\uE8B7";
        string ext = it.Name.Contains('.') ? it.Name[(it.Name.LastIndexOf('.') + 1)..].ToLowerInvariant() : "";
        return ext switch
        {
            "zip" or "rar" or "7z" or "tar" or "gz" or "bz2" or "xz" => "\uE7B8",
            "png" or "jpg" or "jpeg" or "gif" or "webp" or "bmp" or "svg" or "ico" => "\uE91B",
            "mp3" or "wav" or "flac" or "ogg" or "m4a" => "\uE8D6",
            "mp4" or "mkv" or "avi" or "mov" or "webm" => "\uE714",
            "exe" or "msi" or "apk" or "deb" or "rpm" => "\uE7B8",
            _ => "\uE7C3"
        };
    }
}
