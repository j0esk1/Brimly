using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Brimly.Notch;

namespace Brimly.Services;

/// Checks Brimly's GitHub releases every three hours (Settings → General → Updates). When a newer
/// version is out it asks in the notch; only if you say Update does it download the new zip,
/// check it, swap the files in once Brimly has quit, and start the new version.
public sealed class Updater
{
    public static Updater Shared { get; } = new();
    const string Repo = "alsojosephcarter-netizen/Brimly";
    public const double EveryHours = 3;

    public string Status { get; private set; } = "Not checked yet";
    public string? NewVersion { get; private set; }
    public bool Busy { get; private set; }
    public event Action? Changed;
    string? zipUrl, zipDigest, pageUrl;

    static string Arch => RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";
    static string AssetName => $"Brimly-Windows-{Arch}.zip";

    public void Start()
    {
        // Looks every ten minutes whether three hours have passed, so sleep and restarts don't
        // reset the clock. The first look is a minute after Brimly starts.
        Ui.Delay(60, () => { if (Due) _ = Check(manual: false); });
        Ui.Every(600, () => { if (Due) _ = Check(manual: false); });
    }

    static bool Due => Prefs.S.AutoUpdate && (Prefs.S.LastUpdateCheck is not DateTime t || (DateTime.Now - t).TotalHours >= EveryHours);

    void Set(string s) { Status = s; Ui.OnUI(() => Changed?.Invoke()); }

    public async Task Check(bool manual)
    {
        if (Busy) return;
        Busy = true;
        Set("Checking…");
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repo}/releases/latest");
            req.Headers.Add("Accept", "application/vnd.github+json");
            using var res = await Weather.Http.SendAsync(req);
            if (!res.IsSuccessStatusCode) { Set($"Couldn't check ({(int)res.StatusCode}). Brimly will try again later."); return; }
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            string tag = root.GetProperty("tag_name").GetString() ?? "";
            pageUrl = root.TryGetProperty("html_url", out var h) ? h.GetString() : $"https://github.com/{Repo}/releases/latest";
            zipUrl = null; zipDigest = null;
            foreach (var a in root.GetProperty("assets").EnumerateArray())
                if (a.GetProperty("name").GetString() == AssetName)
                {
                    zipUrl = a.GetProperty("browser_download_url").GetString();
                    if (a.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String) zipDigest = d.GetString();
                }
            Prefs.S.LastUpdateCheck = DateTime.Now; Prefs.Save();
            var latest = Parse(tag);
            var mine = Parse(Report.Version);
            Log.Info($"Update check: latest {tag}, this is {Report.Version}, asset {(zipUrl != null ? "found" : "missing")}");
            if (latest == null || mine == null || latest <= mine)
            {
                NewVersion = null;
                Set($"You're up to date (version {Report.Version}). Checked {DateTime.Now:t}.");
                if (manual) Notch.NotchModel.Shared.Show(new LiveActivity { Key = "update-none", Icon = G.Check, Color = C.Green, Title = "Brimly is up to date", Detail = "v" + Report.Version, Duration = 2.5 });
                return;
            }
            NewVersion = tag.TrimStart('v', 'V');
            Set($"Version {NewVersion} is out (you have {Report.Version}).");
            Ask();
        }
        catch (Exception e)
        {
            Log.Warn("Update check: " + e.Message);
            Set("Couldn't check: no internet? Brimly will try again later.");
        }
        finally { Busy = false; Ui.OnUI(() => Changed?.Invoke()); }
    }

    static Version? Parse(string s)
    {
        s = s.Trim().TrimStart('v', 'V');
        int cut = s.IndexOfAny(new[] { '-', '+', ' ' });
        if (cut > 0) s = s[..cut];
        if (!s.Contains('.')) s += ".0";
        return System.Version.TryParse(s, out var v) ? new System.Version(v.Major, v.Minor, Math.Max(0, v.Build)) : null;
    }

    /// Asks in the notch. Nothing is downloaded unless you press Update.
    void Ask() => Ui.OnUI(() =>
    {
        var m = Notch.NotchModel.Shared;
        m.Show(new LiveActivity
        {
            Key = "update", Style = LiveActivity.Kind.Banner, Icon = G.Download, Color = C.Green, Sticky = true, Duration = 120,
            Title = $"Brimly {NewVersion} is out", Detail = "Update",
            Body = "Update now? Brimly downloads it, restarts, and keeps your settings.",
            Buttons =
            {
                new ActivityButton(G.Close, C.W(0.18), () => Set($"Version {NewVersion} is out. Brimly will ask again in {EveryHours:0} hours.")),
                new ActivityButton(G.Download, C.Green, () => _ = Install()),
            },
        });
    });

    /// Downloads the new version, checks it, and hands over to a small script that swaps the
    /// files in after Brimly quits and then starts it again.
    public async Task Install()
    {
        if (Busy) return;
        if (zipUrl == null) { Set("This release has no Windows download for your PC. Opening the release page."); if (pageUrl != null) Shell.Open(pageUrl); return; }
        Busy = true;
        var m = Notch.NotchModel.Shared;
        try
        {
            string target = AppContext.BaseDirectory.TrimEnd('\\', '/');
            if (!CanWrite(target))
            {
                Set("Brimly can't write to its own folder, so it can't update itself. Opening the download page instead.");
                if (pageUrl != null) Shell.Open(pageUrl);
                return;
            }
            Set($"Downloading version {NewVersion}…");
            Ui.OnUI(() => m.Show(new LiveActivity { Key = "update-dl", Icon = G.Download, Color = C.Green, Title = "Downloading update", Detail = "v" + NewVersion, Sticky = true, Duration = 120 }));
            string work = Path.Combine(Path.GetTempPath(), "Brimly-update");
            if (Directory.Exists(work)) Directory.Delete(work, true);
            Directory.CreateDirectory(work);
            string zip = Path.Combine(work, AssetName);
            using (var res = await Weather.Http.GetAsync(zipUrl, HttpCompletionOption.ResponseHeadersRead))
            {
                res.EnsureSuccessStatusCode();
                await using var f = File.Create(zip);
                await res.Content.CopyToAsync(f);
            }
            // GitHub lists each file's SHA-256: the download must match it exactly.
            if (zipDigest is string dg && dg.StartsWith("sha256:"))
            {
                await using var f = File.OpenRead(zip);
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(f)).ToLowerInvariant();
                if (hash != dg["sha256:".Length..].ToLowerInvariant()) throw new Exception("the download didn't match GitHub's checksum");
            }
            string unpacked = Path.Combine(work, "files");
            ZipFile.ExtractToDirectory(zip, unpacked);
            string? src = Directory.GetFiles(unpacked, "Brimly.exe", SearchOption.AllDirectories).Select(Path.GetDirectoryName).FirstOrDefault();
            if (src == null) throw new Exception("the download has no Brimly.exe in it");

            string script = Path.Combine(work, "swap.cmd");
            int pid = Environment.ProcessId;
            File.WriteAllText(script, string.Join("\r\n",
                "@echo off",
                ":wait",
                $"tasklist /FI \"PID eq {pid}\" 2>nul | find \"{pid}\" >nul && (timeout /t 1 /nobreak >nul & goto wait)",
                $"robocopy \"{src}\" \"{target}\" /E /R:5 /W:1 /NFL /NDL /NJH /NJS /NP >nul",
                $"start \"\" \"{Path.Combine(target, "Brimly.exe")}\"",
                ""));
            Log.Info($"Update {NewVersion}: swapping files into {target} after quitting");
            Set("Installing… Brimly will restart in a moment.");
            Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{script}\"") { CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = work });
            Ui.OnUI(() => Ui.Delay(0.4, App.Quit));
        }
        catch (Exception e)
        {
            Log.Error("Update install: " + e);
            Set("The update didn't work: " + e.Message + ". Your current version is untouched.");
            Ui.OnUI(() => { m.Dismiss("update-dl"); m.Show(new LiveActivity { Key = "update-failed", Icon = G.Warning, Color = C.Orange, Title = "Update didn't work", Detail = "Settings → General", Duration = 5 }); });
        }
        finally { Busy = false; Ui.OnUI(() => Changed?.Invoke()); }
    }

    static bool CanWrite(string dir)
    {
        try
        {
            var p = Path.Combine(dir, ".brimly-write-test");
            File.WriteAllText(p, "");
            File.Delete(p);
            return true;
        }
        catch { return false; }
    }
}
