using ShaoLu.Services.Ocr;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using TesseractOCR;
using TesseractOCR.Enums;

namespace ShaoLu.OcrExtension
{
    /// <summary>
    /// 基于 TesseractOCR 的 OCR 引擎实现。
    ///
    /// 与主程序约定：主程序把屏幕区域截成位图后编码成 PNG 字节传进来，这里只负责识别文字。
    ///
    /// 一个必须处理的细节：TesseractOCR 的原生加载器（InteropDotNet）只按
    /// “当前工作目录\x64”和“程序目录\x64”找 tesseract55.dll / leptonica。
    /// 扩展放在 extensions\Ocr 下时这两处都不成立，因此调用前后把当前工作目录临时切到扩展目录，
    /// 调用完立刻还原（原生库只会解析一次，后续调用同样走这段保护，开销只有两次系统调用）。
    /// </summary>
    public sealed class TesseractOcrEngine : IOcrEngine
    {
        [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr LoadLibraryW(string path);

        /// <summary>识别语言：简体中文 + 英文（tessdata 里没有 chi_sim 时会退化为只识别英文）</summary>
        public const string PreferredLanguage = "chi_sim+eng";
        public const string FallbackLanguage = "eng";

        private readonly object _sync = new object();
        private readonly string _rootDir;
        private readonly string _tessDataPath;
        private Engine _engine;
        private string _language;
        private bool _disposed;
        private static readonly object DiagGate = new object();

        public TesseractOcrEngine()
        {
            _rootDir = Path.GetDirectoryName(typeof(TesseractOcrEngine).Assembly.Location);
            if (string.IsNullOrEmpty(_rootDir))
                throw new InvalidOperationException("OCR 扩展目录无法确定。");

            _tessDataPath = Path.Combine(_rootDir, "tessdata");
            if (!Directory.Exists(_tessDataPath))
                throw new InvalidOperationException(
                    $"OCR 扩展缺少语言数据目录：{_tessDataPath}（扩展包里的 tessdata 需要一起复制）。");

            if (!Directory.GetFiles(_tessDataPath, "*.traineddata").Any())
                throw new InvalidOperationException(
                    $"OCR 扩展的语言数据目录是空的：{_tessDataPath}（缺少 *.traineddata）。");

            string nativeDir = Path.Combine(_rootDir, "x64");
            if (!Directory.Exists(nativeDir))
                throw new InvalidOperationException(
                    $"OCR 扩展缺少原生库目录：{nativeDir}（需要 x64\\tesseract55.dll 与 x64\\leptonica-1.85.0.dll）。");

            EnsureVcRuntime(nativeDir);
            Diag("engine ctor begin: root=" + _rootDir + ", tessdata=" + _tessDataPath
                 + ", nativeDir=" + nativeDir + ", x64=" + Environment.Is64BitProcess
                 + ", os=" + Environment.OSVersion.VersionString);
            EnsureEngine();
            Diag("engine ctor done: language=" + _language);
        }

        /// <summary>
        /// Tesseract 5.5.2 的 tesseract55/leptonica 由 VS2022 编译，客户机若只有旧版
        /// msvcp140.dll 会在 BaseApiInit4 访问冲突（表现为卡死/闪退）。
        /// 先按全路径加载随扩展携带的新版 VC 运行库；没有携带时检查系统版本，
        /// 太旧则给出明确的“安装 VC++ 2015-2022 x64 运行库”提示，而不是让原生初始化崩溃。
        /// </summary>
        private void EnsureVcRuntime(string nativeDir)
        {
            // 依赖顺序：vcruntime -> msvcp/concrt
            string[] preloadOrder =
            {
                "vcruntime140.dll", "vcruntime140_1.dll", "vcruntime140_threads.dll", "concrt140.dll",
                "msvcp140.dll", "msvcp140_1.dll", "msvcp140_2.dll",
                "msvcp140_atomic_wait.dll", "msvcp140_codecvt_ids.dll"
            };
            int bundled = 0;
            foreach (string name in preloadOrder)
            {
                string path = Path.Combine(nativeDir, name);
                if (!File.Exists(path)) continue;
                bundled++;
                IntPtr h = LoadLibraryW(path);
                Diag("preload VC runtime: " + name + " -> " + (h != IntPtr.Zero ? "ok" : "failed win32=" + Marshal.GetLastWin32Error()));
            }

            if (bundled > 0) return;

            // 扩展包未携带运行库：检查系统 msvcp140.dll 是否达到 VS2022 所需版本（>= 14.30）
            try
            {
                string systemRuntime = Path.Combine(Environment.SystemDirectory, "msvcp140.dll");
                Version version = null;
                if (File.Exists(systemRuntime))
                {
                    string raw = FileVersionInfo.GetVersionInfo(systemRuntime).FileVersion;
                    if (!string.IsNullOrWhiteSpace(raw)) Version.TryParse(raw.Trim().Split(' ')[0], out version);
                }
                if (version != null && version.Major == 14 && version.Minor >= 30)
                {
                    Diag("system VC runtime ok: " + version);
                    return;
                }
                throw new InvalidOperationException(
                    "OCR 扩展需要 Microsoft Visual C++ 2015-2022 运行库（x64），当前系统 msvcp140.dll 版本为 "
                    + (version == null ? "未安装" : version.ToString())
                    + "。请安装最新的 vc_redist.x64.exe 后重试。");
            }
            catch (InvalidOperationException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Diag("check system VC runtime failed: " + ex.Message);
            }
        }

        public string Name => string.IsNullOrEmpty(_language)
            ? "Tesseract OCR"
            : $"Tesseract OCR [{_language}]";

        public string RecognizePng(byte[] pngBytes)
        {
            if (pngBytes == null || pngBytes.Length == 0)
                return string.Empty;

            lock (_sync)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(TesseractOcrEngine));
                EnsureEngine();

                return WithExtensionWorkingDirectory(() =>
                {
                    var sw = Stopwatch.StartNew();
                    Diag("RecognizePng begin: bytes=" + pngBytes.Length + ", language=" + _language);
                    using (var pix = TesseractOCR.Pix.Image.LoadFromMemory(pngBytes))
                    using (var page = _engine.Process(pix))
                    {
                        string text = page.Text?.Trim() ?? string.Empty;
                        Diag("RecognizePng done: elapsedMs=" + sw.ElapsedMilliseconds + ", textLength=" + text.Length);
                        return text;
                    }
                });
            }
        }

        private void EnsureEngine()
        {
            if (_engine != null) return;

            WithExtensionWorkingDirectory<object>(() =>
            {
                Diag("EnsureEngine begin: cwd=" + TryGetCurrentDirectory());
                // 语言包可能被裁减过：先试中文+英文，缺 chi_sim 时退化为纯英文
                foreach (var language in new[] { PreferredLanguage, FallbackLanguage })
                {
                    if (language == PreferredLanguage && !HasLanguageData("chi_sim"))
                        continue;

                    try
                    {
                        Diag("new Engine start: language=" + language + ", dataPath=" + _tessDataPath);
                        var sw = Stopwatch.StartNew();
                        _engine = new Engine(_tessDataPath, language, EngineMode.Default);
                        _language = language;
                        Diag("new Engine done: language=" + language + ", elapsedMs=" + sw.ElapsedMilliseconds);
                        return null;
                    }
                    catch (Exception ex) when (language == PreferredLanguage)
                    {
                        // 中文模型缺失/损坏时继续尝试英文，两侧都失败才把异常抛给主程序
                        Diag("new Engine failed for " + language + ": " + ex.GetType().Name + ": " + ex.Message);
                    }
                    catch (Exception ex)
                    {
                        Diag("new Engine failed for " + language + ": " + ex.GetType().Name + ": " + ex.Message);
                        throw;
                    }
                }

                throw new InvalidOperationException(
                    $"OCR 引擎初始化失败：语言数据不可用（{_tessDataPath}）。");
            });
        }

        /// <summary>
        /// 扩展侧阶段日志：写到扩展目录下的 ocr-extension.log（独立文件、独立锁），
        /// 用于定位原生库加载 / 引擎初始化卡在哪一步；写失败不影响识别。
        /// </summary>
        private void Diag(string message)
        {
            try
            {
                string path = Path.Combine(_rootDir, "ocr-extension.log");
                string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " [pid " + Process.GetCurrentProcess().Id + "] " + message + Environment.NewLine;
                lock (DiagGate) File.AppendAllText(path, line, new UTF8Encoding(false));
            }
            catch
            {
                // 诊断日志写失败不能影响 OCR 本身
            }
        }

        private bool HasLanguageData(string language)
        {
            string file = Path.Combine(_tessDataPath, language + ".traineddata");
            return File.Exists(file);
        }

        /// <summary>
        /// 在扩展目录作为“当前工作目录”的情况下执行动作（原生库只在扩展目录下能被找到）。
        /// 切换过程加锁串行，避免与其它线程的识别交错。
        /// </summary>
        private T WithExtensionWorkingDirectory<T>(Func<T> action)
        {
            lock (NativeSearchLock)
            {
                string original = TryGetCurrentDirectory();
                bool switched = false;
                try
                {
                    if (original == null || !string.Equals(original, _rootDir, StringComparison.OrdinalIgnoreCase))
                    {
                        Environment.CurrentDirectory = _rootDir;
                        switched = true;
                    }
                    return action();
                }
                finally
                {
                    if (switched && original != null)
                    {
                        try { Environment.CurrentDirectory = original; }
                        catch { /* 原目录已不存在时保持扩展目录，不影响后续识别 */ }
                    }
                }
            }
        }

        private static string TryGetCurrentDirectory()
        {
            try { return Environment.CurrentDirectory; }
            catch { return null; }
        }

        /// <summary>原生库解析期间的全局锁（静态：多个引擎实例也会共享同一份原生库）</summary>
        private static readonly object NativeSearchLock = new object();

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
                try { _engine?.Dispose(); }
                catch { /* 退出过程中的释放异常不重要 */ }
                _engine = null;
            }
        }
    }
}
