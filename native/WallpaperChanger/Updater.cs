using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using Microsoft.Win32;

namespace WallpaperChanger
{
    // One release manifest, reduced to what the update flow needs.
    internal sealed class UpdateInfo
    {
        public string Version = "";      // "3.0.3" - leading v stripped
        public string Notes = "";        // changelog text from the manifest
        public string PageUrl = "";      // release page shown as the fallback
        public string AssetName = "";    // installer file name
        public string AssetUrl = "";     // download URL for windows-x64
        public string Sha256 = "";       // "sha256:<hex>" or bare <hex>
        public long AssetSize;           // exact byte count, 0 when missing
    }

    internal sealed class UpdateException : Exception
    {
        public UpdateException(string message) : base(message)
        {
        }
    }

    // Auto-update backend. Reads a small static manifest that ships as an
    // asset of the latest GitHub Release:
    //   https://github.com/<owner>/<repo>/releases/latest/download/latest.json
    // That is a plain file download, not the REST API, so anonymous API rate
    // limits never apply to update checks. The manifest is the only trusted
    // source for the version, notes, installer URL, size and SHA-256; installer
    // downloads may still fail over through public GitHub proxies, because the
    // manifest's SHA-256 decides whether anything is installed.
    //
    // No third-party dependency: HttpClient, System.Text.Json and SHA256 are
    // part of the shared framework, so the project's zero-NuGet rule holds.
    internal static class Updater
    {
        public const string ProductName = "WallpaperChanger";
        public const string OwnerRepo = "tiny-andr/" + ProductName;
        public const string ManifestUrl = "https://github.com/" + OwnerRepo + "/releases/latest/download/latest.json";
        public const string ReleasesUrl = "https://github.com/" + OwnerRepo + "/releases/latest";
        public const string PlatformKey = "windows-x64";
        public const string InstallerPlatform = "win-x64";

        // Public GitHub proxies, tried in this order after the direct URL.
        // They are free services and can disappear at any time, which is why
        // the whole list is tried in sequence instead of pinning one. They only
        // carry the installer; the manifest is always read from GitHub itself.
        public static readonly string[] Mirrors = {
            "https://ghfast.top/",
            "https://gh-proxy.com/",
            "https://ghproxy.net/",
            "https://ghproxy.site/"
        };

        // "": direct GitHub. Otherwise the host of the mirror that served the
        // last successful download - surfaced in the log and the diagnostics.
        public static string LastMirror { get; private set; } = "";

        private const int FirstByteTimeoutMs = 6000;
        private const int ManifestTimeoutMs = 15000;
        private const int IdleReadTimeoutMs = 30000;

        private static readonly HttpClient manifestClient = CreateManifestClient();
        private static readonly HttpClient downloadClient = CreateDownloadClient();

        private static HttpClient CreateManifestClient()
        {
            SocketsHttpHandler handler = new SocketsHttpHandler();
            handler.ConnectTimeout = TimeSpan.FromMilliseconds(FirstByteTimeoutMs);
            handler.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            HttpClient c = new HttpClient(handler);
            c.Timeout = TimeSpan.FromMilliseconds(ManifestTimeoutMs);
            c.DefaultRequestHeaders.UserAgent.ParseAdd("WallpaperChanger-Updater");
            c.DefaultRequestHeaders.Accept.ParseAdd("application/json");
            return c;
        }

        private static HttpClient CreateDownloadClient()
        {
            SocketsHttpHandler handler = new SocketsHttpHandler();
            handler.ConnectTimeout = TimeSpan.FromMilliseconds(FirstByteTimeoutMs);
            // No decompression: the installer is already compressed, and a
            // transparently decompressed body would report a Content-Length
            // that no longer matches the bytes written to disk (progress would
            // run past 100%).
            HttpClient c = new HttpClient(handler);
            c.Timeout = Timeout.InfiniteTimeSpan;
            c.DefaultRequestHeaders.UserAgent.ParseAdd("WallpaperChanger-Updater");
            return c;
        }

        // ---- manifest lookup -----------------------------------------------

        public static UpdateInfo QueryLatest(CancellationToken ct)
        {
            // HttpClient.Timeout does not cover the body once
            // HttpCompletionOption.ResponseHeadersRead is used: it stops at the
            // response headers, so a proxy that sends the status line and then
            // goes quiet hangs ReadAsStringAsync forever. The caller passes
            // CancellationToken.None, so nothing else was timing this out - the
            // update card sat on "checking" with every button disabled and no
            // way back except restarting the app.
            using (CancellationTokenSource total = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                total.CancelAfter(ManifestTimeoutMs);
                try
                {
                    using (HttpResponseMessage resp = manifestClient.GetAsync(ManifestUrl,
                        HttpCompletionOption.ResponseHeadersRead, total.Token).GetAwaiter().GetResult())
                    {
                        if (!resp.IsSuccessStatusCode)
                        {
                            throw new UpdateException(Loc.F("update.err.http", (int)resp.StatusCode));
                        }
                        string json = resp.Content.ReadAsStringAsync(total.Token).GetAwaiter().GetResult();
                        return ParseManifestJson(json);
                    }
                }
                catch (OperationCanceledException)
                {
                    // Distinguish a real caller cancellation from our own
                    // deadline, the same way the mirror loop does.
                    if (ct.IsCancellationRequested) throw;
                    throw new UpdateException(Loc.T("update.err.timeout"));
                }
            }
        }

        // Parse latest.json. Kept separate from the HTTP call so /updatetest can
        // exercise it against a fixed fixture without touching the network.
        //
        // Schema:
        // {
        //   "version": "3.0.3",
        //   "notes": "...",
        //   "page_url": "https://github.com/...",       (optional)
        //   "assets": {
        //     "windows-x64": {
        //       "name": "WallpaperChanger-v3.0.3-win-x64.exe",
        //       "url": "https://github.com/.../WallpaperChanger-v3.0.3-win-x64.exe",
        //       "size": 4712345,
        //       "sha256": "<64 hex chars>"             ("sha256:<hex>" also accepted)
        //     }
        //   }
        // }
        // `assets` may instead be an array of objects carrying "platform".
        public static UpdateInfo ParseManifestJson(string json)
        {
            using (JsonDocument doc = JsonDocument.Parse(json))
            {
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    throw new UpdateException(Loc.T("update.err.manifest"));
                UpdateInfo info = new UpdateInfo();
                info.Version = NormalizeVersion(Str(root, "version"));
                if (info.Version.Length == 0)
                    throw new UpdateException(Loc.T("update.err.missing"));
                info.Notes = Str(root, "notes");
                if (info.Notes.Length == 0) info.Notes = Str(root, "changelog");
                info.Notes = info.Notes.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
                info.PageUrl = Str(root, "page_url");
                if (info.PageUrl.Length == 0) info.PageUrl = ReleasesUrl;

                JsonElement assets;
                if (root.TryGetProperty("assets", out assets))
                {
                    if (assets.ValueKind == JsonValueKind.Object)
                    {
                        JsonElement mine;
                        if (assets.TryGetProperty(PlatformKey, out mine) &&
                            mine.ValueKind == JsonValueKind.Object)
                        {
                            ReadAsset(mine, info);
                        }
                    }
                    else if (assets.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement a in assets.EnumerateArray())
                        {
                            if (a.ValueKind != JsonValueKind.Object) continue;
                            if (!string.Equals(Str(a, "platform"), PlatformKey,
                                StringComparison.OrdinalIgnoreCase)) continue;
                            ReadAsset(a, info);
                            break;
                        }
                    }
                }
                return info;
            }
        }

        private static void ReadAsset(JsonElement a, UpdateInfo info)
        {
            info.AssetName = Str(a, "name");
            info.AssetUrl = Str(a, "url");
            if (info.AssetUrl.Length == 0) info.AssetUrl = Str(a, "download_url");
            info.AssetSize = Num(a, "size");
            info.Sha256 = Str(a, "sha256");
            if (info.Sha256.Length == 0) info.Sha256 = Str(a, "digest");
            if (!string.Equals(info.AssetName, CanonicalInstallerName(info.Version), StringComparison.Ordinal))
                throw new UpdateException(Loc.T("update.err.manifest"));
        }

        private static string Str(JsonElement e, string name)
        {
            JsonElement v;
            if (e.ValueKind == JsonValueKind.Object &&
                e.TryGetProperty(name, out v) &&
                v.ValueKind == JsonValueKind.String)
            {
                return v.GetString() ?? "";
            }
            return "";
        }

        private static long Num(JsonElement e, string name)
        {
            JsonElement v;
            if (e.ValueKind == JsonValueKind.Object &&
                e.TryGetProperty(name, out v) &&
                v.ValueKind == JsonValueKind.Number)
            {
                long n;
                if (v.TryGetInt64(out n)) return n;
                double d;
                if (v.TryGetDouble(out d)) return (long)d;
            }
            return 0;
        }

        // ---- versions ------------------------------------------------------

        // Canonical installer asset name: <product>-v<version>-<platform>-<arch>.exe.
        // tools/WallpaperChanger.iss and tools/build_dist.py must produce the same name.
        public static string CanonicalInstallerName(string version)
        {
            return ProductName + "-v" + NormalizeVersion(version) + "-" + InstallerPlatform + ".exe";
        }

        public static bool IsNewer(UpdateInfo info, string currentVersion)
        {
            return info != null && CompareVersions(info.Version, currentVersion) > 0;
        }

        // The user pressed "Skip this version" for exactly this release. A
        // newer manifest (3.0.4 after skipping 3.0.3) is offered again.
        public static bool IsVersionSkipped(UpdateInfo info, string skippedVersion)
        {
            if (info == null || info.Version.Length == 0 || string.IsNullOrEmpty(skippedVersion))
                return false;
            string s = NormalizeVersion(skippedVersion);
            return s.Length > 0 && string.Equals(info.Version, s, StringComparison.OrdinalIgnoreCase);
        }

        // Compare dotted versions ("v2.0.12" vs "2.0.11"). A pre-release suffix
        // ("2.1.0-beta") sorts below the matching release; build metadata after
        // "+" is ignored. Missing components count as zero, so "2.1" == "2.1.0".
        public static int CompareVersions(string a, string b)
        {
            string[] pa = NumericParts(a);
            string[] pb = NumericParts(b);
            int n = Math.Max(pa.Length, pb.Length);
            for (int i = 0; i < n; i++)
            {
                int x = i < pa.Length ? ParsePart(pa[i]) : 0;
                int y = i < pb.Length ? ParsePart(pb[i]) : 0;
                if (x != y) return x < y ? -1 : 1;
            }
            bool preA = HasPrerelease(a);
            bool preB = HasPrerelease(b);
            if (preA == preB) return 0;
            return preA ? -1 : 1;
        }

        public static string NormalizeVersion(string s)
        {
            if (s == null) return "";
            s = s.Trim();
            if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase)) s = s.Substring(1);
            int cut = s.IndexOfAny(new char[] { '-', '+', ' ' });
            if (cut >= 0) s = s.Substring(0, cut);
            return s.Trim();
        }

        private static bool HasPrerelease(string s)
        {
            if (s == null) return false;
            s = s.Trim();
            if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase)) s = s.Substring(1);
            int plus = s.IndexOf('+');
            if (plus >= 0) s = s.Substring(0, plus);
            return s.IndexOf('-') >= 0;
        }

        private static string[] NumericParts(string s)
        {
            string v = NormalizeVersion(s);
            if (v.Length == 0) return new string[0];
            return v.Split('.');
        }

        private static int ParsePart(string s)
        {
            if (string.IsNullOrEmpty(s)) return 0;
            int i = 0;
            int value = 0;
            while (i < s.Length && s[i] >= '0' && s[i] <= '9')
            {
                // Clamp instead of overflowing on a nonsense "999999999999".
                if (value < 100000000) value = value * 10 + (s[i] - '0');
                i++;
            }
            return value;
        }

        // ---- downloading ---------------------------------------------------

        public static string UpdatesDir()
        {
            return Path.Combine(AppPaths.DataDir, "updates");
        }

        // Every URL that might serve this asset, direct GitHub first.
        public static string[] CandidateUrls(string downloadUrl)
        {
            List<string> urls = new List<string>();
            urls.Add(downloadUrl);
            foreach (string m in Mirrors) urls.Add(m + downloadUrl);
            return urls.ToArray();
        }

        // Both the exact byte count and SHA-256 from the manifest must match.
        public static bool FileMatchesManifest(UpdateInfo info, string path)
        {
            if (info == null || info.AssetSize <= 0 || string.IsNullOrEmpty(path)) return false;
            if (DigestHex(info.Sha256).Length != 64) return false;
            try
            {
                FileInfo fi = new FileInfo(path);
                if (!fi.Exists || fi.Length != info.AssetSize) return false;
                return DigestMatches(info.Sha256, Sha256File(path));
            }
            catch
            {
                return false;
            }
        }

        // Download and verify the installer. Returns the full path of the
        // verified file; throws UpdateException once every mirror has failed.
        // progress receives (bytesDone, bytesTotal) with -1 total when the
        // server sends no Content-Length.
        public static string Download(UpdateInfo info, string destDir,
            Action<long, long> progress, CancellationToken ct)
        {
            return Download(info, destDir, progress, ct, 0);
        }

        // startIndex 0 = direct GitHub, 1 = first mirror. Only the diagnostics
        // pass anything else: on a machine where direct GitHub works, the
        // failover chain would never be exercised otherwise.
        public static string Download(UpdateInfo info, string destDir,
            Action<long, long> progress, CancellationToken ct, int startIndex)
        {
            if (info == null) throw new UpdateException(Loc.T("update.err.manifest"));
            string expectedName = CanonicalInstallerName(info.Version);
            if (!string.Equals(info.AssetName, expectedName, StringComparison.Ordinal))
                throw new UpdateException(Loc.T("update.err.manifest"));
            if (string.IsNullOrEmpty(info.AssetUrl)) throw new UpdateException(Loc.T("update.err.nourl"));
            string expected = DigestHex(info.Sha256);
            if (expected.Length != 64)
            {
                // Refuse to install something we cannot verify: the whole point
                // of going through a third-party mirror is that the manifest's
                // SHA-256, not the mirror, decides what lands on the disk.
                throw new UpdateException(Loc.T("update.err.nodigest"));
            }
            if (info.AssetSize <= 0) throw new UpdateException(Loc.T("update.err.nosize"));

            Directory.CreateDirectory(destDir);
            string name = expectedName;
            string final = Path.Combine(destDir, name);
            string part = final + ".part";
            TryDelete(part);
            DeleteOtherInstallers(destDir, name);

            // Already downloaded and verified by an earlier attempt? Reuse it
            // only when BOTH the size and SHA-256 still match. The common path
            // here is "installer started, the UAC prompt was declined" (1223):
            // the card goes to Failed, the user presses retry, and re-downloading
            // 66 MB would be pointless.
            if (FileMatchesManifest(info, final))
            {
                Log.Write("update: reusing verified installer " + final);
                return final;
            }
            TryDelete(final);

            List<string> errors = new List<string>();
            string[] candidates = CandidateUrls(info.AssetUrl);
            if (startIndex < 0) startIndex = 0;
            for (int i = startIndex; i < candidates.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                string label = LabelFor(i);
                string url = candidates[i];
                Log.Write("update: try " + label + " " + url);
                TryDelete(part);
                try
                {
                    if (!Reachable(url, ct))
                    {
                        errors.Add(label + ": no answer in " + (FirstByteTimeoutMs / 1000) + "s");
                        continue;
                    }
                    DownloadOne(url, part, progress, ct, info.AssetSize);

                    long partLen = 0;
                    try { partLen = new FileInfo(part).Length; } catch { }
                    if (partLen != info.AssetSize)
                    {
                        TryDelete(part);
                        string sizeErr = Loc.F("update.err.size", info.AssetSize, partLen);
                        errors.Add(label + ": " + sizeErr);
                        Log.Write("update: size mismatch from " + label
                            + " expected=" + info.AssetSize + " actual=" + partLen);
                        continue;
                    }

                    string actual = Sha256File(part);
                    if (!DigestMatches(info.Sha256, actual))
                    {
                        TryDelete(part);
                        errors.Add(label + ": " + Loc.T("update.err.hash"));
                        Log.Write("update: digest mismatch from " + label
                            + " expected=" + expected + " actual=" + actual);
                        continue;
                    }
                    TryDelete(final);
                    File.Move(part, final);
                    LastMirror = i == 0 ? "" : label;
                    Log.Write("update: downloaded " + final + " via " + (i == 0 ? "GitHub" : label)
                        + " (" + new FileInfo(final).Length + " bytes, sha256 ok)");
                    return final;
                }
                catch (Exception ex)
                {
                    TryDelete(part);
                    // A per-mirror timeout arrives here as TaskCanceledException,
                    // which is an OperationCanceledException too. Only the
                    // caller's own token means "the user cancelled"; anything
                    // else is this mirror failing and the next one gets a turn.
                    if (ct.IsCancellationRequested) throw;
                    errors.Add(label + ": " + ex.Message);
                    Log.Write("update: " + label + " failed: " + ex.Message);
                }
            }
            throw new UpdateException(string.Join("; ", errors.ToArray()));
        }

        private static string LabelFor(int index)
        {
            if (index == 0) return "GitHub";
            try
            {
                return new Uri(Mirrors[index - 1]).Host;
            }
            catch
            {
                return Mirrors[index - 1];
            }
        }

        // Six-second handshake: ask for the first byte only. A mirror that has
        // not answered by then is skipped, which is what makes the failover
        // quick instead of waiting out a full connect+read timeout on each.
        private static bool Reachable(string url, CancellationToken ct)
        {
            using (CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                cts.CancelAfter(FirstByteTimeoutMs);
                using (HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    req.Headers.Range = new RangeHeaderValue(0, 0);
                    using (HttpResponseMessage resp = downloadClient.SendAsync(req,
                        HttpCompletionOption.ResponseHeadersRead, cts.Token).GetAwaiter().GetResult())
                    {
                        return resp.IsSuccessStatusCode || (int)resp.StatusCode == 416;
                    }
                }
            }
        }

        private static void DownloadOne(string url, string partPath,
            Action<long, long> progress, CancellationToken ct, long sizeLimit)
        {
            using (HttpResponseMessage resp = downloadClient.GetAsync(url,
                HttpCompletionOption.ResponseHeadersRead, ct).GetAwaiter().GetResult())
            {
                if (!resp.IsSuccessStatusCode)
                {
                    throw new UpdateException("HTTP " + (int)resp.StatusCode);
                }
                long total = resp.Content.Headers.ContentLength.HasValue
                    ? resp.Content.Headers.ContentLength.Value : -1;
                // The manifest already states the asset size. Enforcing it here
                // is the difference between "a hijacked mirror wastes our time"
                // and "a hijacked mirror fills the system disk": the only limit
                // used to be a 30 s idle timeout, so an endless stream kept the
                // .part growing until the write failed.
                if (sizeLimit > 0 && total > sizeLimit)
                {
                    throw new UpdateException("mirror announced " + total
                        + " bytes, manifest says " + sizeLimit);
                }
                using (Stream stream = resp.Content.ReadAsStreamAsync(ct).GetAwaiter().GetResult())
                using (FileStream fs = new FileStream(partPath, FileMode.Create,
                    FileAccess.Write, FileShare.None, 65536))
                {
                    byte[] buffer = new byte[65536];
                    long done = 0;
                    if (progress != null) progress(0, total);
                    while (true)
                    {
                        int n;
                        // Idle timeout per read: a mirror that stalls halfway
                        // through is abandoned instead of pinning the task.
                        using (CancellationTokenSource idle =
                            CancellationTokenSource.CreateLinkedTokenSource(ct))
                        {
                            idle.CancelAfter(IdleReadTimeoutMs);
                            n = stream.ReadAsync(buffer, 0, buffer.Length,
                                idle.Token).GetAwaiter().GetResult();
                        }
                        if (n <= 0) break;
                        if (sizeLimit > 0 && done + n > sizeLimit)
                        {
                            throw new UpdateException("mirror sent more than the "
                                + sizeLimit + " bytes the manifest declares");
                        }
                        fs.Write(buffer, 0, n);
                        done += n;
                        if (progress != null) progress(done, total);
                    }
                    fs.Flush(true);
                }
            }
        }

        private static void DeleteOtherInstallers(string dir, string keepName)
        {
            try
            {
                foreach (string f in Directory.GetFiles(dir, ProductName + "-v*.exe"))
                {
                    if (!string.Equals(Path.GetFileName(f), keepName, StringComparison.OrdinalIgnoreCase))
                    {
                        TryDelete(f);
                    }
                }
            }
            catch
            {
            }
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch
            {
            }
        }

        // ---- digests -------------------------------------------------------

        // "sha256:<hex>" or a bare 64-char hex value -> lowercase hex, or ""
        // when the algorithm is not SHA-256 or the value is malformed (a
        // future digest format must not be accepted silently).
        public static string DigestHex(string digest)
        {
            if (string.IsNullOrEmpty(digest)) return "";
            string d = digest.Trim();
            int colon = d.IndexOf(':');
            if (colon >= 0)
            {
                string alg = d.Substring(0, colon).Trim();
                if (!alg.Equals("sha256", StringComparison.OrdinalIgnoreCase)) return "";
                d = d.Substring(colon + 1).Trim();
            }
            if (d.Length != 64) return "";
            for (int i = 0; i < d.Length; i++)
            {
                char c = d[i];
                bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!hex) return "";
            }
            return d.ToLowerInvariant();
        }

        public static bool DigestMatches(string expectedDigest, string actualHex)
        {
            string want = DigestHex(expectedDigest);
            if (want.Length != 64 || string.IsNullOrEmpty(actualHex)) return false;
            return FixedTimeEquals(want, actualHex.Trim().ToLowerInvariant());
        }

        private static bool FixedTimeEquals(string a, string b)
        {
            if (a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        public static string Sha256Hex(byte[] data)
        {
            using (SHA256 sha = SHA256.Create())
            {
                return ToHex(sha.ComputeHash(data));
            }
        }

        public static string Sha256File(string path)
        {
            using (SHA256 sha = SHA256.Create())
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                return ToHex(sha.ComputeHash(fs));
            }
        }

        private static string ToHex(byte[] hash)
        {
            StringBuilder sb = new StringBuilder(hash.Length * 2);
            foreach (byte b in hash) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        // ---- install -------------------------------------------------------

        // True only when this exe belongs to the Inno Setup installation. A
        // portable copy must not silently run the installer: that would move
        // it into Program Files and leave an uninstall entry behind.
        public static bool IsInstalledCopy()
        {
            string exeDir = "";
            try
            {
                exeDir = Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory)
                    .TrimEnd('\\', '/');
            }
            catch
            {
            }
            string[] keys = {
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{B3F5A8E2-7C4D-4A9E-9B2F-1D5E8C7A0F3B}_is1"
            };
            try
            {
                using (RegistryKey baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine,
                    RegistryView.Registry64))
                {
                    foreach (string k in keys)
                    {
                        using (RegistryKey sub = baseKey.OpenSubKey(k))
                        {
                            if (sub == null) continue;
                            string loc = sub.GetValue("InstallLocation") as string;
                            if (string.IsNullOrEmpty(loc)) loc = sub.GetValue("Inno Setup: App Path") as string;
                            if (string.IsNullOrEmpty(loc)) continue;
                            string target = Path.GetFullPath(loc.TrimEnd('\\', '/'))
                                .TrimEnd('\\', '/');
                            if (string.Equals(exeDir, target, StringComparison.OrdinalIgnoreCase)) return true;
                        }
                    }
                }
            }
            catch
            {
            }

            // Fallback for a missing/renamed uninstall key: anything living
            // under Program Files is an installed copy, never portable.
            try
            {
                foreach (Environment.SpecialFolder folder in new Environment.SpecialFolder[] {
                    Environment.SpecialFolder.ProgramFiles,
                    Environment.SpecialFolder.ProgramFilesX86 })
                {
                    string pf = AppPaths.KnownFolder(folder);
                    if (string.IsNullOrEmpty(pf)) continue;
                    string root = Path.GetFullPath(pf).TrimEnd('\\', '/') + "\\";
                    if (exeDir.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            catch
            {
            }
            return false;
        }

        // Start the Inno Setup installer silently and return. It shows its own
        // UAC prompt; the caller exits the app so Setup can replace the exe, and
        // the installer's [Run] entry starts the new version when it is done.
        public static void LaunchInstaller(string installerPath)
        {
            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = installerPath;
            psi.Arguments = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS";
            psi.UseShellExecute = true;
            Process p = Process.Start(psi);
            if (p == null) throw new UpdateException("installer did not start");
            Log.Write("update: installer started (pid " + p.Id + ")");
        }

        public static void OpenReleasesPage()
        {
            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = ReleasesUrl;
            psi.UseShellExecute = true;
            Process.Start(psi);
        }
    }
}
