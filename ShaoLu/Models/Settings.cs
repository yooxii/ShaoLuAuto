using ShaoLu.Services;
using System;
using System.Text.Json.Serialization;
using System.Windows.Input;

namespace ShaoLu.Models
{
    public class AppSettings
    {
        public AppSettingsModel App { get; set; } = new();
        public StepSettingsModel Step { get; set; } = new();
        public UserSettingsModel UserSettings { get; set; } = new();
        public UpdateSettingsModel Update { get; set; } = new();
        public UploadSettingsModel Upload { get; set; } = new();
    }

    /// <summary>日志上传设置：把程序日志、执行记录与崩溃信息发到内网 ShaoLuServer。</summary>
    public class UploadSettingsModel
    {
        /// <summary>是否启用后台上传</summary>
        public bool Enabled { get; set; } = false;

        /// <summary>服务器基础地址，例如 https://server:18443（本机调试可用 http://127.0.0.1）</summary>
        public string ServerUrl { get; set; } = string.Empty;

        /// <summary>服务端分配的设备标识</summary>
        public string DeviceId { get; set; } = string.Empty;

        /// <summary>API Key 的 DPAPI 密文（仅当前 Windows 用户可解密），不保存明文</summary>
        public string ApiKeyProtected { get; set; } = string.Empty;

        /// <summary>运行时解密后的 API Key；只存在内存里，不写入 settings.json</summary>
        [JsonIgnore]
        public string ApiKey { get; set; } = string.Empty;
    }

    /// <summary>程序自动更新设置（检查共享目录的 update.json）</summary>
    public class UpdateSettingsModel
    {
        /// <summary>启动后是否自动检查更新</summary>
        public bool AutoCheckOnStartup { get; set; } = true;

        /// <summary>更新清单路径；为空时使用程序内置的测试版共享目录</summary>
        public string ManifestPath { get; set; } = string.Empty;

        /// <summary>用户点击「跳过此版本」后不再自动提示的版本号</summary>
        public string SkippedVersion { get; set; } = string.Empty;

        /// <summary>用户点击「稍后提醒」后，在此时间（UTC）前不再自动提示</summary>
        public DateTime? PostponeUntilUtc { get; set; }

        /// <summary>已下载解压并校验完成、等待用户重启安装的版本号</summary>
        public string PendingUpdateVersion { get; set; } = string.Empty;

        /// <summary>待安装更新的解压目录（程序根目录）</summary>
        public string PendingUpdateExtractedRoot { get; set; } = string.Empty;

        /// <summary>待安装更新的临时工作目录（安装成功后由更新脚本清理）</summary>
        public string PendingUpdateWorkRoot { get; set; } = string.Empty;
    }

    public class UserSettingsModel
    {
        public bool RememberUser { get; set; } = false;
        public string LastUsername { get; set; } = string.Empty;
    }

    public class AppSettingsModel
    {
        public double WindowWidth { get; set; } = 1000;
        public double WindowHeight { get; set; } = 600;

        public FontModel WindowFont { get; set; } = new FontModel();

        /// <summary>
        /// 执行日志保留天数（默认一个月；0 = 永不清理）。程序日志固定保留 7 天，不受此设置影响。
        /// </summary>
        public int LogRetentionDays { get; set; } = 30;

    }
    public class StepSettingsModel
    {
        public bool ShowErrorPopup { get; set; } = false;
        public bool MinimizeOnRun { get; set; } = true;

        /// <summary>
        /// 调试模式：把每一步的执行细节写进独立的调试日志（logs\debug\），与执行记录、程序日志分开保存
        /// </summary>
        public bool DebugMode { get; set; } = false;

        /// <summary>
        /// 运行前是否弹出确认对话框
        /// </summary>
        public bool ConfirmBeforeRun { get; set; } = false;

        /// <summary>
        /// 流程图连线样式：0=折线，1=曲线
        /// </summary>
        public int FlowEdgeStyle { get; set; } = 0;

        /// <summary>流程图自动整理的排列方式：0=横向 S 型，1=竖直排列（居中向下、不画顺序连线）</summary>
        public int FlowArrangeMode { get; set; } = 0;

        /// <summary>流程图：拖动节点是否吸附到网格</summary>
        public bool FlowSnapToGrid { get; set; } = true;

        /// <summary>流程图自动整理的节点间隔模式：0=自适应，1=自定义</summary>
        public int FlowSpacingMode { get; set; } = 0;

        /// <summary>流程图自定义节点间隔（像素）</summary>
        public double FlowCustomSpacing { get; set; } = 40;

        /// <summary>流程图背景网格：0=点，1=线，2=虚线</summary>
        public int FlowBackgroundStyle { get; set; } = 0;

        /// <summary>流程图背景网格大小：0=小格，1=大格</summary>
        public int FlowGridSize { get; set; } = 0;

        /// <summary>流程图：锚点是否吸附到网格</summary>
        public bool FlowSnapAnchorsToGrid { get; set; } = true;

        /// <summary>流程图：同一节点边框上相邻两个连线端点的最小间隔（像素）</summary>
        public int FlowPortSpacing { get; set; } = 10;

        /// <summary>
        /// 运行结束后是否把主窗口切回前台
        /// </summary>
        public bool FocusWindowOnFinish { get; set; } = true;

        /// <summary>
        /// 运行结束后是否关闭脚本打开的窗口（弹窗、统计窗口）
        /// </summary>
        public bool CloseWindowsOnFinish { get; set; } = true;

        /// <summary>
        /// 执行 OCR 时是否在屏幕上标示识别区域
        /// </summary>
        public bool ShowOCRRegionOnRun { get; set; } = true;

        /// <summary>
        /// 找到图像时是否在屏幕上标示匹配区域
        /// </summary>
        public bool ShowFoundImageRegionOnRun { get; set; } = false;

        /// <summary>
        /// 点击时是否在屏幕上标示点击位置
        /// </summary>
        public bool ShowClickPositionOnRun { get; set; } = false;

        /// <summary>
        /// OCR 区域覆盖层设置
        /// </summary>
        public OverlaySetting OCRRegionOverlay { get; set; } = new() { Color = "#00CC00", Duration = 2.0 };

        /// <summary>
        /// 找到图像覆盖层设置
        /// </summary>
        public OverlaySetting FoundImageOverlay { get; set; } = new() { Color = "#0088FF", Duration = 2.0 };

        /// <summary>
        /// 点击位置覆盖层设置
        /// </summary>
        public OverlaySetting ClickPositionOverlay { get; set; } = new() { Color = "#FF4444", Duration = 1.5 };

        /// <summary>
        /// 新建图像步骤的默认相似度阈值
        /// </summary>
        public double DefaultSimilarityThreshold { get; set; } = 0.85;

        /// <summary>
        /// 新建步骤的默认等待时间(s)
        /// </summary>
        public double DefaultWaitTime { get; set; } = 0.1;

        /// <summary>
        /// 新建步骤的默认超时时间(s)
        /// </summary>
        public double DefaultTimeout { get; set; } = 3;

        /// <summary>
        /// 新建点击步骤的默认点击次数
        /// </summary>
        public int DefaultClicks { get; set; } = 1;


        public HotKeySetting StartHotKey { get; set; } = new HotKeySetting { Modifiers = ModifierKeys.Control | ModifierKeys.Alt, Key = Key.F9 };
        public HotKeySetting StopHotKey { get; set; } = new HotKeySetting { Modifiers = ModifierKeys.Control | ModifierKeys.Alt, Key = Key.F10 };
    }

    public class HotKeySetting
    {
        public ModifierKeys Modifiers { get; set; } // 修饰键
        public Key Key { get; set; } // 主键
    }

    /// <summary>
    /// 调试覆盖层配置（颜色 + 显示时长）
    /// </summary>
    public class OverlaySetting
    {
        public string Color { get; set; } = "#00CC00";
        public double Duration { get; set; } = 2.0;
    }
}
