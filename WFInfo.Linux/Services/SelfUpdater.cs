using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using WFInfo.Services;

namespace WFInfo.Linux.Services
{
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public static class SelfUpdater
    {
        private const string ReleasesApiUrl = "https://api.github.com/repos/wuuthradd/WFInfo-Linux/releases";

        private const UnixFileMode ExecutableMode =
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

        public static bool IsAppImage =>
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("APPIMAGE")) &&
            AppContext.BaseDirectory.Contains("/.mount_");

        public static async Task<string> PerformUpdate(string targetVersion)
        {
            string tempDir = null;
            try
            {
                AppMain.AddLog($"Self-update: starting update to {targetVersion}");

                using var client = new HttpClient();
                client.DefaultRequestHeaders.UserAgent.ParseAdd("WFInfo/" + AppMain.BuildVersion);

                string json = await client.GetStringAsync(ReleasesApiUrl);
                var releases = JArray.Parse(json);

                string assetUrl = null;
                string assetDigest = null;
                string assetName = IsAppImage ? "WFInfo.AppImage" : "WFInfo-linux-x64.tar.gz";

                foreach (JObject release in releases)
                {
                    string tag = release["tag_name"]?.ToString()?.TrimStart('v');
                    if (tag != targetVersion) continue;

                    if (release["assets"] is JArray assets)
                    {
                        foreach (JObject asset in assets)
                        {
                            if (asset["name"]?.ToString() == assetName)
                            {
                                assetUrl = asset["browser_download_url"]?.ToString();
                                assetDigest = asset["digest"]?.ToString();
                                break;
                            }
                        }
                    }
                    break;
                }

                if (assetUrl == null)
                    return $"Release asset '{assetName}' not found for version {targetVersion}";

                byte[] expectedHash = ParseSha256Digest(assetDigest);
                if (expectedHash == null)
                {
                    AppMain.AddLog($"Self-update: missing or invalid SHA-256 digest for {assetName}");
                    return $"GitHub did not provide a valid SHA-256 checksum for '{assetName}'. Update not installed.";
                }

                AppMain.AddLog($"Self-update: downloading {assetUrl}");

                tempDir = Directory.CreateTempSubdirectory("wfinfo-update-").FullName;
                string tempFile = Path.Combine(tempDir, assetName);

                if (!await DownloadAndVerifyAsync(client, assetUrl, tempFile, expectedHash))
                {
                    AppMain.AddLog($"Self-update: SHA-256 mismatch for {assetName}");
                    return $"SHA-256 checksum mismatch for '{assetName}'. Update not installed.";
                }

                AppMain.AddLog($"Self-update: SHA-256 verified for {assetName}");

                if (IsAppImage)
                    return InstallAppImage(tempFile, tempDir);
                else
                    return InstallTarball(tempFile, tempDir);
            }
            catch (UnauthorizedAccessException)
            {
                AppMain.AddLog("Self-update failed: permission denied");
                return "Permission denied, cannot write to install directory";
            }
            catch (HttpRequestException ex)
            {
                AppMain.AddLog($"Self-update failed: {ex.Message}");
                return "Download failed, check your internet connection";
            }
            catch (Exception ex)
            {
                AppMain.AddLog($"Self-update failed: {ex.Message}");
                return ex.Message;
            }
            finally
            {
                if (tempDir != null)
                    CleanupTemp(tempDir);
            }
        }

        internal static byte[] ParseSha256Digest(string digest)
        {
            const string prefix = "sha256:";
            if (digest == null || digest.Length != prefix.Length + 64 ||
                !digest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return null;

            try
            {
                return Convert.FromHexString(digest.AsSpan(prefix.Length));
            }
            catch (FormatException)
            {
                return null;
            }
        }

        internal static async Task<bool> DownloadAndVerifyAsync(
            HttpClient client, string assetUrl, string tempFile, byte[] expectedHash)
        {
            using var response = await client.GetAsync(assetUrl);
            response.EnsureSuccessStatusCode();

            // Verify the exact bytes saved for installation, not a separate download.
            await using var file = new FileStream(tempFile, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            await response.Content.CopyToAsync(file);
            await file.FlushAsync();
            file.Position = 0;
            byte[] actualHash = await SHA256.HashDataAsync(file);
            return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
        }

        private static string InstallAppImage(string tempFile, string tempDir)
        {
            string appImagePath = Environment.GetEnvironmentVariable("APPIMAGE");
            if (string.IsNullOrEmpty(appImagePath))
                return "Could not determine AppImage path";

            AppMain.AddLog($"Self-update: replacing AppImage at {appImagePath}");

            ApplyAppImage(tempFile, appImagePath);
            CleanupTemp(tempDir);

            Relaunch(appImagePath);
            return null;
        }

        internal static void ApplyAppImage(string tempFile, string appImagePath)
        {
            if (!File.Exists(appImagePath))
                throw new FileNotFoundException("Could not find the installed AppImage", appImagePath);

            // The download may be on another filesystem. Finish moving and chmod first.
            string staged = Path.Combine(Path.GetDirectoryName(appImagePath),
                ".wfinfo-update-" + Guid.NewGuid().ToString("N"));
            try
            {
                File.Move(tempFile, staged);
                if (new FileInfo(staged) is not { Exists: true, LinkTarget: null, Length: > 0 })
                    throw new InvalidDataException("Invalid AppImage update");
                File.SetUnixFileMode(staged, ExecutableMode);
                File.Move(staged, appImagePath, overwrite: true);
            }
            finally
            {
                try { File.Delete(staged); } catch { }
            }
        }

        private static string InstallTarball(string tempFile, string tempDir)
        {
            string baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            string installRoot = Path.GetDirectoryName(baseDir);

            if (installRoot == null)
                return "Could not determine install directory";

            AppMain.AddLog($"Self-update: extracting tarball, install root: {installRoot}");

            ApplyTarball(tempFile, installRoot);
            CleanupTemp(tempDir);

            Relaunch(Path.Combine(installRoot, "WFInfo"));
            return null;
        }

        internal static void ApplyTarball(string tempFile, string installRoot)
        {
            // Stay on the install filesystem and never reuse an earlier recovery directory.
            string stagingDir = Path.Combine(installRoot, ".wfinfo-update-" + Guid.NewGuid().ToString("N"));
            string extractDir = Path.Combine(stagingDir, "extracted");
            string newContentDir = Path.Combine(extractDir, "WFInfo-linux-x64");
            string newLib = Path.Combine(newContentDir, "lib");
            string newLauncher = Path.Combine(newContentDir, "WFInfo");
            string mainBinary = Path.Combine(newLib, "WFInfo.Linux");
            string backupLib = Path.Combine(stagingDir, "lib.backup");
            string libDir = Path.Combine(installRoot, "lib");
            string launcherPath = Path.Combine(installRoot, "WFInfo");

            bool backedUpLib = false;
            bool installedLib = false;
            bool keepStaging = false;
            try
            {
                Directory.CreateDirectory(extractDir);
                var psi = new ProcessStartInfo("tar")
                {
                    UseShellExecute = false,
                    ArgumentList = { "xzf", tempFile, "-C", extractDir }
                };
                using (var proc = Process.Start(psi))
                {
                    if (proc == null)
                        throw new IOException("Failed to start tar process");
                    proc.WaitForExit();
                    if (proc.ExitCode != 0)
                        throw new InvalidDataException("Failed to extract update archive");
                }

                if (new DirectoryInfo(newContentDir) is not { Exists: true, LinkTarget: null } ||
                    new DirectoryInfo(newLib) is not { Exists: true, LinkTarget: null } ||
                    new FileInfo(newLauncher) is not { Exists: true, LinkTarget: null, Length: > 0 } ||
                    new FileInfo(mainBinary) is not { Exists: true, LinkTarget: null, Length: > 0 })
                    throw new InvalidDataException("Invalid update archive structure");

                File.SetUnixFileMode(newLauncher, ExecutableMode);
                File.SetUnixFileMode(mainBinary, ExecutableMode);

                if (Directory.Exists(libDir))
                {
                    Directory.Move(libDir, backupLib);
                    backedUpLib = true;
                }
                Directory.Move(newLib, libDir);
                installedLib = true;

                // Commit last: the old launcher stays in place until this same-filesystem rename.
                File.Move(newLauncher, launcherPath, overwrite: true);
            }
            catch (Exception installError) when (backedUpLib || installedLib)
            {
                try
                {
                    if (installedLib)
                        Directory.Move(libDir, newLib);
                    if (backedUpLib)
                        Directory.Move(backupLib, libDir);
                }
                catch (Exception rollbackError)
                {
                    keepStaging = true;
                    throw new IOException($"Update failed: {installError.Message}. Rollback failed: {rollbackError.Message}. " +
                        $"Recovery files retained in {stagingDir}", new AggregateException(installError, rollbackError));
                }
                throw;
            }
            finally
            {
                if (!keepStaging)
                    CleanupTemp(stagingDir);
            }
        }

        private static void CleanupTemp(string tempDir)
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }

        private static void Relaunch(string path)
        {
            AppMain.AddLog($"Self-update: relaunching from {path}");
            AppMain.FlushLog();

            // Release the single-instance lock before relaunch
            string lockPath = Path.Combine(PlatformPaths.AppDataPath, "wfinfo.lock");
            try
            {
                Program.ReleaseLock();
                File.Delete(lockPath);
            }
            catch { }

            Process.Start(new ProcessStartInfo(path)
            {
                UseShellExecute = false
            });
            Environment.Exit(0);
        }
    }
}
