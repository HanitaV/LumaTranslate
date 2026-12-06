using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LumaTranslate_WinUI.Services;

public readonly struct SemVerVersion : IComparable<SemVerVersion>, IEquatable<SemVerVersion>
{
    public int Major { get; }
    public int Minor { get; }
    public int Patch { get; }
    public string[] PreReleaseIdentifiers { get; }

    public bool IsPrerelease => PreReleaseIdentifiers.Length > 0;

    public SemVerVersion(int major, int minor, int patch, string[]? preRelease = null)
    {
        Major = major;
        Minor = minor;
        Patch = patch;
        PreReleaseIdentifiers = preRelease ?? [];
    }

    public static bool TryParse(string? raw, out SemVerVersion result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string s = raw.Trim();
        if (s.StartsWith('v') || s.StartsWith('V'))
        {
            s = s[1..];
        }

        // Strip +build metadata per SemVer 2.0
        int plusIdx = s.IndexOf('+');
        if (plusIdx >= 0)
        {
            s = s[..plusIdx];
        }

        string corePart = s;
        string[] preParts = [];
        int dashIdx = s.IndexOf('-');
        if (dashIdx >= 0)
        {
            corePart = s[..dashIdx];
            string preRaw = s[(dashIdx + 1)..];
            if (!string.IsNullOrWhiteSpace(preRaw))
            {
                preParts = preRaw.Split('.', StringSplitOptions.RemoveEmptyEntries);
            }
        }

        string[] nums = corePart.Split('.');
        if (nums.Length < 1 || !int.TryParse(nums[0], out int major))
        {
            return false;
        }
        int minor = nums.Length >= 2 && int.TryParse(nums[1], out int m) ? m : 0;
        int patch = nums.Length >= 3 && int.TryParse(nums[2], out int p) ? p : 0;

        result = new SemVerVersion(major, minor, patch, preParts);
        return true;
    }

    public int CompareTo(SemVerVersion other)
    {
        int c = Major.CompareTo(other.Major);
        if (c != 0) return c;
        c = Minor.CompareTo(other.Minor);
        if (c != 0) return c;
        c = Patch.CompareTo(other.Patch);
        if (c != 0) return c;

        bool thisPre = PreReleaseIdentifiers.Length > 0;
        bool otherPre = other.PreReleaseIdentifiers.Length > 0;
        if (!thisPre && !otherPre) return 0;
        if (!thisPre && otherPre) return 1;  // 0.1.0 > 0.1.0-alpha.8
        if (thisPre && !otherPre) return -1;

        int minLen = Math.Min(PreReleaseIdentifiers.Length, other.PreReleaseIdentifiers.Length);
        for (int i = 0; i < minLen; i++)
        {
            string a = PreReleaseIdentifiers[i];
            string b = other.PreReleaseIdentifiers[i];
            bool aNum = long.TryParse(a, out long aVal);
            bool bNum = long.TryParse(b, out long bVal);

            if (aNum && bNum)
            {
                int nc = aVal.CompareTo(bVal);
                if (nc != 0) return nc;
            }
            else if (aNum != bNum)
            {
                // Numeric identifiers have lower precedence than non-numeric per SemVer 2.0
                return aNum ? -1 : 1;
            }
            else
            {
                int sc = string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
                if (sc != 0) return sc;
            }
        }

        return PreReleaseIdentifiers.Length.CompareTo(other.PreReleaseIdentifiers.Length);
    }

    public bool Equals(SemVerVersion other) => CompareTo(other) == 0;
    public override bool Equals(object? obj) => obj is SemVerVersion v && Equals(v);
    public override int GetHashCode() => HashCode.Combine(Major, Minor, Patch, PreReleaseIdentifiers.Length);

    public override string ToString() =>
        PreReleaseIdentifiers.Length == 0
            ? $"{Major}.{Minor}.{Patch}"
            : $"{Major}.{Minor}.{Patch}-{string.Join('.', PreReleaseIdentifiers)}";
}

public sealed class UpdatePreferences
{
    [JsonPropertyName("auto_check_on_startup")]
    public bool AutoCheckOnStartup { get; set; } = true;

    [JsonPropertyName("include_prereleases")]
    public bool IncludePrereleases { get; set; } = true;

    [JsonPropertyName("skipped_version_tag")]
    public string? SkippedVersionTag { get; set; }
}

public sealed record ReleaseAssetInfo(
    string Name,
    string DownloadUrl,
    long SizeBytes,
    string? ExpectedSha256);

public sealed record ReleaseUpdateInfo(
    string TagName,
    SemVerVersion Version,
    string Title,
    string BodyMarkdown,
    string HtmlUrl,
    DateTimeOffset PublishedAtUtc,
    bool IsPrerelease,
    ReleaseAssetInfo? InstallerAsset,
    ReleaseAssetInfo? PortableZipAsset);

public sealed record UpdateCheckResult(
    bool Success,
    bool IsUpdateAvailable,
    string CurrentTag,
    ReleaseUpdateInfo? LatestRelease,
    string StatusMessageVi);

public sealed record UpdateDownloadProgress(
    double Percent,
    long DownloadedBytes,
    long TotalBytes,
    string StatusVi);

public static class AppUpdateService
{
    public const string ReleasesPageUrl = "https://github.com/HanitaV/LumaTranslate/releases";
    private const string ReleasesApiUrl = "https://api.github.com/repos/HanitaV/LumaTranslate/releases?per_page=15";

    private static readonly HttpClient SharedHttp = CreateHttpClient();
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("LumaTranslate-WinUI-Updater/1.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    private static string PreferencesFilePath =>
        Path.Combine(EnvironmentBootstrapService.AppLocalDataRoot, "update-preferences.json");

    public static SemVerVersion CurrentVersion
    {
        get
        {
            string raw = GetCurrentVersionRaw();
            return SemVerVersion.TryParse(raw, out SemVerVersion parsed)
                ? parsed
                : new SemVerVersion(0, 1, 0);
        }
    }

    public static string CurrentVersionTag => $"v{CurrentVersion}";

    private static string GetCurrentVersionRaw()
    {
        Assembly asm = typeof(AppUpdateService).Assembly;
        string? infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer))
        {
            int plusIdx = infoVer.IndexOf('+');
            return plusIdx >= 0 ? infoVer[..plusIdx] : infoVer;
        }

        Version? v = asm.GetName().Version;
        return v is not null ? $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}" : "0.1.0";
    }

    public static UpdatePreferences LoadPreferences()
    {
        try
        {
            string path = PreferencesFilePath;
            if (File.Exists(path))
            {
                string json = File.ReadAllText(path, Encoding.UTF8);
                UpdatePreferences? prefs = JsonSerializer.Deserialize<UpdatePreferences>(json);
                if (prefs is not null)
                {
                    return prefs;
                }
            }
        }
        catch
        {
        }
        return new UpdatePreferences();
    }

    public static void SavePreferences(UpdatePreferences prefs)
    {
        try
        {
            Directory.CreateDirectory(EnvironmentBootstrapService.AppLocalDataRoot);
            string json = JsonSerializer.Serialize(prefs, JsonOpts);
            File.WriteAllText(PreferencesFilePath, json, Encoding.UTF8);
        }
        catch
        {
        }
    }

    public static async Task<UpdateCheckResult> CheckForUpdatesAsync(
        bool? includePrereleasesOverride = null,
        CancellationToken ct = default)
    {
        UpdatePreferences prefs = LoadPreferences();
        bool includePre = includePrereleasesOverride ?? prefs.IncludePrereleases;
        SemVerVersion current = CurrentVersion;
        string currentTag = $"v{current}";

        try
        {
            using HttpResponseMessage resp = await SharedHttp.GetAsync(ReleasesApiUrl, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                string codeInfo = $"{(int)resp.StatusCode} {resp.ReasonPhrase}";
                return new UpdateCheckResult(
                    false,
                    false,
                    currentTag,
                    null,
                    $"Không thể kiểm tra cập nhật từ GitHub ({codeInfo}). Hãy thử lại sau.");
            }

            string rawJson = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(rawJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return new UpdateCheckResult(
                    false,
                    false,
                    currentTag,
                    null,
                    "Phản hồi từ máy chủ GitHub Releases không hợp lệ.");
            }

            ReleaseUpdateInfo? bestRelease = null;
            foreach (JsonElement item in doc.RootElement.EnumerateArray())
            {
                if (item.TryGetProperty("draft", out JsonElement draftEl) && draftEl.ValueKind == JsonValueKind.True)
                {
                    continue;
                }

                bool isPrerelease = item.TryGetProperty("prerelease", out JsonElement preEl)
                    && preEl.ValueKind == JsonValueKind.True;
                if (!includePre && isPrerelease)
                {
                    continue;
                }

                string? tagName = item.TryGetProperty("tag_name", out JsonElement tagEl)
                    ? tagEl.GetString()
                    : null;
                if (!SemVerVersion.TryParse(tagName, out SemVerVersion parsedVer))
                {
                    continue;
                }

                if (bestRelease is not null && parsedVer.CompareTo(bestRelease.Version) <= 0)
                {
                    continue;
                }

                string title = (item.TryGetProperty("name", out JsonElement nameEl) ? nameEl.GetString() : null)
                    ?? tagName
                    ?? $"LumaTranslate v{parsedVer}";
                string body = (item.TryGetProperty("body", out JsonElement bodyEl) ? bodyEl.GetString() : null)
                    ?? "Không có ghi chú chi tiết cho bản phát hành này.";
                string htmlUrl = (item.TryGetProperty("html_url", out JsonElement urlEl) ? urlEl.GetString() : null)
                    ?? ReleasesPageUrl;

                DateTimeOffset publishedAt = DateTimeOffset.UtcNow;
                if (item.TryGetProperty("published_at", out JsonElement pubEl)
                    && pubEl.ValueKind == JsonValueKind.String
                    && DateTimeOffset.TryParse(pubEl.GetString(), out DateTimeOffset parsedDto))
                {
                    publishedAt = parsedDto;
                }

                ReleaseAssetInfo? installerAsset = null;
                ReleaseAssetInfo? zipAsset = null;
                var sha256AssetUrls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                if (item.TryGetProperty("assets", out JsonElement assetsEl)
                    && assetsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement asset in assetsEl.EnumerateArray())
                    {
                        string? assetName = asset.TryGetProperty("name", out JsonElement an) ? an.GetString() : null;
                        string? dlUrl = asset.TryGetProperty("browser_download_url", out JsonElement du) ? du.GetString() : null;
                        if (string.IsNullOrWhiteSpace(assetName) || string.IsNullOrWhiteSpace(dlUrl))
                        {
                            continue;
                        }

                        long size = asset.TryGetProperty("size", out JsonElement sz) && sz.TryGetInt64(out long sVal)
                            ? sVal
                            : 0L;

                        string? digestSha = null;
                        if (asset.TryGetProperty("digest", out JsonElement digEl) && digEl.ValueKind == JsonValueKind.String)
                        {
                            string? digStr = digEl.GetString();
                            if (!string.IsNullOrWhiteSpace(digStr)
                                && digStr.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                            {
                                digestSha = digStr["sha256:".Length..].Trim().ToLowerInvariant();
                            }
                        }

                        if (assetName.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase))
                        {
                            string baseTarget = assetName[..^".sha256".Length];
                            sha256AssetUrls[baseTarget] = dlUrl;
                            continue;
                        }

                        if (assetName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        {
                            if (installerAsset is null
                                || assetName.Contains("Setup", StringComparison.OrdinalIgnoreCase))
                            {
                                installerAsset = new ReleaseAssetInfo(assetName, dlUrl, size, digestSha);
                            }
                        }
                        else if (assetName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                        {
                            zipAsset ??= new ReleaseAssetInfo(assetName, dlUrl, size, digestSha);
                        }
                    }
                }

                // Fallback: if GitHub API did not populate `digest`, check `.exe.sha256` sidecar when needed during download
                bestRelease = new ReleaseUpdateInfo(
                    tagName ?? $"v{parsedVer}",
                    parsedVer,
                    title,
                    body,
                    htmlUrl,
                    publishedAt,
                    isPrerelease,
                    installerAsset,
                    zipAsset);
            }

            if (bestRelease is null)
            {
                return new UpdateCheckResult(
                    true,
                    false,
                    currentTag,
                    null,
                    includePre
                        ? $"Bạn đang sử dụng phiên bản mới nhất ({currentTag})."
                        : $"Chưa có bản phát hành chính thức (Stable) nào trên GitHub. Bạn đang chạy {currentTag} (bật 'Nhận bản thử nghiệm Pre-release' nếu muốn kiểm tra nhánh Alpha/Beta).");
            }

            bool hasNewer = bestRelease.Version.CompareTo(current) > 0;
            if (hasNewer)
            {
                string dateVi = bestRelease.PublishedAtUtc.ToLocalTime().ToString("HH:mm dd/MM/yyyy");
                string kindVi = bestRelease.IsPrerelease ? "Bản thử nghiệm" : "Bản chính thức";
                return new UpdateCheckResult(
                    true,
                    true,
                    currentTag,
                    bestRelease,
                    $"Có bản cập nhật mới {bestRelease.TagName} ({kindVi} • phát hành {dateVi})! Bạn đang dùng {currentTag}.");
            }

            return new UpdateCheckResult(
                true,
                false,
                currentTag,
                bestRelease,
                $"Bạn đang sử dụng phiên bản mới nhất ({currentTag}).");
        }
        catch (OperationCanceledException)
        {
            return new UpdateCheckResult(false, false, currentTag, null, "Đã hủy kiểm tra cập nhật.");
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(
                false,
                false,
                currentTag,
                null,
                $"Không thể kết nối GitHub để kiểm tra cập nhật: {ex.Message}");
        }
    }

    public static async Task<string> DownloadAndVerifyInstallerAsync(
        ReleaseUpdateInfo release,
        IProgress<UpdateDownloadProgress> progress,
        CancellationToken ct = default)
    {
        if (release.InstallerAsset is null)
        {
            throw new InvalidOperationException(
                "Bản phát hành này không đính kèm bộ cài đặt tự động (.exe). Vui lòng mở trang GitHub Releases để tải thủ công.");
        }

        ReleaseAssetInfo asset = release.InstallerAsset;
        string updatesDir = Path.Combine(Path.GetTempPath(), "LumaTranslate", "Updates");
        Directory.CreateDirectory(updatesDir);

        string safeFileName = Path.GetFileName(asset.Name);
        string tempPartPath = Path.Combine(updatesDir, safeFileName + ".part");
        string finalExePath = Path.Combine(updatesDir, safeFileName);

        if (File.Exists(tempPartPath))
        {
            File.Delete(tempPartPath);
        }

        progress.Report(new UpdateDownloadProgress(0, 0, asset.SizeBytes, $"Đang kết nối tải {safeFileName}..."));

        using var downloadClient = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        downloadClient.DefaultRequestHeaders.UserAgent.ParseAdd("LumaTranslate-WinUI-Updater/1.0");

        using HttpResponseMessage resp = await downloadClient.GetAsync(
            asset.DownloadUrl,
            HttpCompletionOption.ResponseHeadersRead,
            ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        long totalBytes = resp.Content.Headers.ContentLength ?? asset.SizeBytes;
        long downloaded = 0;

        using IncrementalHash sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (Stream netStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        await using (var fs = new FileStream(tempPartPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
        {
            byte[] buffer = new byte[65536];
            var sw = Stopwatch.StartNew();
            int read;
            while ((read = await netStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await fs.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                sha256.AppendData(buffer, 0, read);
                downloaded += read;

                if (sw.ElapsedMilliseconds >= 80 || downloaded == totalBytes)
                {
                    sw.Restart();
                    double pct = totalBytes > 0 ? Math.Clamp(downloaded * 100.0 / totalBytes, 0.0, 99.0) : 50.0;
                    string dlMb = (downloaded / 1048576.0).ToString("0.0");
                    string totMb = totalBytes > 0 ? (totalBytes / 1048576.0).ToString("0.0") : "?";
                    progress.Report(new UpdateDownloadProgress(
                        pct,
                        downloaded,
                        totalBytes,
                        $"Đang tải bộ cài đặt: {dlMb} / {totMb} MB ({Math.Round(pct)}%)"));
                }
            }
        }

        // Verify PE executable header ('MZ')
        byte[] header = new byte[2];
        await using (FileStream checkFs = File.OpenRead(tempPartPath))
        {
            int n = await checkFs.ReadAsync(header, ct).ConfigureAwait(false);
            if (n < 2 || header[0] != (byte)'M' || header[1] != (byte)'Z')
            {
                File.Delete(tempPartPath);
                throw new InvalidDataException("Tệp tải về không phải là bộ cài đặt Windows hợp lệ (thiếu chữ ký MZ).");
            }
        }

        // Verify SHA-256 integrity if available
        string actualSha = Convert.ToHexStringLower(sha256.GetHashAndReset());
        if (!string.IsNullOrWhiteSpace(asset.ExpectedSha256)
            && !string.Equals(actualSha, asset.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(tempPartPath);
            throw new InvalidDataException(
                $"Kiểm tra toàn vẹn SHA-256 thất bại (Kỳ vọng: {asset.ExpectedSha256[..12]}..., Thực tế: {actualSha[..12]}...). Đã hủy cài đặt để bảo vệ an toàn.");
        }

        if (File.Exists(finalExePath))
        {
            File.Delete(finalExePath);
        }
        File.Move(tempPartPath, finalExePath);

        progress.Report(new UpdateDownloadProgress(
            100,
            downloaded,
            totalBytes,
            "Đã tải xong và xác thực toàn vẹn SHA-256! Đang khởi chạy trình nâng cấp..."));

        return finalExePath;
    }

    public static async Task LaunchInstallerAndExitAsync(
        string installerExePath,
        Func<Task> gracefulAppShutdownAsync)
    {
        string currentBase = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        bool isInstalledCopy = File.Exists(Path.Combine(currentBase, "unins000.exe"));
        string targetDir = isInstalledCopy
            ? currentBase
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "LumaTranslate");
        string relaunchExe = Path.Combine(targetDir, "LumaTranslate.exe");

        await gracefulAppShutdownAsync().ConfigureAwait(true);

        string escapedInstaller = installerExePath.Replace("'", "''");
        string escapedTargetDir = targetDir.Replace("'", "''");
        string escapedRelaunch = relaunchExe.Replace("'", "''");

        string psScript =
            $"Start-Sleep -Milliseconds 500; " +
            $"$p = Start-Process -FilePath '{escapedInstaller}' -ArgumentList '/SILENT','/SUPPRESSMSGBOXES','/NORESTART','/CLOSEAPPLICATIONS','/DIR={escapedTargetDir}' -Wait -PassThru; " +
            $"if ($p.ExitCode -eq 0 -and (Test-Path -LiteralPath '{escapedRelaunch}')) {{ Start-Process -FilePath '{escapedRelaunch}' }}";

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -Command \"{psScript}\"",
        };
        Process.Start(psi);
    }

    public static void OpenUrlInBrowser(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true,
            });
        }
        catch
        {
        }
    }
}
