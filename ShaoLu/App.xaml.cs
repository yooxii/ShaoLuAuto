using CommunityToolkit.Mvvm.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using OfficeOpenXml;
using ShaoLu.Services;
using ShaoLu.Services.Upload;
using ShaoLu.Viewmodels;
using ShaoLu.Viewmodels.AutomationStep;
using System;
using System.Threading.Tasks;
using System.Windows;

namespace ShaoLu
{
    /// <summary>
    /// App.xaml 的交互逻辑
    /// </summary>
    public partial class App : Application
    {
        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();
        protected override void OnStartup(StartupEventArgs e)
        {
            try
            {
                Logger.Info("Program start...");

                // 启动时检测 OS 版本与 WebView2，决定“使用文档”的查看方式（Win10+ 且已装 WebView2 用 PDF，否则 XPS）
                Logger.Info("OS: {0}, IsWindows10OrLater: {1}, WebView2Installed: {2}", Utils.OsVersionHelper.VersionText, Utils.OsVersionHelper.IsWindows10OrLater, Utils.OsVersionHelper.IsWebView2Installed);
                base.OnStartup(e);

                // 全局异常兜底：捕获未处理异常，避免程序直接崩溃退出
                DispatcherUnhandledException += (s, args) =>
                {
                    Logger.Error(args.Exception, "Unhandled UI exception");
                    LogUploadService.Instance.EnqueueCrash(args.Exception, "DispatcherUnhandledException");
                    try
                    {
                        MessageBox.Show(args.Exception.Message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                    }
                    catch { /* 提示失败时仅记录日志 */ }
                    args.Handled = true;
                };
                AppDomain.CurrentDomain.UnhandledException += (s, args) =>
                {
                    Logger.Fatal(args.ExceptionObject as Exception, "Unhandled AppDomain exception");
                    LogUploadService.Instance.EnqueueCrash(args.ExceptionObject as Exception, "AppDomainUnhandledException");
                };
                TaskScheduler.UnobservedTaskException += (s, args) =>
                {
                    Logger.Error(args.Exception, "Unobserved task exception");
                    LogUploadService.Instance.EnqueueCrash(args.Exception, "UnobservedTaskException");
                    args.SetObserved();
                };

                Logger.Info("Init LanguageService...");
                // 1. 初始化语言
                Services.LanguageService.Initialize();
                Logger.Info("Init LanguageService finished.");


                Logger.Info("Init OtherServices...");
                // 2. 配置依赖注入容器 (一次性注册所有服务)
                var services = new ServiceCollection();

                // 注册 ViewModel 单例
                services.AddSingleton<MainViewModel>();
                services.AddSingleton<StepsViewModel>();
                services.AddSingleton<FileServices>();

                // 如果有其他服务 (如 IUserService)，也在这里注册
                services.AddSingleton<IUserService, UserService>();
                services.AddTransient<LoginViewModel>();
                services.AddTransient<UserManagementViewModel>();

                // 3. 构建并配置 Ioc 容器
                Ioc.Default.ConfigureServices(services.BuildServiceProvider());
                Logger.Info("Ioc container configured.");

                ExcelPackage.License.SetNonCommercialPersonal("ORT");

                // 5. 根据设置清理过期执行日志；程序日志固定保留一周，过期文件一并清掉
                ExecutionLogService.CleanupOldLogs(ShaoLu.Utils.SingletonLocator.Settings.App.LogRetentionDays);
                ProgramLogService.CleanupOldLogs();

                // 4. 直接显示主窗口（登录改为编辑时触发）
                Logger.Info("Showing MainWindow directly.");
                var mainWindow = new MainWindow();
                MainWindow = mainWindow;
                mainWindow.Show();

                // 日志上传：后台增量采集并发送到 ShaoLuServer；未启用时只空转等待，设置保存后立即生效
                Logger.Info("Log upload service: starting in background.");
                LogUploadService.Instance.Start();

                // 5. 应用全局字体设置
                SettingsWindowViewModel.ApplyGlobalFont(Utils.SingletonLocator.Settings.App.WindowFont);

                // 5. 缓存 DPI 缩放因子（供 OCR 服务在后台线程使用）
                OCRService.UpdateDpi();

                // 5.1 准备 OCR 扩展：放到后台线程，主窗口先显示；界面订阅 StatusChanged 刷新
                Logger.Info("OCR extension initialization: starting in background.");
                var ocrInit = Services.Ocr.OcrExtensionHost.InitializeAsync();
                _ = ocrInit.ContinueWith(t =>
                {
                    try
                    {
                        Logger.Info(Services.Ocr.OcrExtensionHost.IsAvailable
                            ? $"OCR extension ready: {Services.Ocr.OcrExtensionHost.Description}"
                            : $"OCR extension not available: {Services.Ocr.OcrExtensionHost.UnavailableReason}");
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn(ex, "OCR extension initialization continuation failed");
                    }
                }, TaskScheduler.Default);
            }
            catch (Exception ex)
            {
                Logger.Fatal(ex, "Program start error.");
                throw;
            }
        }
        protected override void OnExit(ExitEventArgs e)
        {
            Logger.Info("Program exit...");

            try { LogUploadService.Instance.StopAsync().GetAwaiter().GetResult(); }
            catch (Exception ex) { Logger.Warn(ex, "Log upload service: stop failed"); }

            // 复用中的扫码窗口要在退出前真正关掉，别让隐藏窗口把进程挂着
            try { Views.WindowScanCode.Shutdown(); } catch { }

            Logger.Info("Dispose ImageRecognitionBase...");
            var fileServices = Ioc.Default.GetService<FileServices>();
            var stepsViewModel = Ioc.Default.GetService<StepsViewModel>();
            foreach (var step in stepsViewModel.AutomationStepBases)
            {
                if (step is ImageRecognitionBase imageRecognitionStep)
                {
                    imageRecognitionStep.Dispose();
                }
            }
            fileServices.CommitPendingDeletions();
            // 释放 OCR 扩展引擎（扩展可能加载了原生库，正常退出时收尾）
            OCRService.Dispose();
            Logger.Info("Finished.");

            base.OnExit(e);
        }
    }
}
