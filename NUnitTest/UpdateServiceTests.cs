using NUnit.Framework;
using ShaoLu.Models;
using ShaoLu.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace NUnitTest
{
    /// <summary>共享目录更新：清单解析、版本比较、推迟/跳过策略、更新包准备与校验。</summary>
    [TestFixture]
    public class UpdateServiceTests
    {
        private string _tempDir;

        [SetUp]
        public void SetUp()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "AutoShaoLuUpdateTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        [TearDown]
        public void TearDown()
        {
            try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
        }

        private string WriteManifest(string version, string package = "AutoShaoLu_test.zip", string notes = "更新说明")
        {
            string manifestPath = Path.Combine(_tempDir, "update.json");
            string json = JsonSerializer.Serialize(new UpdateManifest
            {
                Version = version,
                Package = package,
                Sha256 = new string('A', 64),
                Size = 10,
                PublishedAt = "2026-12-23T18:00:00+08:00",
                Notes = notes
            });
            File.WriteAllText(manifestPath, json, new UTF8Encoding(false));
            return manifestPath;
        }

        [Test]
        public async System.Threading.Tasks.Task Manifest_SameVersion_IsUpToDate()
        {
            string manifest = WriteManifest("0.8.1.2645");
            var result = await UpdateService.CheckManifestAsync(
                manifest, new Version(0, 8, 1, 2645), new UpdateSettingsModel(), manual: false);

            Assert.That(result.Status, Is.EqualTo(UpdateCheckStatus.UpToDate));
            Assert.That(result.LatestVersion, Is.EqualTo("0.8.1.2645"));
        }

        [Test]
        public async System.Threading.Tasks.Task Manifest_NewerVersion_IsAvailableWithNotes()
        {
            string manifest = WriteManifest("0.8.1.2645", notes: "这是一条更新说明");
            File.WriteAllBytes(Path.Combine(_tempDir, "AutoShaoLu_test.zip"), new byte[] { 1, 2, 3 });

            var result = await UpdateService.CheckManifestAsync(
                manifest, new Version(0, 8, 1, 2644), new UpdateSettingsModel(), manual: false);

            Assert.That(result.Status, Is.EqualTo(UpdateCheckStatus.UpdateAvailable));
            Assert.That(result.Info, Is.Not.Null);
            Assert.That(result.Info.VersionText, Is.EqualTo("0.8.1.2645"));
            Assert.That(result.Info.Notes, Is.EqualTo("这是一条更新说明"));
            Assert.That(result.Info.PackageFileName, Is.EqualTo("AutoShaoLu_test.zip"));
        }

        [Test]
        public async System.Threading.Tasks.Task Manifest_Postponed_OnlySuppressesAutomaticCheck()
        {
            string manifest = WriteManifest("0.8.1.2645");
            File.WriteAllBytes(Path.Combine(_tempDir, "AutoShaoLu_test.zip"), new byte[] { 1, 2, 3 });
            var prefs = new UpdateSettingsModel { PostponeUntilUtc = DateTime.UtcNow.AddHours(1) };

            var auto = await UpdateService.CheckManifestAsync(manifest, new Version(0, 8, 1, 2644), prefs, manual: false);
            var manual = await UpdateService.CheckManifestAsync(manifest, new Version(0, 8, 1, 2644), prefs, manual: true);

            Assert.That(auto.Status, Is.EqualTo(UpdateCheckStatus.Postponed));
            Assert.That(manual.Status, Is.EqualTo(UpdateCheckStatus.UpdateAvailable));
        }

        [Test]
        public async System.Threading.Tasks.Task Manifest_ExpiredPostpone_IsAvailableAgain()
        {
            string manifest = WriteManifest("0.8.1.2645");
            File.WriteAllBytes(Path.Combine(_tempDir, "AutoShaoLu_test.zip"), new byte[] { 1, 2, 3 });
            var prefs = new UpdateSettingsModel { PostponeUntilUtc = DateTime.UtcNow.AddHours(-1) };

            var result = await UpdateService.CheckManifestAsync(manifest, new Version(0, 8, 1, 2644), prefs, manual: false);

            Assert.That(result.Status, Is.EqualTo(UpdateCheckStatus.UpdateAvailable));
        }

        [Test]
        public async System.Threading.Tasks.Task Manifest_SkippedVersion_OnlySuppressesAutomaticCheck()
        {
            string manifest = WriteManifest("0.8.1.2645");
            File.WriteAllBytes(Path.Combine(_tempDir, "AutoShaoLu_test.zip"), new byte[] { 1, 2, 3 });
            var prefs = new UpdateSettingsModel { SkippedVersion = "0.8.1.2645" };

            var auto = await UpdateService.CheckManifestAsync(manifest, new Version(0, 8, 1, 2644), prefs, manual: false);
            var manual = await UpdateService.CheckManifestAsync(manifest, new Version(0, 8, 1, 2644), prefs, manual: true);

            Assert.That(auto.Status, Is.EqualTo(UpdateCheckStatus.Skipped));
            Assert.That(manual.Status, Is.EqualTo(UpdateCheckStatus.UpdateAvailable));
        }

        [Test]
        public async System.Threading.Tasks.Task Manifest_PackagePathTraversal_IsRejected()
        {
            string manifest = WriteManifest("0.8.1.2645", package: "../evil.zip");

            var result = await UpdateService.CheckManifestAsync(
                manifest, new Version(0, 8, 1, 2644), new UpdateSettingsModel(), manual: true);

            Assert.That(result.Status, Is.EqualTo(UpdateCheckStatus.Error));
            Assert.That(result.Error, Does.Contain("package"));
        }

        [Test]
        public async System.Threading.Tasks.Task Manifest_MissingPackage_IsReportedAsError()
        {
            string manifest = WriteManifest("0.8.1.2645", package: "not-found.zip");

            var result = await UpdateService.CheckManifestAsync(
                manifest, new Version(0, 8, 1, 2644), new UpdateSettingsModel(), manual: true);

            Assert.That(result.Status, Is.EqualTo(UpdateCheckStatus.Error));
            Assert.That(result.Error, Does.Contain("不存在"));
        }

        [Test]
        public async System.Threading.Tasks.Task Manifest_InvalidJsonOrVersion_IsReportedAsError()
        {
            string manifest = Path.Combine(_tempDir, "update.json");
            File.WriteAllText(manifest, "{ not json", Encoding.UTF8);
            var badJson = await UpdateService.CheckManifestAsync(
                manifest, new Version(0, 8, 1, 2644), new UpdateSettingsModel(), manual: true);
            Assert.That(badJson.Status, Is.EqualTo(UpdateCheckStatus.Error));

            WriteManifest("not-a-version");
            var badVersion = await UpdateService.CheckManifestAsync(
                manifest, new Version(0, 8, 1, 2644), new UpdateSettingsModel(), manual: true);
            Assert.That(badVersion.Status, Is.EqualTo(UpdateCheckStatus.Error));
            Assert.That(badVersion.Error, Does.Contain("version"));
        }

        [Test]
        public async System.Threading.Tasks.Task Prepare_ExtractsPackageRootAndVerifiesHash()
        {
            string packageDir = Path.Combine(_tempDir, "build", "AutoShaoLu_0.9.0.0");
            Directory.CreateDirectory(packageDir);
            File.WriteAllText(Path.Combine(packageDir, "ShaoLu.exe"), "dummy");
            File.WriteAllText(Path.Combine(packageDir, "AcbelBridge.exe"), "dummy");
            string zipPath = Path.Combine(_tempDir, "AutoShaoLu_0.9.0.0.zip");
            ZipFile.CreateFromDirectory(Path.Combine(_tempDir, "build"), zipPath);
            string hash = UpdateService.ComputeSha256(zipPath);

            var info = new UpdateInfo
            {
                Version = new Version(0, 9, 0, 0),
                VersionText = "0.9.0.0",
                PackagePath = zipPath,
                PackageFileName = Path.GetFileName(zipPath),
                Sha256 = hash,
                Size = new FileInfo(zipPath).Length,
                Notes = "notes"
            };

            PreparedUpdate prepared = await UpdateService.PrepareUpdateCoreAsync(info, CancellationToken.None, verifyPackageVersion: false);
            try
            {
                Assert.That(Path.GetFileName(prepared.ExtractedRoot), Is.EqualTo("AutoShaoLu_0.9.0.0"));
                Assert.That(File.Exists(Path.Combine(prepared.ExtractedRoot, "ShaoLu.exe")), Is.True);
                Assert.That(File.Exists(Path.Combine(prepared.ExtractedRoot, "AcbelBridge.exe")), Is.True);
                Assert.That(prepared.Sha256, Is.EqualTo(hash));
                Assert.That(prepared.WorkRoot, Does.StartWith(Path.GetTempPath()));
            }
            finally
            {
                try { if (Directory.Exists(prepared.WorkRoot)) Directory.Delete(prepared.WorkRoot, true); } catch { }
            }
        }

        [Test]
        public async System.Threading.Tasks.Task Prepare_HashMismatch_Throws()
        {
            string packageDir = Path.Combine(_tempDir, "build", "AutoShaoLu_0.9.0.0");
            Directory.CreateDirectory(packageDir);
            File.WriteAllText(Path.Combine(packageDir, "ShaoLu.exe"), "dummy");
            string zipPath = Path.Combine(_tempDir, "AutoShaoLu_0.9.0.0.zip");
            ZipFile.CreateFromDirectory(Path.Combine(_tempDir, "build"), zipPath);
            var info = new UpdateInfo
            {
                Version = new Version(0, 9, 0, 0),
                VersionText = "0.9.0.0",
                PackagePath = zipPath,
                Sha256 = new string('0', 64),
                Size = new FileInfo(zipPath).Length
            };

            bool threw = false;
            try
            {
                await UpdateService.PrepareUpdateCoreAsync(info, CancellationToken.None, verifyPackageVersion: false);
            }
            catch (InvalidDataException)
            {
                threw = true;
            }
            Assert.That(threw, Is.True, "SHA256 不一致时必须拒绝更新包");
        }

        [Test]
        public async System.Threading.Tasks.Task Prepare_ReportsDownloadAndExtractionProgress()
        {
            string packageDir = Path.Combine(_tempDir, "build", "AutoShaoLu_0.9.0.0");
            Directory.CreateDirectory(packageDir);
            File.WriteAllText(Path.Combine(packageDir, "ShaoLu.exe"), "dummy");
            File.WriteAllBytes(Path.Combine(packageDir, "payload.bin"), new byte[700 * 1024]);
            string zipPath = Path.Combine(_tempDir, "AutoShaoLu_0.9.0.0.zip");
            ZipFile.CreateFromDirectory(Path.Combine(_tempDir, "build"), zipPath);
            var info = new UpdateInfo
            {
                Version = new Version(0, 9, 0, 0),
                VersionText = "0.9.0.0",
                PackagePath = zipPath,
                PackageFileName = Path.GetFileName(zipPath),
                Sha256 = UpdateService.ComputeSha256(zipPath),
                Size = new FileInfo(zipPath).Length
            };

            var reports = new ProgressCollector();
            PreparedUpdate prepared = await UpdateService.PrepareUpdateCoreAsync(
                info, CancellationToken.None, verifyPackageVersion: false, progress: reports);
            try
            {
                Assert.That(reports.Items, Has.Some.Matches<UpdateProgress>(p => p.Stage == UpdateProgressStage.Downloading && p.Percent > 0));
                Assert.That(reports.Items, Has.Some.Matches<UpdateProgress>(p => p.Stage == UpdateProgressStage.Verifying));
                Assert.That(reports.Items, Has.Some.Matches<UpdateProgress>(p => p.Stage == UpdateProgressStage.Extracting && p.FilesTotal > 0));
                Assert.That(reports.Items.Last().Stage, Is.EqualTo(UpdateProgressStage.Done));
            }
            finally
            {
                try { if (Directory.Exists(prepared.WorkRoot)) Directory.Delete(prepared.WorkRoot, true); } catch { }
            }
        }

        [Test]
        public async System.Threading.Tasks.Task OcrExtension_ManifestFields_AreReadAndValidated()
        {
            string zipPath = Path.Combine(_tempDir, "AutoShaoLu_OcrExtension.zip");
            File.WriteAllBytes(zipPath, new byte[] { 1, 2, 3, 4 });
            string manifestPath = Path.Combine(_tempDir, "update.json");
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(new UpdateManifest
            {
                Version = "0.8.1.2647",
                OcrExtension = "AutoShaoLu_OcrExtension.zip",
                OcrExtensionSha256 = UpdateService.ComputeSha256(zipPath),
                OcrExtensionSize = 4
            }), new UTF8Encoding(false));

            OcrExtensionPackageInfo info = await UpdateService.GetOcrExtensionInfoAsync(null, manifestPath);

            Assert.That(info.PackageFileName, Is.EqualTo("AutoShaoLu_OcrExtension.zip"));
            Assert.That(info.PackagePath, Is.EqualTo(zipPath));
            Assert.That(info.Size, Is.EqualTo(4));
        }

        [Test]
        public async System.Threading.Tasks.Task OcrExtension_ManifestWithoutExtension_Throws()
        {
            string manifestPath = WriteManifest("0.8.1.2647");
            bool threw = false;
            try
            {
                await UpdateService.GetOcrExtensionInfoAsync(null, manifestPath);
            }
            catch (InvalidDataException)
            {
                threw = true;
            }
            Assert.That(threw, Is.True);
        }

        [Test]
        public async System.Threading.Tasks.Task OcrExtension_Download_ReportsProgressAndVerifiesHash()
        {
            string sourceDir = Path.Combine(_tempDir, "src");
            Directory.CreateDirectory(sourceDir);
            File.WriteAllBytes(Path.Combine(sourceDir, "payload.bin"), new byte[700 * 1024]);
            string zipPath = Path.Combine(_tempDir, "AutoShaoLu_OcrExtension.zip");
            ZipFile.CreateFromDirectory(sourceDir, zipPath);
            var info = new OcrExtensionPackageInfo
            {
                PackagePath = zipPath,
                PackageFileName = Path.GetFileName(zipPath),
                Sha256 = UpdateService.ComputeSha256(zipPath),
                Size = new FileInfo(zipPath).Length
            };

            var reports = new ProgressCollector();
            DownloadedOcrExtension downloaded = await UpdateService.DownloadOcrExtensionAsync(info, reports);
            try
            {
                Assert.That(downloaded.ZipPath, Does.EndWith("AutoShaoLu_OcrExtension.zip"));
                Assert.That(File.Exists(downloaded.ZipPath), Is.True);
                Assert.That(downloaded.Sha256, Is.EqualTo(info.Sha256));
                Assert.That(reports.Items, Has.Some.Matches<UpdateProgress>(p => p.Stage == UpdateProgressStage.Downloading && p.Percent > 0));
                Assert.That(reports.Items, Has.Some.Matches<UpdateProgress>(p => p.Stage == UpdateProgressStage.Verifying));
            }
            finally
            {
                try { if (Directory.Exists(downloaded.WorkRoot)) Directory.Delete(downloaded.WorkRoot, true); } catch { }
            }
        }

        private sealed class ProgressCollector : IProgress<UpdateProgress>
        {
            private readonly object _gate = new object();
            private readonly List<UpdateProgress> _items = new List<UpdateProgress>();
            public List<UpdateProgress> Items { get { lock (_gate) return new List<UpdateProgress>(_items); } }
            public void Report(UpdateProgress value) { lock (_gate) _items.Add(value); }
        }
    }
}
