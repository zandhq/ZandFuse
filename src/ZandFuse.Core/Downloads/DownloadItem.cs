using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ZandFuse.Core.Downloads;

public enum DownloadState { Queued, Connecting, Downloading, WaitingForInternet, Verifying, Paused, Completed, Failed }

/// <summary>One entry of the download list. The persisted part survives restarts and crashes.</summary>
public sealed class DownloadItem
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public required string Url { get; init; }
    /// <summary>Extra request headers from the browser. Kept encrypted on disk because they can hold sign-in cookies.</summary>
    [JsonIgnore] public Dictionary<string, string> Headers { get; set; } = [];
    public string? ProtectedHeaders { get => Secret.Protect(Headers); set => Headers = Secret.Unprotect(value); }

    public required string FileName { get; set; }
    public required string Folder { get; set; }
    public long? Size { get; set; }
    public string? ETag { get; set; }
    public DateTimeOffset? LastModified { get; set; }
    public bool Probed { get; set; }
    public bool Resumable { get; set; }
    /// <summary>Byte ranges still to fetch, as [from, to) pairs. Null until the first byte arrives.</summary>
    public List<long[]>? Missing { get; set; }
    public long Downloaded { get; set; }

    public DownloadState State { get; set; }
    public string? Error { get; set; }
    /// <summary>Null = every connection that is switched on.</summary>
    public List<string>? LinkIds { get; set; }
    public int? ConnectionsPerLink { get; set; }
    public long SpeedLimit { get; set; }
    public string? ExpectedSha256 { get; set; }
    public string? Sha256 { get; set; }
    public DateTimeOffset Added { get; init; } = DateTimeOffset.Now;
    public DateTimeOffset? Finished { get; set; }
    /// <summary>Shared by downloads that were added together.</summary>
    public string? Batch { get; init; }
    /// <summary>The name came from the link alone; the server may know a better one.</summary>
    public bool NameIsGuess { get; set; }
    public string? SortBelow { get; init; }
    /// <summary>Link id → bytes it contributed.</summary>
    public Dictionary<string, long> LinkBytes { get; set; } = [];
    public Dictionary<string, string> LinkNames { get; set; } = [];

    [JsonIgnore] public string FinalPath => Path.Combine(Folder, FileName);
    [JsonIgnore] public string PartPath => Path.Combine(Folder, $"{FileName}.{Id[..6]}.zdpart");
    [JsonIgnore] public double Speed { get; internal set; }
    [JsonIgnore] public Dictionary<string, double> LinkSpeeds { get; internal set; } = [];
    [JsonIgnore] public Dictionary<string, int> LinkConnections { get; internal set; } = [];
    [JsonIgnore] public Dictionary<string, string> LinkNotes { get; internal set; } = [];
    /// <summary>For the progress map: which link filled each slice of the file (0 = not yet, n = LinkSlots[n-1]).</summary>
    [JsonIgnore] public byte[] Map { get; } = new byte[300];
    [JsonIgnore] public List<string> LinkSlots { get; } = [];

    [JsonIgnore] public bool IsActive => State is DownloadState.Connecting or DownloadState.Downloading or DownloadState.WaitingForInternet or DownloadState.Verifying;
    [JsonIgnore] public double Progress => Size is > 0 ? Math.Clamp((double)Downloaded / Size.Value, 0, 1) : State == DownloadState.Completed ? 1 : 0;
    [JsonIgnore] public TimeSpan? Remaining => Size is { } s && Speed > 1 && State == DownloadState.Downloading ? TimeSpan.FromSeconds(Math.Min((s - Downloaded) / Speed, 8_640_000)) : null;
}

public sealed record DownloadSettings
{
    public string Folder { get; init; } = DefaultFolder;
    public bool SortIntoFolders { get; init; } = true;
    public int MaxActive { get; init; } = 3;
    public int ConnectionsPerLink { get; init; } = 8;
    /// <summary>Bytes per second across all downloads. 0 = unlimited.</summary>
    public long SpeedLimit { get; init; }
    public bool UseSchedule { get; init; }
    public TimeSpan ScheduleFrom { get; init; } = new(1, 0, 0);
    public TimeSpan ScheduleTo { get; init; } = new(7, 0, 0);

    [JsonIgnore] public static string DefaultFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    public bool ScheduleOpen(TimeSpan now) => !UseSchedule || ScheduleFrom == ScheduleTo || (ScheduleFrom < ScheduleTo ? now >= ScheduleFrom && now < ScheduleTo : now >= ScheduleFrom || now < ScheduleTo);
}

public static partial class FileNames
{
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
        { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };

    private static readonly Dictionary<string, string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["application/zip"] = ".zip", ["application/x-zip-compressed"] = ".zip", ["application/pdf"] = ".pdf", ["application/x-7z-compressed"] = ".7z",
        ["application/vnd.rar"] = ".rar", ["application/gzip"] = ".gz", ["application/x-msdownload"] = ".exe", ["application/x-msi"] = ".msi",
        ["application/json"] = ".json", ["text/plain"] = ".txt", ["text/html"] = ".html", ["text/csv"] = ".csv", ["video/mp4"] = ".mp4", ["video/webm"] = ".webm",
        ["video/x-matroska"] = ".mkv", ["audio/mpeg"] = ".mp3", ["audio/mp4"] = ".m4a", ["audio/flac"] = ".flac", ["image/jpeg"] = ".jpg", ["image/png"] = ".png",
        ["image/gif"] = ".gif", ["image/webp"] = ".webp",
    };

    [GeneratedRegex("filename\\s*=\\s*\"?(?<n>[^\";]+)", RegexOptions.IgnoreCase)]
    private static partial Regex LooseName();

    /// <summary>A safe local name. Whatever the server says, the result can never point outside the folder.</summary>
    public static string From(HttpContentHeaders? headers, Uri final, Uri original)
    {
        string? name = null;
        if (headers is not null)
        {
            var d = headers.ContentDisposition;
            name = d?.FileNameStar ?? d?.FileName;
            if (name is null && headers.TryGetValues("Content-Disposition", out var raw)) name = LooseName().Match(string.Join(';', raw)) is { Success: true } m ? m.Groups["n"].Value : null;
            name = name?.Trim('"', ' ');
            if (name is not null && name.Any(c => c is >= '\u0080' and <= '\u00FF') && name.All(c => c <= '\u00FF'))
            {
                // Servers often send raw UTF-8 here; undo the Latin-1 reading.
                try { name = new UTF8Encoding(false, true).GetString(Encoding.Latin1.GetBytes(name)); } catch (DecoderFallbackException) { }
            }
        }
        if (string.IsNullOrWhiteSpace(name)) name = LastPart(final);
        if (string.IsNullOrWhiteSpace(name) || !name.Contains('.')) { var alternative = LastPart(original); if (alternative.Contains('.') || string.IsNullOrWhiteSpace(name)) name = alternative; }
        name = Clean(name);
        if (!Path.HasExtension(name) && headers?.ContentType?.MediaType is { } type && Extensions.TryGetValue(type, out var ext)) name += ext;
        return name;
    }

    private static string LastPart(Uri u) => Uri.UnescapeDataString(u.AbsolutePath.TrimEnd('/').Split('/')[^1]);

    public static string Clean(string name)
    {
        name = name.Replace('\\', '/').Split('/')[^1];
        var b = new StringBuilder(name.Length);
        // Also drops direction-override characters, which can disguise "exe.pdf" tricks.
        foreach (char c in name) if (c >= ' ' && !"<>:\"|?*".Contains(c) && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format) b.Append(c);
        name = b.ToString().Trim().TrimEnd('.', ' ');
        if (name.Length > 150) { string ext = Path.GetExtension(name); if (ext.Length > 12) ext = ""; name = name[..(150 - ext.Length)].TrimEnd() + ext; }
        if (name.Length == 0 || name.All(c => c == '.')) name = "download";
        if (Reserved.Contains(name.Split('.')[0])) name = "_" + name;
        return name;
    }

    /// <summary>"movie.mp4" → "movie (2).mp4" when the first is taken.</summary>
    public static string Unique(string folder, string name, Func<string, bool>? taken = null)
    {
        bool Taken(string n) => File.Exists(Path.Combine(folder, n)) || (taken?.Invoke(n) ?? false);
        if (!Taken(name)) return name;
        string ext = Path.GetExtension(name), stem = Path.GetFileNameWithoutExtension(name);
        for (int i = 2; ; i++) if (!Taken($"{stem} ({i}){ext}")) return $"{stem} ({i}){ext}";
    }

    public static string Category(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".mp4" or ".mkv" or ".avi" or ".mov" or ".webm" or ".wmv" or ".m4v" or ".ts" => "Video",
        ".mp3" or ".flac" or ".wav" or ".m4a" or ".aac" or ".ogg" or ".opus" or ".wma" => "Music",
        ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".bmp" or ".svg" or ".heic" or ".avif" => "Pictures",
        ".pdf" or ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx" or ".txt" or ".epub" or ".csv" or ".odt" => "Documents",
        ".exe" or ".msi" or ".msix" or ".appx" or ".apk" or ".msixbundle" => "Programs",
        ".zip" or ".rar" or ".7z" or ".tar" or ".gz" or ".xz" or ".zst" or ".bz2" or ".iso" or ".img" => "Archives",
        _ => "Other",
    };
}

/// <summary>Encrypts small secrets for the current Windows user (DPAPI).</summary>
internal static unsafe partial class Secret
{
    [StructLayout(LayoutKind.Sequential)] private struct Blob { public int Size; public byte* Data; }
    [LibraryImport("crypt32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool CryptProtectData(Blob* input, nint description, nint entropy, nint reserved, nint prompt, uint flags, Blob* output);
    [LibraryImport("crypt32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool CryptUnprotectData(Blob* input, nint description, nint entropy, nint reserved, nint prompt, uint flags, Blob* output);
    [LibraryImport("kernel32.dll")] private static partial nint LocalFree(nint p);

    public static string? Protect(Dictionary<string, string> headers)
    {
        if (headers.Count == 0) return null;
        byte[]? result = Run(JsonSerializer.SerializeToUtf8Bytes(headers), true);
        return result is null ? null : Convert.ToBase64String(result);
    }

    public static Dictionary<string, string> Unprotect(string? text)
    {
        if (string.IsNullOrEmpty(text)) return [];
        try { return Run(Convert.FromBase64String(text), false) is { } plain ? JsonSerializer.Deserialize<Dictionary<string, string>>(plain) ?? [] : []; }
        catch (Exception e) when (e is FormatException or JsonException) { return []; }
    }

    private static byte[]? Run(byte[] data, bool protect)
    {
        fixed (byte* p = data)
        {
            Blob input = new() { Size = data.Length, Data = p }, output = default;
            bool ok = protect ? CryptProtectData(&input, 0, 0, 0, 0, 1, &output) : CryptUnprotectData(&input, 0, 0, 0, 0, 1, &output);
            if (!ok) return null;
            byte[] result = new Span<byte>(output.Data, output.Size).ToArray();
            LocalFree((nint)output.Data);
            return result;
        }
    }
}
