using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace TaskScope;

/// <summary>A published GitHub release of TaskScope.</summary>
public sealed record ReleaseInfo(Version Version, string Tag, string PageUrl, string Notes,
                                 string? SetupUrl, string? PortableUrl, string? SumsUrl);

/// <summary>
/// Checks GitHub for a newer published release and installs it: the installer for an installed copy,
/// or a swap of the exe for the portable version.
/// </summary>
public static class Updater
{
    public const string RepoUrl = "https://github.com/King0fgames/TaskScope";
    public const string ReleasesUrl = RepoUrl + "/releases";
    const string LatestApi = "https://api.github.com/repos/King0fgames/TaskScope/releases/latest";
    const string InnoAppId = "{A80A4CD9-1965-4E1A-A1C4-3FB82112E503}_is1";

    static readonly HttpClient Http = CreateClient();

    static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd($"TaskScope/{CurrentVersionText}");
        return c;
    }

    /// <summary>The running version, from the version the release build stamps in (e.g. 1.1.0).</summary>
    public static Version CurrentVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0);
            return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
        }
    }

    public static string CurrentVersionText
    {
        get
        {
            var info = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (string.IsNullOrEmpty(info)) return CurrentVersion.ToString(3);
            int plus = info.IndexOf('+');
            return plus > 0 ? info[..plus] : info;
        }
    }

    /// <summary>Latest published (non-draft, non-prerelease) release, or null when there is none.</summary>
    public static async Task<ReleaseInfo?> GetLatestAsync(CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, LatestApi);
        req.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var resp = await Http.SendAsync(req, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        string tag = root.GetProperty("tag_name").GetString() ?? "";
        if (!TryParseVersion(tag, out var version)) return null;

        string? setup = null, portable = null, sums = null;
        foreach (var a in root.GetProperty("assets").EnumerateArray())
        {
            string name = a.GetProperty("name").GetString() ?? "";
            string url = a.GetProperty("browser_download_url").GetString() ?? "";
            if (name.EndsWith("-setup.exe", StringComparison.OrdinalIgnoreCase)) setup = url;
            else if (name.EndsWith("-portable.exe", StringComparison.OrdinalIgnoreCase)) portable = url;
            else if (name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase)) sums = url;
        }
        return new ReleaseInfo(version, tag,
            root.TryGetProperty("html_url", out var h) ? h.GetString() ?? ReleasesUrl : ReleasesUrl,
            root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "",
            setup, portable, sums);
    }

    public static bool TryParseVersion(string tag, out Version version)
    {
        string s = tag.Trim().TrimStart('v', 'V');
        int cut = s.IndexOfAny(new[] { '-', '+' });
        if (cut > 0) s = s[..cut];
        if (Version.TryParse(s, out var v)) { version = new Version(v.Major, v.Minor, Math.Max(0, v.Build)); return true; }
        version = new Version(0, 0, 0);
        return false;
    }

    public static bool IsNewer(ReleaseInfo r) => r.Version > CurrentVersion;

    /// <summary>True when this exe is the copy the installer put down (so updates go through the installer).</summary>
    public static bool IsInstalled
    {
        get
        {
            string? exeDir = Path.GetDirectoryName(Environment.ProcessPath);
            if (exeDir == null) return false;
            foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
            {
                try
                {
                    using var k = hive.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + InnoAppId);
                    if (k?.GetValue("InstallLocation") is string loc &&
                        string.Equals(Path.GetFullPath(loc).TrimEnd('\\'), Path.GetFullPath(exeDir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                catch { }
            }
            return false;
        }
    }

    /// <summary>
    /// Downloads the right file for this copy, checks it against the release's SHA256SUMS, and starts the
    /// hand-over that replaces this copy and starts the new one. The caller must then exit the app.
    /// </summary>
    public static async Task PrepareAndLaunchAsync(ReleaseInfo r, IProgress<double>? progress, CancellationToken ct)
    {
        bool installed = IsInstalled;
        string? url = installed ? r.SetupUrl : r.PortableUrl;
        if (url == null) throw new InvalidOperationException($"Release {r.Tag} has no {(installed ? "installer" : "portable exe")} to download.");
        string exe = Environment.ProcessPath ?? throw new InvalidOperationException("Can't tell where TaskScope is running from.");

        if (!installed && !CanWriteNextTo(exe))
            throw new InvalidOperationException($"TaskScope can't write to {Path.GetDirectoryName(exe)}. Download the new version from the releases page instead.");

        string dir = Path.Combine(Path.GetTempPath(), "TaskScope-update-" + r.Version);
        Directory.CreateDirectory(dir);
        string fileName = Uri.UnescapeDataString(new Uri(url).Segments.Last());
        string file = Path.Combine(dir, fileName);
        await DownloadAsync(url, file, progress, ct);

        if (r.SumsUrl != null)
        {
            string sums = await Http.GetStringAsync(r.SumsUrl, ct);
            string? expected = sums.Split('\n')
                .Select(l => l.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries))
                .Where(p => p.Length == 2 && p[1].Trim().TrimStart('*').Equals(fileName, StringComparison.OrdinalIgnoreCase))
                .Select(p => p[0]).FirstOrDefault();
            string actual;
            await using (var fs = File.OpenRead(file)) actual = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct));
            if (expected == null || !expected.Equals(actual, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(file);
                throw new InvalidOperationException("The download didn't match the release's checksum, so it wasn't installed.");
            }
        }

        // A small PowerShell script waits for this process to exit, puts the new version in place, and starts it.
        int pid = Environment.ProcessId;
        string script = installed
            ? $$"""
               $ErrorActionPreference = 'Stop'
               Wait-Process -Id {{pid}} -ErrorAction SilentlyContinue
               $p = Start-Process -FilePath {{Q(file)}} -ArgumentList '/SILENT','/SUPPRESSMSGBOXES','/NORESTART','/CLOSEAPPLICATIONS' -Wait -PassThru
               if ($p.ExitCode -eq 0) { Start-Process -FilePath {{Q(exe)}} }
               Remove-Item -LiteralPath {{Q(file)}} -Force -ErrorAction SilentlyContinue
               """
            : $$"""
               $ErrorActionPreference = 'Stop'
               Wait-Process -Id {{pid}} -ErrorAction SilentlyContinue
               $exe = {{Q(exe)}}; $new = {{Q(file)}}; $old = $exe + '.old'
               for ($i = 0; $i -lt 20; $i++) {
                 try {
                   if (Test-Path -LiteralPath $old) { Remove-Item -LiteralPath $old -Force }
                   Move-Item -LiteralPath $exe -Destination $old -Force
                   break
                 } catch { Start-Sleep -Milliseconds 500 }
               }
               try { Move-Item -LiteralPath $new -Destination $exe -Force }
               catch { if (Test-Path -LiteralPath $old) { Move-Item -LiteralPath $old -Destination $exe -Force } }
               Start-Process -FilePath $exe
               Start-Sleep -Seconds 3
               Remove-Item -LiteralPath $old -Force -ErrorAction SilentlyContinue
               """;
        string ps1 = Path.Combine(dir, "apply-update.ps1");
        File.WriteAllText(ps1, script, new UTF8Encoding(true));

        Process.Start(new ProcessStartInfo("powershell.exe",
            $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{ps1}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = dir,
        });
    }

    static string Q(string s) => "'" + s.Replace("'", "''") + "'";

    static bool CanWriteNextTo(string exe)
    {
        try
        {
            string probe = Path.Combine(Path.GetDirectoryName(exe)!, ".taskscope-write-test-" + Environment.ProcessId);
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch { return false; }
    }

    static async Task DownloadAsync(string url, string file, IProgress<double>? progress, CancellationToken ct)
    {
        using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        long? total = resp.Content.Headers.ContentLength;
        await using var src = await resp.Content.ReadAsStreamAsync(ct);
        await using var dst = File.Create(file);
        var buf = new byte[81920];
        long done = 0;
        int n;
        while ((n = await src.ReadAsync(buf, ct)) > 0)
        {
            await dst.WriteAsync(buf.AsMemory(0, n), ct);
            done += n;
            if (total > 0) progress?.Report((double)done / total.Value);
        }
    }

    public static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }
}
