using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HyperDrive.Core.Assets;

/// <summary>Downloading a file (Helpers/DownloadHelper.py, without its dialog).</summary>
public static class DownloadHelper
{
    const int BlockSize = 4096;

    /// <summary>
    /// Downloads url to filename (only validated, then dropped, when it's null) through a temporary
    /// file, so a failed download never replaces it. progress(done, total) gets the total from
    /// Content-Length, or assumeSize. Returns false when the download fails, is cancelled or
    /// validator rejects the file.
    /// </summary>
    public static async Task<bool> DownloadFileAsync(HttpClient http, string url, string? filename,
        Func<string, bool>? validator = null, long? assumeSize = null, Action<long, long?>? progress = null,
        ILogger? logger = null, CancellationToken cancel = default)
    {
        var log = logger ?? NullLogger.Instance;
        var desc = Path.GetFileName(filename ?? new Uri(url).AbsolutePath);
        var temp = Path.Combine(Path.GetTempPath(), $"{desc}{Guid.NewGuid():N}.tmp");
        try
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancel);
            if ((int)response.StatusCode >= 400)
            {
                log.LogWarning("Failed to download {Desc} [status_code={Status}]: {Body}", desc, (int)response.StatusCode,
                    await response.Content.ReadAsStringAsync(cancel));
                return false;
            }
            var length = response.Content.Headers.ContentLength is > 0 and var l ? l : assumeSize;
            log.LogInformation("Downloading {Desc}...", desc);
            await using (var input = await response.Content.ReadAsStreamAsync(cancel))
            await using (var output = File.Create(temp))
            {
                var buffer = new byte[BlockSize];
                long downloaded = 0;
                int n;
                while ((n = await input.ReadAsync(buffer, cancel)) > 0)
                {
                    downloaded += n;
                    progress?.Invoke(downloaded, length);
                    await output.WriteAsync(buffer.AsMemory(0, n), cancel);
                }
            }
            if (validator is not null)
            {
                log.LogInformation("Validating {Desc}", desc);
                if (!validator(temp)) return false;
            }
            if (filename is not null) File.Move(temp, filename, overwrite: true);
            log.LogInformation("{Desc} download complete.", desc);
            return true;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            log.LogInformation("Download cancelled by callback.");
            return false;
        }
        catch (Exception e)
        {
            log.LogWarning(e, "{Desc} download failure.", desc);
            return false;
        }
        finally
        {
            try { File.Delete(temp); } catch (IOException) { }
        }
    }

    /// <summary>Bytes per second between the first and last (bytes, time) samples.</summary>
    public static double AverageThroughput(IReadOnlyList<(long Bytes, DateTime At)> samples) =>
        samples.Count <= 1 ? 0 : (samples[^1].Bytes - samples[0].Bytes) / (samples[^1].At - samples[0].At).TotalSeconds;

    /// <summary>Bytes as e.g. "1.50 KB".</summary>
    public static string FormatBytes(double n, int decimals = 2)
    {
        foreach (var unit in new[] { "B", "KB", "MB", "GB", "TB" })
        {
            if (n < 1024) return n.ToString("F" + decimals, CultureInfo.InvariantCulture) + " " + unit;
            n /= 1024;
        }
        return n.ToString("F" + decimals, CultureInfo.InvariantCulture) + " PB";
    }
}
