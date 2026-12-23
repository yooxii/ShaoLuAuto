using NLog;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace ShaoLu.Services.Ocr
{
    /// <summary>OCR 扩展的异步加载状态。</summary>
    public enum OcrExtensionState
    {
        NotStarted = 0,
        Initializing = 1,
        Ready = 2,
        Failed = 3,
    }

    /// <summary>
    /// OCR 扩展宿主：从 <c>extensions\Ocr</c> 加载 OCR 扩展并对外提供可用性状态与识别入口。
    ///
    /// 启动时不再在 UI 线程同步创建 Tesseract 引擎：Initialize()/InitializeAsync() 只把
    /// 扩展扫描与引擎初始化放到后台线程，界面可立即显示；初始化完成/失败/超时后通过
    /// <see cref="StatusChanged"/> 通知界面刷新。状态属性（IsAvailable 等）永远不会阻塞等待。
    ///
    /// 为什么要扩展：Tesseract 的 tesseract55.dll / leptonica 与 tessdata 语言包一共接近 100 MB，
    /// 而只用图像识别的用户用不到 OCR。把 OCR 拆成单独发布的扩展后，主体包变小，
    /// 未安装扩展的机器上“获取输入（OCR 模式）”“图像编辑里设置 OCR 区域”等功能会自动禁用。
    /// </summary>
    public static class OcrExtensionHost
    {
        /// <summary>扩展所在目录名（相对程序目录）</summary>
        public const string ExtensionsFolderName = "extensions";

        /// <summary>OCR 扩展的子目录名</summary>
        public const string ExtensionFolderName = "Ocr";

        /// <summary>后台初始化超时（秒）：超时仍不返回则标记不可用，不让界面/其它功能一直等锁。</summary>
        public static int InitTimeoutSeconds { get; set; } = 60;

        private static readonly Logger logger = LogManager.GetCurrentClassLogger();
        private static readonly object _sync = new object();

        private static IOcrExtensionFactory _factory;
        private static IOcrEngine _engine;
        private static OcrExtensionState _state = OcrExtensionState.NotStarted;
        private static string _unavailableReason;
        private static bool _assemblyResolveRegistered;
        private static int _generation;
        private static Task _initTask;
        private static TaskCompletionSource<bool> _initTcs;

        /// <summary>初始化状态变化（可能来自后台线程，界面订阅后需切回 UI 线程刷新）。</summary>
        public static event Action StatusChanged;

        /// <summary>程序目录下的 extensions 目录</summary>
        public static string ExtensionsRoot => Path.Combine(AppContext.BaseDirectory, ExtensionsFolderName);

        /// <summary>OCR 扩展目录（<c>{程序目录}\extensions\Ocr</c>）；单元测试可用 Override 指到构建输出目录</summary>
        public static string ExtensionDirectory =>
            string.IsNullOrEmpty(ExtensionDirectoryOverride)
                ? Path.Combine(ExtensionsRoot, ExtensionFolderName)
                : ExtensionDirectoryOverride;

        /// <summary>测试用：把扩展目录指到别处（正常运行时为 null）</summary>
        internal static string ExtensionDirectoryOverride { get; set; }

        /// <summary>当前初始化状态（快速读取，不触发/等待初始化）。</summary>
        public static OcrExtensionState State
        {
            get
            {
                lock (_sync) return _state;
            }
        }

        /// <summary>OCR 功能是否可用（扩展已安装，且引擎已成功初始化）</summary>
        public static bool IsAvailable
        {
            get
            {
                lock (_sync)
                    return _state == OcrExtensionState.Ready && _factory != null && _engine != null;
            }
        }

        /// <summary>不可用原因（可用时为空字符串）</summary>
        public static string UnavailableReason
        {
            get
            {
                lock (_sync)
                {
                    if (_state == OcrExtensionState.Ready && _factory != null && _engine != null) return string.Empty;
                    if (!string.IsNullOrEmpty(_unavailableReason)) return _unavailableReason;
                    if (_state == OcrExtensionState.Initializing)
                        return LanguageService.GetLocalizedString("Ocr_ExtensionInitializing", "OCR 扩展正在加载…");
                    if (!Directory.Exists(ExtensionDirectory))
                        return LanguageService.GetLocalizedString(
                            "Ocr_ExtensionMissing",
                            "OCR 功能需要先安装 OCR 扩展：把扩展包里的 Ocr 文件夹放到程序目录的 extensions 下。");
                    return LanguageService.GetLocalizedString("Ocr_ExtensionNotStarted", "OCR 扩展尚未加载。");
                }
            }
        }

        /// <summary>引擎/扩展显示名（不可用时为空字符串）</summary>
        public static string Description
        {
            get
            {
                lock (_sync)
                    return _state == OcrExtensionState.Ready && _factory != null && _engine != null
                        ? $"{_factory.Name} {_factory.Version}".Trim()
                        : string.Empty;
            }
        }

        /// <summary>
        /// 开始后台初始化（幂等）。兼容旧调用入口：立即返回，绝不在调用线程上创建引擎。
        /// </summary>
        public static void Initialize()
        {
            _ = InitializeAsync();
        }

        /// <summary>
        /// 在后台线程加载扩展并创建引擎；返回的任务在成功、失败或超时后完成。
        /// 同一时间只会有一个初始化任务；超时/失败后再次调用会重新尝试。
        /// </summary>
        public static Task InitializeAsync()
        {
            TaskCompletionSource<bool> tcs;
            int gen;
            lock (_sync)
            {
                if (_state == OcrExtensionState.Initializing && _initTask != null) return _initTask;
                if (_state == OcrExtensionState.Ready && _initTask != null) return _initTask;

                _generation++;
                gen = _generation;
                _state = OcrExtensionState.Initializing;
                _unavailableReason = null;
                _factory = null;
                _engine = null;
                tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _initTcs = tcs;
                _initTask = tcs.Task;

                var thread = new Thread(() => InitializeCore(gen, tcs))
                {
                    IsBackground = true,
                    Name = "OcrExtensionInit",
                };
                thread.Start();
            }

            logger.Info("OCR init queued on background thread: dir={0}", ExtensionDirectory);
            RaiseStatusChanged();
            _ = RunTimeoutAsync(gen, tcs, Math.Max(1, InitTimeoutSeconds));
            return tcs.Task;
        }

        private static async Task RunTimeoutAsync(int gen, TaskCompletionSource<bool> tcs, int timeoutSeconds)
        {
            await Task.Delay(TimeSpan.FromSeconds(timeoutSeconds)).ConfigureAwait(false);
            bool timedOut = false;
            lock (_sync)
            {
                if (_generation == gen && _state == OcrExtensionState.Initializing)
                {
                    _state = OcrExtensionState.Failed;
                    _unavailableReason = string.Format(
                        LanguageService.GetLocalizedString(
                            "Ocr_ExtensionInitTimeout",
                            "OCR 扩展初始化超过 {0} 秒未完成（可能是原生库加载/初始化卡住），OCR 功能暂不可用；其余功能可继续使用。"),
                        timeoutSeconds);
                    _factory = null;
                    _engine = null;
                    timedOut = true;
                }
            }

            if (timedOut)
            {
                logger.Error("OCR init TIMEOUT after {0}s: dir={1}；主程序保持可用，OCR 标记为不可用", timeoutSeconds, ExtensionDirectory);
                tcs.TrySetResult(false);
                RaiseStatusChanged();
            }
        }

        private static void InitializeCore(int gen, TaskCompletionSource<bool> tcs)
        {
            var sw = Stopwatch.StartNew();
            string dir = ExtensionDirectory;
            logger.Info("OCR init start: gen={0}, dir={1}, x64={2}, timeout={3}s", gen, dir, Environment.Is64BitProcess, InitTimeoutSeconds);

            try
            {
                RegisterAssemblyResolve();
                string reason;
                logger.Info("OCR init stage=scan");
                IOcrExtensionFactory factory = LoadFactory(out reason);
                if (factory == null)
                {
                    FinishFailed(gen, tcs, reason ?? "OCR 扩展不可用", sw, "load-factory");
                    return;
                }
                logger.Info("OCR init stage=factory-ready: {0} {1} ({2} ms)", factory.Name, factory.Version, sw.ElapsedMilliseconds);

                // 这一行之后才真正接触 Tesseract 原生库/语言数据；扩展内部还会写自己的阶段日志
                logger.Info("OCR init stage=create-engine start: dir={0}", dir);
                IOcrEngine engine = factory.CreateEngine();
                logger.Info("OCR init stage=create-engine done: {0} ({1} ms)", engine != null ? engine.Name : "null", sw.ElapsedMilliseconds);

                IOcrEngine discard = null;
                lock (_sync)
                {
                    if (_generation != gen) discard = engine;
                    else if (_state != OcrExtensionState.Initializing) discard = engine;
                    else
                    {
                        _factory = factory;
                        _engine = engine;
                        _state = OcrExtensionState.Ready;
                        _unavailableReason = null;
                    }
                }

                if (discard != null)
                {
                    try { discard.Dispose(); } catch { }
                    logger.Warn("OCR init finished late after timeout/reset, engine discarded ({0} ms)", sw.ElapsedMilliseconds);
                    return;
                }

                logger.Info("OCR extension loaded: {0} {1} ({2}), elapsed={3} ms", factory.Name, factory.Version, dir, sw.ElapsedMilliseconds);
                tcs.TrySetResult(true);
                RaiseStatusChanged();
            }
            catch (Exception ex)
            {
                logger.Error(ex, "Load OCR extension failed: {0} (elapsed={1} ms)", dir, sw.ElapsedMilliseconds);
                FinishFailed(gen, tcs, ex.GetType().Name + ": " + ex.Message, sw, "exception");
            }
        }

        private static void FinishFailed(int gen, TaskCompletionSource<bool> tcs, string reason, Stopwatch sw, string stage)
        {
            bool applied = false;
            lock (_sync)
            {
                if (_generation == gen && _state == OcrExtensionState.Initializing)
                {
                    _state = OcrExtensionState.Failed;
                    _unavailableReason = reason;
                    _factory = null;
                    _engine = null;
                    applied = true;
                }
            }
            logger.Warn("OCR init failed stage={0}: {1}; elapsed={2} ms; applied={3}", stage, reason, sw.ElapsedMilliseconds, applied);
            tcs.TrySetResult(false);
            if (applied) RaiseStatusChanged();
        }

        private static void RaiseStatusChanged()
        {
            try { StatusChanged?.Invoke(); }
            catch (Exception ex) { logger.Warn(ex, "OCR StatusChanged handler failed"); }
        }

        /// <summary>
        /// 诊断扩展是否带了原生库/语言数据：只检查文件存在性，不创建引擎
        /// （用于界面提示“扩展已放好但文件不全”）。
        /// </summary>
        public static bool IsExtensionDirectoryComplete()
        {
            try
            {
                string dir = ExtensionDirectory;
                if (!Directory.Exists(dir)) return false;
                if (!Directory.GetFiles(dir, "*.dll").Any()) return false;
                string tessData = Path.Combine(dir, "tessdata");
                return Directory.Exists(tessData) && Directory.GetFiles(tessData, "*.traineddata").Any();
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 识别一张 PNG 图片。扩展不可用/尚未初始化完成或识别失败时返回 null
        /// （调用方按“无文本”处理并记录日志）；不会因为等待初始化而阻塞调用线程。
        /// </summary>
        public static string RecognizePng(byte[] pngBytes)
        {
            if (pngBytes == null || pngBytes.Length == 0)
                return null;

            lock (_sync)
            {
                if (_state != OcrExtensionState.Ready || _factory == null || _engine == null) return null;
                try
                {
                    return _engine.RecognizePng(pngBytes)?.Trim();
                }
                catch (Exception ex)
                {
                    logger.Error(ex, "OCR recognize failed");
                    return null;
                }
            }
        }

        /// <summary>释放引擎（退出程序时调用）</summary>
        public static void Shutdown()
        {
            lock (_sync)
            {
                _generation++;
                _state = OcrExtensionState.Failed;
                _unavailableReason = LanguageService.GetLocalizedString("Ocr_ExtensionShutdown", "OCR 扩展已关闭。");
                _initTask = null;
                _initTcs = null;
                try
                {
                    _engine?.Dispose();
                }
                catch (Exception ex)
                {
                    logger.Warn(ex, "Dispose OCR engine failed");
                }
                _engine = null;
                _factory = null;
            }
        }

        /// <summary>扫描扩展目录，返回第一个能实例化的扩展入口；找不到返回 null。</summary>
        private static IOcrExtensionFactory LoadFactory(out string reason)
        {
            reason = null;
            string dir = ExtensionDirectory;
            if (!Directory.Exists(dir))
            {
                reason = LanguageService.GetLocalizedString(
                    "Ocr_ExtensionMissing",
                    "OCR 功能需要先安装 OCR 扩展：把扩展包里的 Ocr 文件夹放到程序目录的 extensions 下。");
                logger.Info("OCR init: extension directory missing: {0}", dir);
                return null;
            }

            // 只扫描托管扩展 dll：原生库（tesseract55.dll 等）和语言数据不参与
            var candidates = Directory.GetFiles(dir, "*.dll", SearchOption.TopDirectoryOnly)
                .OrderBy(p => Path.GetFileName(p).StartsWith("ShaoLu.Ocr", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
            logger.Info("OCR init: scanning {0} managed dll candidate(s) in {1}", candidates.Count, dir);

            foreach (var dll in candidates)
            {
                try
                {
                    logger.Info("OCR init stage=load-assembly: {0}", dll);
                    Assembly asm = Assembly.LoadFrom(dll);
                    logger.Info("OCR init stage=assembly-loaded: {0} ({1})", dll, asm.FullName);
                    Type[] types = asm.GetTypes();
                    logger.Info("OCR init stage=types-read: {0} type(s)", types.Length);
                    foreach (var type in types)
                    {
                        if (type.IsAbstract || !typeof(IOcrExtensionFactory).IsAssignableFrom(type))
                            continue;
                        if (type.GetConstructor(Type.EmptyTypes) == null)
                            continue;

                        logger.Info("OCR init stage=instantiate-factory: {0}", type.FullName);
                        var factory = (IOcrExtensionFactory)Activator.CreateInstance(type);
                        logger.Info("OCR extension factory found: {0} in {1}", type.FullName, dll);
                        return factory;
                    }
                }
                catch (Exception ex)
                {
                    // 单个 dll 加载失败不影响继续找下一个（扩展目录里可能还放着原生依赖）
                    logger.Warn(ex, "Skip OCR extension candidate: {0}", dll);
                }
            }

            reason = LanguageService.GetLocalizedString(
                "Ocr_ExtensionBroken",
                "OCR 扩展目录存在，但没有可用的扩展（检查扩展包是否完整解压到 extensions\\Ocr）。");
            return null;
        }

        /// <summary>
        /// 扩展目录里的托管依赖（TesseractOCR.dll 等）从扩展目录解析。
        /// LoadFrom 上下文通常能找到同目录依赖，这里再兜一层，避免宿主已加载版本不一致导致加载失败。
        /// </summary>
        private static void RegisterAssemblyResolve()
        {
            lock (_sync)
            {
                if (_assemblyResolveRegistered) return;
                _assemblyResolveRegistered = true;
            }

            AppDomain.CurrentDomain.AssemblyResolve += (sender, args) =>
            {
                try
                {
                    string dir = ExtensionDirectory;
                    if (!Directory.Exists(dir)) return null;

                    string simpleName = new AssemblyName(args.Name).Name;
                    if (string.IsNullOrEmpty(simpleName)) return null;

                    string candidate = Path.Combine(dir, simpleName + ".dll");
                    if (!File.Exists(candidate)) return null;
                    logger.Info("OCR init: AssemblyResolve {0} -> {1}", simpleName, candidate);
                    return Assembly.LoadFrom(candidate);
                }
                catch (Exception ex)
                {
                    logger.Warn(ex, "OCR AssemblyResolve failed: {0}", args.Name);
                    return null;
                }
            };
        }

        #region 单元测试支持

        /// <summary>测试用：直接注入扩展入口（不写磁盘扩展目录），并同步完成引擎创建。</summary>
        internal static void SetFactoryForTests(IOcrExtensionFactory factory)
        {
            lock (_sync)
            {
                _generation++;
                _state = OcrExtensionState.NotStarted;
                try { _engine?.Dispose(); } catch { /* 测试清理忽略 */ }
                _factory = factory;
                _engine = null;
                _unavailableReason = null;
                _initTask = Task.CompletedTask;
                _initTcs = null;

                if (factory == null)
                {
                    _state = OcrExtensionState.Failed;
                    _unavailableReason = "test: no factory";
                    return;
                }

                try
                {
                    _engine = factory.CreateEngine();
                    _state = _engine != null ? OcrExtensionState.Ready : OcrExtensionState.Failed;
                    if (_engine == null) _unavailableReason = "test: no engine";
                }
                catch (Exception ex)
                {
                    _state = OcrExtensionState.Failed;
                    _unavailableReason = ex.Message;
                }
            }
        }

        /// <summary>测试用：恢复未初始化状态，下次访问重新扫描扩展目录</summary>
        internal static void ResetForTests()
        {
            lock (_sync)
            {
                _generation++;
                try { _engine?.Dispose(); } catch { /* 测试清理忽略 */ }
                _engine = null;
                _factory = null;
                _state = OcrExtensionState.NotStarted;
                _unavailableReason = null;
                _initTask = null;
                _initTcs = null;
                ExtensionDirectoryOverride = null;
                InitTimeoutSeconds = 60;
            }
        }

        #endregion
    }
}
