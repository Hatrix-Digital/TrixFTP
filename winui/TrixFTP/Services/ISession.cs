using TrixFTP.Models;

namespace TrixFTP.Services;

/// <summary>Common contract for FTP/FTPS and SFTP sessions.</summary>
public interface ISession : IDisposable
{
    string Id { get; }
    string Type { get; }
    ConnectConfig Cfg { get; }
    bool IsConn { get; }

    Task<string> InitAsync();
    Task CloseAsync();
    Task<List<FileItem>> ListAsync(string path);
    Task<(bool Exists, bool IsDir, long Size, long Mtime)?> StatAsync(string path);
    Task<string> GetwdAsync();
    Task MkdirpAsync(string path);
    Task RemoveAsync(string path, bool isDir);
    Task RenameAsync(string from, string to);
    Task<string> ChmodAsync(string path, string mode);
    Task CreateEmptyAsync(string path);
    Task SetTimesAsync(string path, long mtimeSec);
    Task<string> ExecLineAsync(string cmd);
    Task<ITransferHandle> TransferAsync(TransferSpec spec);
}

public static class RemotePath
{
    public static string Join(string baseDir, string name)
    {
        string b = (baseDir ?? "/").Replace('\\', '/');
        return b.TrimEnd('/') + "/" + name.TrimStart('/');
    }

    public static string Parent(string path)
    {
        string p = (path ?? "/").Replace('\\', '/').TrimEnd('/');
        if (p.Length == 0) return "/";
        int i = p.LastIndexOf('/');
        return i <= 0 ? "/" : p[..i];
    }

    public static string Normalize(string path)
    {
        string p = "/" + (path ?? "").Replace('\\', '/').Trim('/');
        while (p.Contains("//")) p = p.Replace("//", "/");
        return p.Length == 0 ? "/" : p;
    }

    public static string BaseName(string path)
    {
        string p = (path ?? "").TrimEnd('/', '\\');
        int i = p.LastIndexOfAny(new[] { '/', '\\' });
        return i < 0 ? p : p[(i + 1)..];
    }
}

/// <summary>Shared copy loop with progress reporting and optional throttling.</summary>
public static class StreamCopy
{
    public static async Task CopyAsync(Stream input, Stream output, long baseBytes, long throttleBytes, Action<long> onProgress, CancellationToken ct)
    {
        byte[] buffer = new byte[81920];
        long total = 0;
        long startTicks = Environment.TickCount64;
        int read;
        while ((read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            total += read;
            onProgress(baseBytes + total);
            if (throttleBytes > 0)
            {
                double expectedSec = total / (double)throttleBytes;
                double elapsedSec = (Environment.TickCount64 - startTicks) / 1000.0;
                if (expectedSec > elapsedSec)
                {
                    int delay = (int)Math.Min(1000, (expectedSec - elapsedSec) * 1000);
                    if (delay > 0) await Task.Delay(delay, ct).ConfigureAwait(false);
                }
            }
        }
    }
}
