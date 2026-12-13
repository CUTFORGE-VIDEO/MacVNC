using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MacVNC.Platform;

public sealed record UpdateManifest(
    string Version,
    int Build,
    string Url,
    string Sha256,
    string ReleaseUrl,
    string Notes);

public sealed record UpdateCheckResult(
    bool UpdateAvailable,
    string CurrentVersion,
    UpdateManifest Manifest);

public sealed record UpdateProgress(
    string Stage,
    double? Percent);

/// <summary>
/// Zero-dependency 1-click auto-updater for MacVNC (Windows 11 client).
/// Checks latest.json on GitHub, verifies strict HTTPS host allowlist + SHA-256 + Zip-Slip safety,
/// then atomically replaces MacVNC.exe and relaunches.
/// </summary>
public static class AppUpdater
{
    public const string RepoOwner = "CUTFORGE-VIDEO";
    public const string RepoName = "MacVNC";
    public const string ManifestUrl = $"https://raw.githubusercontent.com/{RepoOwner}/{RepoName}/master/latest.json";
    public const string IssuesUrl = $"https://github.com/{RepoOwner}/{RepoName}/issues/new/choose";
    public const string ReleasesUrl = $"https://github.com/{RepoOwner}/{RepoName}/releases";

    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMinutes(5)
        };
        client.DefaultRequestHeaders.UserAgent.Clear();
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("MacVNC", "2.2"));
        client.DefaultRequestHeaders.CacheControl = new CacheControlHeaderValue { NoCache = true };
        return client;
    }

    public static string GetCurrentVersion()
    {
        var v = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
        return v != null ? $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}" : "2.2.0";
    }

    public static bool TryParseSemVer(string? raw, out Version parsed)
    {
        parsed = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(raw)) return false;

        string s = raw.Trim();
        if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            s = s[1..];

        int metaIdx = s.IndexOfAny(new[] { '-', '+' });
        if (metaIdx >= 0)
            s = s[..metaIdx];

        string[] parts = s.Split('.');
        if (parts.Length < 2 || parts.Length > 3) return false;

        if (!int.TryParse(parts[0], out int major) || major < 0) return false;
        if (!int.TryParse(parts[1], out int minor) || minor < 0) return false;
        int patch = 0;
        if (parts.Length == 3 && (!int.TryParse(parts[2], out patch) || patch < 0)) return false;

        parsed = new Version(major, minor, patch);
        return true;
    }

    public static int CompareVersions(string? a, string? b)
    {
        if (!TryParseSemVer(a, out var va)) throw new FormatException($"Invalid version: '{a}'");
        if (!TryParseSemVer(b, out var vb)) throw new FormatException($"Invalid version: '{b}'");
        return va.CompareTo(vb);
    }

    public static bool IsUpdateAvailable(string currentVersion, string latestVersion)
    {
        if (!TryParseSemVer(currentVersion, out var cur)) return false;
        if (!TryParseSemVer(latestVersion, out var lat)) return false;
        return lat > cur;
    }

    public static bool IsValidSha256Hex(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex) || hex.Length != 64) return false;
        foreach (char c in hex)
        {
            bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!isHex) return false;
        }
        return true;
    }

    public static bool IsAllowedGitHubUrl(string? url, bool allowAssetRedirectHosts = false)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return false;

        string host = uri.Host.ToLowerInvariant();
        string repoPrefix = $"/{RepoOwner}/{RepoName}/";

        if (host == "github.com")
            return uri.AbsolutePath.StartsWith(repoPrefix, StringComparison.OrdinalIgnoreCase);

        if (host == "raw.githubusercontent.com")
            return uri.AbsolutePath.StartsWith(repoPrefix, StringComparison.OrdinalIgnoreCase);

        if (allowAssetRedirectHosts &&
            (host == "objects.githubusercontent.com" ||
             host == "release-assets.githubusercontent.com" ||
             host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    public static UpdateManifest ParseAndValidateManifest(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidDataException("Empty update manifest.");

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Update manifest root must be a JSON object.");

        string version = GetStringProp(root, "version") ?? "";
        if (!TryParseSemVer(version, out var parsedVer))
            throw new InvalidDataException($"Invalid manifest version: '{version}'.");
        string normalizedVer = $"{parsedVer.Major}.{parsedVer.Minor}.{parsedVer.Build}";

        string url = GetStringProp(root, "url") ?? "";
        if (!IsAllowedGitHubUrl(url))
            throw new InvalidDataException($"Untrusted update download URL: '{url}'.");

        string sha256 = (GetStringProp(root, "sha256") ?? "").Trim().ToLowerInvariant();
        if (!IsValidSha256Hex(sha256))
            throw new InvalidDataException("Invalid or missing SHA-256 checksum in update manifest.");

        string? releaseUrl = GetStringProp(root, "releaseUrl");
        if (string.IsNullOrWhiteSpace(releaseUrl) || !IsAllowedGitHubUrl(releaseUrl))
            releaseUrl = $"https://github.com/{RepoOwner}/{RepoName}/releases/tag/v{normalizedVer}";

        int build = 0;
        if (TryGetPropertyCaseInsensitive(root, "build", out var buildEl) && buildEl.ValueKind == JsonValueKind.Number)
            buildEl.TryGetInt32(out build);

        string notes = GetStringProp(root, "notes") ?? "";

        return new UpdateManifest(normalizedVer, build, url.Trim(), sha256, releaseUrl.Trim(), notes.Trim());
    }

    public static async Task<UpdateCheckResult> CheckForUpdateAsync(
        string? currentVersion = null,
        CancellationToken ct = default)
    {
        string cur = string.IsNullOrWhiteSpace(currentVersion) ? GetCurrentVersion() : currentVersion;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(12));

        // Cache-bust query parameter so GitHub raw CDN returns fresh manifest
        string url = $"{ManifestUrl}?t={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };

        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseContentRead, timeoutCts.Token);
        resp.EnsureSuccessStatusCode();

        string json = await resp.Content.ReadAsStringAsync(timeoutCts.Token);
        var manifest = ParseAndValidateManifest(json);
        bool available = IsUpdateAvailable(cur, manifest.Version);

        return new UpdateCheckResult(available, cur, manifest);
    }

    public static string ComputeSha256Hex(string filePath)
    {
        using var fs = File.OpenRead(filePath);
        byte[] hash = SHA256.HashData(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static bool VerifyFileSha256(string filePath, string expectedSha256Hex)
    {
        if (!IsValidSha256Hex(expectedSha256Hex) || !File.Exists(filePath))
            return false;

        byte[] expectedBytes = Convert.FromHexString(expectedSha256Hex);
        using var fs = File.OpenRead(filePath);
        byte[] actualBytes = SHA256.HashData(fs);
        return CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes);
    }

    public static void ExtractZipSafely(string zipPath, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        string fullDest = Path.GetFullPath(destinationDir);
        if (!fullDest.EndsWith(Path.DirectorySeparatorChar))
            fullDest += Path.DirectorySeparatorChar;

        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name) &&
                (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')))
            {
                continue;
            }

            string targetPath = Path.GetFullPath(Path.Combine(fullDest, entry.FullName));
            if (!targetPath.StartsWith(fullDest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Unsafe zip entry blocked (Zip Slip): '{entry.FullName}'.");

            string? parent = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);

            entry.ExtractToFile(targetPath, overwrite: true);
        }
    }

    public static bool CanSelfReplace(out string targetExePath, out string reason)
    {
        targetExePath = Environment.ProcessPath ?? "";
        if (string.IsNullOrWhiteSpace(targetExePath) || !File.Exists(targetExePath))
        {
            reason = "Chemin de l'exécutable introuvable.";
            return false;
        }

        string exeName = Path.GetFileName(targetExePath);
        if (!exeName.Equals("MacVNC.exe", StringComparison.OrdinalIgnoreCase))
        {
            reason = $"Mode développement détecté ({exeName}) : mise à jour manuelle via GitHub Releases.";
            return false;
        }

        string? dir = Path.GetDirectoryName(targetExePath);
        if (string.IsNullOrWhiteSpace(dir))
        {
            reason = "Dossier d'installation invalide.";
            return false;
        }

        try
        {
            string probe = Path.Combine(dir, $".macvnc-update-probe-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
        }
        catch (Exception ex)
        {
            reason = $"Dossier en lecture seule ({dir}) : {ex.Message}";
            return false;
        }

        reason = "";
        return true;
    }

    /// <summary>
    /// Downloads the release archive, verifies its SHA-256, extracts MacVNC.exe,
    /// and launches a detached PowerShell helper to atomically swap and relaunch MacVNC.exe.
    /// Caller should shut down the application immediately after this returns.
    /// </summary>
    public static async Task DownloadAndStageUpdateAsync(
        UpdateManifest manifest,
        IProgress<UpdateProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (!CanSelfReplace(out string targetExe, out string reason))
            throw new InvalidOperationException(reason);

        if (!IsAllowedGitHubUrl(manifest.Url))
            throw new InvalidDataException($"URL de téléchargement refusée : {manifest.Url}");

        string workDir = Path.Combine(
            Path.GetTempPath(),
            $"MacVNC-Update-{manifest.Version}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);

        try
        {
            string zipPath = Path.Combine(workDir, "package.zip");
            progress?.Report(new UpdateProgress("Téléchargement…", 0));

            using (var resp = await Http.GetAsync(manifest.Url, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                resp.EnsureSuccessStatusCode();

                var finalUri = resp.RequestMessage?.RequestUri?.ToString();
                if (!IsAllowedGitHubUrl(finalUri, allowAssetRedirectHosts: true))
                    throw new InvalidDataException($"Redirection vers un hôte non autorisé : {finalUri}");

                long? totalBytes = resp.Content.Headers.ContentLength;
                await using var netStream = await resp.Content.ReadAsStreamAsync(ct);
                await using var fileStream = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

                byte[] buffer = new byte[81920];
                long downloaded = 0;
                int lastPct = -1;

                while (true)
                {
                    int read = await netStream.ReadAsync(buffer, ct);
                    if (read == 0) break;
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), ct);
                    downloaded += read;

                    if (totalBytes is > 0)
                    {
                        int pct = (int)Math.Clamp(downloaded * 100L / totalBytes.Value, 0, 100);
                        if (pct != lastPct)
                        {
                            lastPct = pct;
                            progress?.Report(new UpdateProgress($"Téléchargement {pct}%", pct));
                        }
                    }
                }
            }

            progress?.Report(new UpdateProgress("Vérification SHA-256…", null));
            if (!VerifyFileSha256(zipPath, manifest.Sha256))
                throw new InvalidDataException("Échec de vérification SHA-256 : l'archive téléchargée est corrompue ou modifiée.");

            progress?.Report(new UpdateProgress("Extraction…", null));
            string extractDir = Path.Combine(workDir, "extract");
            ExtractZipSafely(zipPath, extractDir);

            string? newExe = FindMacVncExe(extractDir);
            if (string.IsNullOrEmpty(newExe))
                throw new InvalidDataException("L'archive de mise à jour ne contient pas MacVNC.exe.");

            progress?.Report(new UpdateProgress("Installation & redémarrage…", null));
            string scriptPath = Path.Combine(workDir, "apply-update.ps1");
            WriteSwapScript(scriptPath);

            int pid = Environment.ProcessId;
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-WindowStyle");
            psi.ArgumentList.Add("Hidden");
            psi.ArgumentList.Add("-File");
            psi.ArgumentList.Add(scriptPath);
            psi.ArgumentList.Add("-WaitPid");
            psi.ArgumentList.Add(pid.ToString());
            psi.ArgumentList.Add("-TargetExe");
            psi.ArgumentList.Add(targetExe);
            psi.ArgumentList.Add("-NewExe");
            psi.ArgumentList.Add(newExe);
            psi.ArgumentList.Add("-WorkDir");
            psi.ArgumentList.Add(workDir);

            var proc = Process.Start(psi);
            if (proc == null)
                throw new InvalidOperationException("Impossible de lancer le script de mise à jour.");
        }
        catch
        {
            try { Directory.Delete(workDir, recursive: true); } catch { }
            throw;
        }
    }

    public static void OpenUrlInBrowser(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = uri.ToString(),
            UseShellExecute = true
        });
    }

    private static string? FindMacVncExe(string extractDir)
    {
        string direct = Path.Combine(extractDir, "MacVNC.exe");
        if (File.Exists(direct)) return direct;

        foreach (string f in Directory.EnumerateFiles(extractDir, "MacVNC.exe", SearchOption.AllDirectories))
            return f;

        return null;
    }

    private static void WriteSwapScript(string scriptPath)
    {
        const string script = """
            param(
                [int]$WaitPid,
                [string]$TargetExe,
                [string]$NewExe,
                [string]$WorkDir
            )
            $ErrorActionPreference = "Stop"

            # Wait up to 15s for the previous MacVNC instance to exit cleanly
            for ($i = 0; $i -lt 50; $i++) {
                if (-not (Get-Process -Id $WaitPid -ErrorAction SilentlyContinue)) { break }
                Start-Sleep -Milliseconds 300
            }

            $bak = "$TargetExe.bak"
            $swapped = $false

            for ($attempt = 0; $attempt -lt 15; $attempt++) {
                try {
                    if (Test-Path -LiteralPath $bak) { Remove-Item -LiteralPath $bak -Force -ErrorAction SilentlyContinue }
                    if (Test-Path -LiteralPath $TargetExe) {
                        Move-Item -LiteralPath $TargetExe -Destination $bak -Force
                    }
                    Copy-Item -LiteralPath $NewExe -Destination $TargetExe -Force
                    $swapped = $true
                    break
                } catch {
                    if (-not (Test-Path -LiteralPath $TargetExe) -and (Test-Path -LiteralPath $bak)) {
                        try { Move-Item -LiteralPath $bak -Destination $TargetExe -Force } catch {}
                    }
                    Start-Sleep -Milliseconds 350
                }
            }

            if ($swapped) {
                Remove-Item -LiteralPath $bak -Force -ErrorAction SilentlyContinue
            }

            try {
                $targetDir = Split-Path -Parent $TargetExe
                Start-Process -FilePath $TargetExe -WorkingDirectory $targetDir
            } catch {}

            Start-Sleep -Seconds 2
            try { Remove-Item -LiteralPath $WorkDir -Recurse -Force -ErrorAction SilentlyContinue } catch {}
            """;

        // UTF-8 with BOM ensures Windows PowerShell 5.1 reads Unicode paths/accents cleanly
        File.WriteAllText(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    }

    private static bool TryGetPropertyCaseInsensitive(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static string? GetStringProp(JsonElement obj, string name)
    {
        return TryGetPropertyCaseInsensitive(obj, name, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;
    }
}
