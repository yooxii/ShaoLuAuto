using ShaoLu.Models;
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ShaoLu.Services
{
    public sealed class UpdateManifest
    {
        public string Version { get; set; } = string.Empty;
        public string Package { get; set; } = string.Empty;
        public string Sha256 { get; set; } = string.Empty;
        public long Size { get; set; }
        public string PublishedAt { get; set; } = string.Empty;
        public string Notes { get; set; } = string.Empty;
        public string OcrExtension { get; set; } = string.Empty;
        public string OcrExtensionSha256 { get; set; } = string.Empty;
        public long OcrExtensionSize { get; set; }
    }

    public sealed class UpdateInfo
    {
        public Version Version { get; set; }
        public string VersionText { get; set; } = string.Empty;
        public string PackagePath { get; set; } = string.Empty;
        public string PackageFileName { get; set; } = string.Empty;
        public string Sha256 { get; set; } = string.Empty;
        public long Size { get; set; }
        public string PublishedAt { get; set; } = string.Empty;
        public string Notes { get; set; } = string.Empty;
    }

    public enum UpdateCheckStatus
    {
        UpToDate,
        UpdateAvailable,
        Postponed,
        Skipped,
        Error
    }

    public sealed class UpdateCheckResult
    {
        public UpdateCheckStatus Status { get; set; }
        public Version CurrentVersion { get; set; }
        public string LatestVersion { get; set; } = string.Empty;
        public UpdateInfo Info { get; set; }
        public string Error { get; set; } = string.Empty;
    }

    public sealed class PreparedUpdate
    {
        public string VersionText { get; set; } = string.Empty;
        public string WorkRoot { get; set; } = string.Empty;
        public string ExtractedRoot { get; set; } = string.Empty;
        public string PackagePath { get; set; } = string.Empty;
        public string Sha256 { get; set; } = string.Empty;
    }

    public sealed class OcrExtensionPackageInfo
    {
        public string PackagePath { get; set; } = string.Empty;
        public string PackageFileName { get; set; } = string.Empty;
        public string Sha256 { get; set; } = string.Empty;
        public long Size { get; set; }
    }

    public sealed class DownloadedOcrExtension
    {
        public string ZipPath { get; set; } = string.Empty;
        public string WorkRoot { get; set; } = string.Empty;
        public string Sha256 { get; set; } = string.Empty;
    }

    public enum UpdateProgressStage
    {
        Downloading,
        Verifying,
        Extracting,
        Done
    }

    public sealed class UpdateProgress
    {
        public UpdateProgressStage Stage { get; set; }
        public long BytesDone { get; set; }
        public long TotalBytes { get; set; }
        public int FilesDone { get; set; }
        public int FilesTotal { get; set; }

        /// <summary>0~100；总量未知或校验阶段返回 0，由界面按阶段处理。</summary>
        public double Percent
        {
            get
            {
                if (Stage == UpdateProgressStage.Done) return 100;
                if (TotalBytes <= 0) return 0;
                return Math.Max(0, Math.Min(100, BytesDone * 100.0 / TotalBytes));
            }
        }
    }

    /// <summary>
    /// 共享目录更新：读取 update.json，比较版本、校验安装包、在当前程序退出后覆盖文件并重新启动。
    /// 更新包不覆盖用户数据（设置、工程、扩展目录、日志等都不在安装包内）。
    /// </summary>
    public static class UpdateService
    {
        /// <summary>测试版共享目录中的更新清单（可由环境变量 AUTOSHAOLU_UPDATE_MANIFEST 或设置覆盖）</summary>
        public const string DefaultManifestPath =
            @"\\bnt56\品保部\ORT實驗資料\21. ORT Programs\6. AutoShaoLu\测试版\update.json";

        public const string ManifestOverrideEnvVar = "AUTOSHAOLU_UPDATE_MANIFEST";

        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        public static string ResolveManifestPath(AppSettings settings)
        {
            string env = Environment.GetEnvironmentVariable(ManifestOverrideEnvVar);
            if (!string.IsNullOrWhiteSpace(env)) return env.Trim();
            string configured = settings?.Update?.ManifestPath;
            if (!string.IsNullOrWhiteSpace(configured)) return configured.Trim();
            return DefaultManifestPath;
        }

        public static Version GetCurrentVersion()
        {
            return NormalizeVersion(Assembly.GetExecutingAssembly().GetName().Version);
        }

        internal static Version NormalizeVersion(Version value)
        {
            if (value == null) return new Version(0, 0, 0, 0);
            return new Version(
                Math.Max(value.Major, 0),
                Math.Max(value.Minor, 0),
                Math.Max(value.Build, 0),
                Math.Max(value.Revision, 0));
        }

        internal static Version ParseVersion(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            return Version.TryParse(text.Trim(), out Version parsed) ? NormalizeVersion(parsed) : null;
        }

        /// <summary>读取清单并判断是否有更新。manual=true 时忽略「稍后提醒」与「跳过此版本」。</summary>
        public static async Task<UpdateCheckResult> CheckForUpdateAsync(AppSettings settings, bool manual, string manifestOverride = null)
        {
            string manifestPath = string.IsNullOrWhiteSpace(manifestOverride)
                ? ResolveManifestPath(settings)
                : manifestOverride;
            return await CheckManifestAsync(
                manifestPath,
                GetCurrentVersion(),
                settings?.Update ?? new UpdateSettingsModel(),
                manual).ConfigureAwait(false);
        }

        /// <summary>
        /// 读取清单中的 OCR 扩展包信息（extensions\\Ocr 的下载地址固定在同一共享目录）。
        /// </summary>
        public static async Task<OcrExtensionPackageInfo> GetOcrExtensionInfoAsync(AppSettings settings, string manifestOverride = null)
        {
            string manifestPath = string.IsNullOrWhiteSpace(manifestOverride)
                ? ResolveManifestPath(settings)
                : manifestOverride;
            if (string.IsNullOrWhiteSpace(manifestPath))
                throw new InvalidOperationException("未配置更新清单路径。");

            string json = await Task.Run(() => File.ReadAllText(manifestPath, Encoding.UTF8)).ConfigureAwait(false);
            var manifest = JsonSerializer.Deserialize<UpdateManifest>(json, JsonOptions);
            if (manifest == null)
                throw new InvalidDataException("update.json 内容为空或格式不正确。");

            string fileName = Path.GetFileName(manifest.OcrExtension);
            if (string.IsNullOrWhiteSpace(fileName) ||
                !string.Equals(fileName, manifest.OcrExtension, StringComparison.Ordinal))
            {
                throw new InvalidDataException("update.json 未提供有效的 OCR 扩展包（ocrExtension）。");
            }

            string manifestDir = Path.GetDirectoryName(Path.GetFullPath(manifestPath));
            string packagePath = Path.Combine(manifestDir, fileName);
            if (!File.Exists(packagePath))
                throw new FileNotFoundException("更新清单指向的 OCR 扩展包不存在：" + packagePath, packagePath);

            return new OcrExtensionPackageInfo
            {
                PackagePath = packagePath,
                PackageFileName = fileName,
                Sha256 = (manifest.OcrExtensionSha256 ?? string.Empty).Trim(),
                Size = manifest.OcrExtensionSize
            };
        }

        /// <summary>
        /// 将 OCR 扩展包从共享目录复制到临时目录，校验大小与 SHA256，并上报下载进度。
        /// 调用方安装完成后需删除返回对象的 WorkRoot。
        /// </summary>
        public static async Task<DownloadedOcrExtension> DownloadOcrExtensionAsync(
            OcrExtensionPackageInfo info,
            IProgress<UpdateProgress> progress = null,
            CancellationToken cancellationToken = default)
        {
            if (info == null) throw new ArgumentNullException(nameof(info));
            if (string.IsNullOrWhiteSpace(info.PackagePath) || !File.Exists(info.PackagePath))
                throw new FileNotFoundException("找不到 OCR 扩展包：" + info.PackagePath, info.PackagePath);

            string workRoot = Path.Combine(
                Path.GetTempPath(),
                "AutoShaoLuOcrDownload",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(workRoot);
            string localZip = Path.Combine(workRoot, info.PackageFileName);
            try
            {
                progress?.Report(new UpdateProgress
                {
                    Stage = UpdateProgressStage.Downloading,
                    BytesDone = 0,
                    TotalBytes = info.Size > 0 ? info.Size : new FileInfo(info.PackagePath).Length
                });
                await CopyFileAsync(info.PackagePath, localZip, cancellationToken, progress).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();

                progress?.Report(new UpdateProgress
                {
                    Stage = UpdateProgressStage.Verifying,
                    BytesDone = new FileInfo(localZip).Length,
                    TotalBytes = new FileInfo(localZip).Length
                });

                var localFile = new FileInfo(localZip);
                if (info.Size > 0 && localFile.Length != info.Size)
                    throw new InvalidDataException($"OCR 扩展包大小不一致（清单 {info.Size} 字节，实际 {localFile.Length} 字节）。");

                string actualHash = ComputeSha256(localZip);
                if (!string.IsNullOrWhiteSpace(info.Sha256) &&
                    !string.Equals(actualHash, info.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"OCR 扩展包 SHA256 校验失败（实际 {actualHash}）。");
                }

                return new DownloadedOcrExtension
                {
                    ZipPath = localZip,
                    WorkRoot = workRoot,
                    Sha256 = actualHash
                };
            }
            catch
            {
                TryDeleteDirectory(workRoot);
                throw;
            }
        }

        internal static async Task<UpdateCheckResult> CheckManifestAsync(
            string manifestPath,
            Version currentVersion,
            UpdateSettingsModel preferences,
            bool manual)
        {
            currentVersion = NormalizeVersion(currentVersion);
            preferences ??= new UpdateSettingsModel();
            var result = new UpdateCheckResult
            {
                CurrentVersion = currentVersion
            };

            try
            {
                if (string.IsNullOrWhiteSpace(manifestPath))
                    throw new InvalidOperationException("未配置更新清单路径。");

                string json = await Task.Run(() => File.ReadAllText(manifestPath, Encoding.UTF8)).ConfigureAwait(false);
                var manifest = JsonSerializer.Deserialize<UpdateManifest>(json, JsonOptions);
                if (manifest == null)
                    throw new InvalidDataException("update.json 内容为空或格式不正确。");

                Version latest = ParseVersion(manifest.Version);
                if (latest == null)
                    throw new InvalidDataException("update.json 的 version 不是合法版本号：" + (manifest.Version ?? string.Empty));

                result.LatestVersion = FormatVersion(latest);
                if (latest <= currentVersion)
                {
                    result.Status = UpdateCheckStatus.UpToDate;
                    return result;
                }

                if (!manual)
                {
                    Version skipped = ParseVersion(preferences.SkippedVersion);
                    if (skipped != null && skipped == latest)
                    {
                        result.Status = UpdateCheckStatus.Skipped;
                        return result;
                    }

                    DateTime? postpone = preferences.PostponeUntilUtc;
                    if (postpone.HasValue && ToUtc(postpone.Value) > DateTime.UtcNow)
                    {
                        result.Status = UpdateCheckStatus.Postponed;
                        return result;
                    }
                }

                string manifestDir = Path.GetDirectoryName(Path.GetFullPath(manifestPath));
                string fileName = Path.GetFileName(manifest.Package);
                if (string.IsNullOrWhiteSpace(fileName) ||
                    !string.Equals(fileName, manifest.Package, StringComparison.Ordinal))
                {
                    throw new InvalidDataException("update.json 的 package 必须是清单同目录下的文件名。");
                }

                string packagePath = Path.Combine(manifestDir, fileName);
                if (!File.Exists(packagePath))
                    throw new FileNotFoundException("更新清单指向的安装包不存在：" + packagePath, packagePath);

                result.Info = new UpdateInfo
                {
                    Version = latest,
                    VersionText = result.LatestVersion,
                    PackagePath = packagePath,
                    PackageFileName = fileName,
                    Sha256 = (manifest.Sha256 ?? string.Empty).Trim(),
                    Size = manifest.Size,
                    PublishedAt = manifest.PublishedAt ?? string.Empty,
                    Notes = manifest.Notes ?? string.Empty
                };
                result.Status = UpdateCheckStatus.UpdateAvailable;
                return result;
            }
            catch (Exception ex)
            {
                result.Status = UpdateCheckStatus.Error;
                result.Error = ex.Message;
                Logger.Warn(ex, "Update check failed: {0}", manifestPath);
                return result;
            }
        }

        internal static string FormatVersion(Version value)
        {
            value = NormalizeVersion(value);
            return $"{value.Major}.{value.Minor}.{value.Build}.{value.Revision}";
        }

        private static DateTime ToUtc(DateTime value)
        {
            if (value.Kind == DateTimeKind.Utc) return value;
            if (value.Kind == DateTimeKind.Local) return value.ToUniversalTime();
            return DateTime.SpecifyKind(value, DateTimeKind.Utc);
        }

        /// <summary>把更新包复制到临时目录、校验并解压。不会改动当前程序目录。</summary>
        public static Task<PreparedUpdate> PrepareUpdateAsync(
            UpdateInfo info,
            IProgress<UpdateProgress> progress = null,
            CancellationToken cancellationToken = default)
        {
            return PrepareUpdateCoreAsync(info, cancellationToken, verifyPackageVersion: true, progress: progress);
        }

        internal static async Task<PreparedUpdate> PrepareUpdateCoreAsync(
            UpdateInfo info,
            CancellationToken cancellationToken,
            bool verifyPackageVersion,
            IProgress<UpdateProgress> progress = null)
        {
            if (info == null) throw new ArgumentNullException(nameof(info));
            if (string.IsNullOrWhiteSpace(info.PackagePath) || !File.Exists(info.PackagePath))
                throw new FileNotFoundException("找不到更新包：" + info.PackagePath, info.PackagePath);

            string safeVersion = string.Join("_", (info.VersionText ?? "update")
                .Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries));
            string workRoot = Path.Combine(
                Path.GetTempPath(),
                "AutoShaoLuUpdate",
                $"staging_{safeVersion}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(workRoot);
            string localZip = Path.Combine(workRoot, Path.GetFileName(info.PackagePath));

            try
            {
                progress?.Report(new UpdateProgress
                {
                    Stage = UpdateProgressStage.Downloading,
                    BytesDone = 0,
                    TotalBytes = info.Size > 0 ? info.Size : new FileInfo(info.PackagePath).Length
                });
                await CopyFileAsync(info.PackagePath, localZip, cancellationToken, progress).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();

                var localFile = new FileInfo(localZip);
                if (info.Size > 0 && localFile.Length != info.Size)
                {
                    throw new InvalidDataException(
                        $"更新包大小不一致（清单 {info.Size} 字节，实际 {localFile.Length} 字节）。");
                }

                progress?.Report(new UpdateProgress
                {
                    Stage = UpdateProgressStage.Verifying,
                    TotalBytes = info.Size > 0 ? info.Size : localFile.Length,
                    BytesDone = localFile.Length
                });
                string actualHash = ComputeSha256(localZip);
                if (!string.IsNullOrWhiteSpace(info.Sha256) &&
                    !string.Equals(actualHash, info.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"更新包 SHA256 校验失败（实际 {actualHash}）。");
                }

                string extractRoot = Path.Combine(workRoot, "extract");
                Directory.CreateDirectory(extractRoot);
                await ExtractZipAsync(localZip, extractRoot, progress, cancellationToken).ConfigureAwait(false);

                string packageRoot = FindExecutableRoot(extractRoot);
                if (packageRoot == null)
                    throw new InvalidDataException("更新包内找不到 ShaoLu.exe。");

                if (verifyPackageVersion)
                {
                    Version exeVersion = ParseVersion(
                        FileVersionInfo.GetVersionInfo(Path.Combine(packageRoot, "ShaoLu.exe")).FileVersion);
                    Version expected = info.Version ?? ParseVersion(info.VersionText);
                    if (exeVersion != null && expected != null && exeVersion != expected)
                    {
                        throw new InvalidDataException(
                            $"更新包里的 ShaoLu.exe 版本（{FormatVersion(exeVersion)}）与清单版本（{FormatVersion(expected)}）不一致。");
                    }
                }

                var prepared = new PreparedUpdate
                {
                    VersionText = info.VersionText,
                    WorkRoot = workRoot,
                    ExtractedRoot = packageRoot,
                    PackagePath = localZip,
                    Sha256 = actualHash
                };
                progress?.Report(new UpdateProgress { Stage = UpdateProgressStage.Done, BytesDone = 1, TotalBytes = 1 });
                return prepared;
            }
            catch
            {
                TryDeleteDirectory(workRoot);
                throw;
            }
        }

        private static async Task CopyFileAsync(
            string source,
            string destination,
            CancellationToken cancellationToken,
            IProgress<UpdateProgress> progress)
        {
            using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
            using (var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                long total = input.Length;
                long done = 0;
                long lastReported = 0;
                byte[] buffer = new byte[81920];
                int read;
                while ((read = await input.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await output.WriteAsync(buffer, 0, read, cancellationToken).ConfigureAwait(false);
                    done += read;
                    if (done - lastReported >= 262144 || done == total)
                    {
                        lastReported = done;
                        progress?.Report(new UpdateProgress
                        {
                            Stage = UpdateProgressStage.Downloading,
                            BytesDone = done,
                            TotalBytes = total
                        });
                    }
                }
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        private static async Task ExtractZipAsync(
            string zipPath,
            string extractRoot,
            IProgress<UpdateProgress> progress,
            CancellationToken cancellationToken)
        {
            string rootFull = Path.GetFullPath(extractRoot);
            if (!rootFull.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
                rootFull += Path.DirectorySeparatorChar;

            using (ZipArchive archive = ZipFile.OpenRead(zipPath))
            {
                var fileEntries = archive.Entries
                    .Where(e => !string.IsNullOrEmpty(e.Name))
                    .ToList();
                int filesTotal = fileEntries.Count;
                long totalBytes = fileEntries.Sum(e => e.Length);
                long bytesDone = 0;
                int filesDone = 0;

                progress?.Report(new UpdateProgress
                {
                    Stage = UpdateProgressStage.Extracting,
                    BytesDone = 0,
                    TotalBytes = totalBytes,
                    FilesDone = 0,
                    FilesTotal = filesTotal
                });

                foreach (ZipArchiveEntry entry in fileEntries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string destination = Path.GetFullPath(Path.Combine(extractRoot, entry.FullName));
                    if (!destination.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("更新包包含不安全的相对路径：" + entry.FullName);

                    string directory = Path.GetDirectoryName(destination);
                    if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

                    using (Stream input = entry.Open())
                    using (var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                    {
                        byte[] buffer = new byte[81920];
                        int read;
                        long lastReported = 0;
                        while ((read = await input.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false)) > 0)
                        {
                            await output.WriteAsync(buffer, 0, read, cancellationToken).ConfigureAwait(false);
                            bytesDone += read;
                            if (bytesDone - lastReported >= 262144)
                            {
                                lastReported = bytesDone;
                                progress?.Report(new UpdateProgress
                                {
                                    Stage = UpdateProgressStage.Extracting,
                                    BytesDone = bytesDone,
                                    TotalBytes = totalBytes,
                                    FilesDone = filesDone,
                                    FilesTotal = filesTotal
                                });
                            }
                        }
                    }
                    filesDone++;
                    progress?.Report(new UpdateProgress
                    {
                        Stage = UpdateProgressStage.Extracting,
                        BytesDone = bytesDone,
                        TotalBytes = totalBytes,
                        FilesDone = filesDone,
                        FilesTotal = filesTotal
                    });
                }
            }
        }

        /// <summary>上次已下载解压完成、用户选择了稍后重启时，复用这份准备好的更新。</summary>
        public static PreparedUpdate TryReusePreparedUpdate(AppSettings settings, UpdateInfo info)
        {
            if (settings?.Update == null || info == null) return null;
            var update = settings.Update;
            if (!string.Equals(update.PendingUpdateVersion, info.VersionText, StringComparison.OrdinalIgnoreCase))
                return null;
            string root = update.PendingUpdateExtractedRoot;
            string workRoot = update.PendingUpdateWorkRoot;
            if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(workRoot) ||
                !File.Exists(Path.Combine(root, "ShaoLu.exe")) || !Directory.Exists(workRoot))
                return null;
            Version exeVersion = ParseVersion(FileVersionInfo.GetVersionInfo(Path.Combine(root, "ShaoLu.exe")).FileVersion);
            Version expected = info.Version ?? ParseVersion(info.VersionText);
            if (exeVersion == null || expected == null || exeVersion != expected) return null;
            return new PreparedUpdate
            {
                VersionText = info.VersionText,
                WorkRoot = workRoot,
                ExtractedRoot = root,
                Sha256 = info.Sha256
            };
        }

        public static void RememberPendingUpdate(AppSettings settings, PreparedUpdate prepared)
        {
            if (settings?.Update == null || prepared == null) return;
            settings.Update.PendingUpdateVersion = prepared.VersionText;
            settings.Update.PendingUpdateExtractedRoot = prepared.ExtractedRoot;
            settings.Update.PendingUpdateWorkRoot = prepared.WorkRoot;
        }

        internal static string FindExecutableRoot(string extractRoot)
        {
            if (string.IsNullOrWhiteSpace(extractRoot) || !Directory.Exists(extractRoot)) return null;
            if (File.Exists(Path.Combine(extractRoot, "ShaoLu.exe"))) return extractRoot;

            foreach (string dir in Directory.GetDirectories(extractRoot))
            {
                if (File.Exists(Path.Combine(dir, "ShaoLu.exe"))) return dir;
            }

            return Directory.GetFiles(extractRoot, "ShaoLu.exe", SearchOption.AllDirectories)
                .Select(Path.GetDirectoryName)
                .FirstOrDefault();
        }

        internal static string ComputeSha256(string path)
        {
            using (var sha = SHA256.Create())
            using (var stream = File.OpenRead(path))
            {
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", string.Empty);
            }
        }

        /// <summary>
        /// 启动独立的 cmd 更新脚本：等当前进程退出 → robocopy 覆盖程序目录 → 重新启动程序。
        /// 用户数据/扩展/日志不在更新包内，覆盖时不会被删除。
        /// </summary>
        public static void StartApplyAndExit(PreparedUpdate prepared)
        {
            if (prepared == null) throw new ArgumentNullException(nameof(prepared));
            string exePath = Process.GetCurrentProcess().MainModule?.FileName;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
                throw new InvalidOperationException("找不到当前程序路径，无法自动更新。");

            string appDir = Path.GetDirectoryName(exePath);
            string stagingRoot = prepared.ExtractedRoot;
            if (!File.Exists(Path.Combine(stagingRoot, "ShaoLu.exe")))
                throw new InvalidOperationException("更新包目录缺少 ShaoLu.exe，无法更新。");

            int pid = Process.GetCurrentProcess().Id;
            string updateTemp = Path.Combine(Path.GetTempPath(), "AutoShaoLuUpdate");
            Directory.CreateDirectory(updateTemp);
            string scriptPath = Path.Combine(updateTemp, $"apply_{prepared.VersionText}_{Guid.NewGuid():N}.cmd");
            string logPath = Path.Combine(updateTemp, $"update_{prepared.VersionText}.log");

            string script = BuildUpdateScript(pid, stagingRoot, appDir, prepared.WorkRoot, logPath, Path.Combine(appDir, "ShaoLu.exe"));
            File.WriteAllText(scriptPath, script, Encoding.Default);

            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"),
                Arguments = "/c \"\"" + scriptPath + "\"\"",
                WorkingDirectory = updateTemp,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            Logger.Info("Starting updater: script={0}, from={1}, to={2}", scriptPath, stagingRoot, appDir);
            Process.Start(psi);
        }

        internal static string BuildUpdateScript(int pid, string sourceDir, string targetDir, string workRoot, string logPath, string targetExe)
        {
            string q(string value) => "\"" + (value ?? string.Empty).Replace("\"", string.Empty) + "\"";
            var sb = new StringBuilder();
            sb.AppendLine("@echo off");
            sb.AppendLine("setlocal EnableExtensions");
            sb.AppendLine("set \"WAIT_COUNT=0\"");
            sb.AppendLine(":wait_exit");
            sb.AppendLine($"tasklist /FI \"PID eq {pid}\" /NH 2>nul | find \"{pid}\" >nul");
            sb.AppendLine("if not errorlevel 1 (");
            sb.AppendLine("  set /a WAIT_COUNT+=1");
            sb.AppendLine("  if %WAIT_COUNT% GEQ 180 exit /b 2");
            sb.AppendLine("  ping -n 2 127.0.0.1 >nul");
            sb.AppendLine("  goto wait_exit");
            sb.AppendLine(")");
            sb.AppendLine($"robocopy {q(sourceDir)} {q(targetDir)} /E /R:5 /W:2 /NP /NFL /NDL /NJH /NJS /LOG:{q(logPath)}");
            sb.AppendLine("set \"ROBO_RC=%ERRORLEVEL%\"");
            sb.AppendLine("if %ROBO_RC% GEQ 8 goto failed");
            sb.AppendLine($"start \"\" {q(targetExe)}");
            sb.AppendLine($"rmdir /S /Q {q(workRoot)} >nul 2>nul");
            sb.AppendLine("del \"%~f0\" >nul 2>nul");
            sb.AppendLine("exit /b 0");
            sb.AppendLine(":failed");
            sb.AppendLine($"start \"\" {q(targetExe)}");
            sb.AppendLine("exit /b %ROBO_RC%");
            return sb.ToString();
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
                    Directory.Delete(path, true);
            }
            catch { /* 临时目录清理失败不影响主流程 */ }
        }
    }
}
