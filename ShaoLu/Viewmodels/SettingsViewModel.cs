using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ShaoLu.Models;
using ShaoLu.Services;
using ShaoLu.Services.Upload;
using ShaoLu.Utils;
using ShaoLu.Views;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Input;

namespace ShaoLu.Viewmodels
{
    // ===== 树节点模型 =====
    public partial class SettingsCategory : ObservableObject
    {
        private string _title;
        private object _viewModel;
        private bool _isExpanded;
        private string _sectionKey;

        public string Title { get => _title; set => SetProperty(ref _title, value); }
        public object ViewModel { get => _viewModel; set => SetProperty(ref _viewModel, value); }
        public bool IsExpanded { get => _isExpanded; set => SetProperty(ref _isExpanded, value); }
        /// <summary>
        /// 用于右侧滚动定位的标识键
        /// </summary>
        public string SectionKey { get => _sectionKey; set => SetProperty(ref _sectionKey, value); }

        public ObservableCollection<SettingsCategory> Children { get; } = [];
    }

    // ===== App 设置 ViewModel =====
    public partial class AppSettingsViewModel : ObservableObject
    {
        private FontModel _font;
        private int _logRetentionDays;

        public FontModel Font { get => _font; set => SetProperty(ref _font, value); }
        public int LogRetentionDays { get => _logRetentionDays; set => SetProperty(ref _logRetentionDays, value); }

        public AppSettingsViewModel(AppSettingsModel model)
        {
            Font = model.WindowFont;
            LogRetentionDays = model.LogRetentionDays;
        }


        public void ApplyTo(AppSettingsModel model)
        {
            model.WindowFont = Font;
            model.LogRetentionDays = LogRetentionDays;
        }

        [RelayCommand]
        private void FontSelect()
        {

            var fontDialog = new FontDialog()
            {
                Font = Font?.Font ?? new System.Drawing.Font("Arial", 12)
            };

            if (fontDialog.ShowDialog() == DialogResult.OK)
            {
                System.Drawing.Font selectedFont = fontDialog.Font;
                Font = new FontModel()
                {
                    FontFamily = selectedFont.FontFamily.Name,
                    FontSize = selectedFont.Size,
                    FontStyle = selectedFont.Italic ? FontStyles.Italic : FontStyles.Normal,
                    FontWeight = selectedFont.Bold ? FontWeights.Bold : FontWeights.Normal,
                    Style = selectedFont.Style,
                    Unit = selectedFont.Unit,
                };
            }
        }
    }

    // ===== Step 设置 ViewModel =====
    public partial class StepSettingsViewModel : ObservableObject
    {
        private bool _showErrorPopup;
        private bool _minimizeOnRun;
        private bool _confirmBeforeRun;
        private int _flowEdgeStyle;
        private bool _flowSnapToGrid;
        private int _flowSpacingMode;
        private double _flowCustomSpacing;
        private int _flowBackgroundStyle;
        private int _flowGridSize;
        private int _flowPortSpacing = 10;
        private bool _flowSnapAnchorsToGrid = true;
        private bool _focusWindowOnFinish;
        private bool _closeWindowsOnFinish;
        private bool _showOCRRegionOnRun;
        private bool _showFoundImageRegionOnRun;
        private bool _showClickPositionOnRun;
        private bool _debugMode;
        private double _defaultSimilarityThreshold;
        private double _defaultWaitTime;
        private double _defaultTimeout;
        private int _defaultClicks;
        private HotKeySetting _startHotKey;
        private HotKeySetting _stopHotKey;

        public bool ShowErrorPopup { get => _showErrorPopup; set => SetProperty(ref _showErrorPopup, value); }
        public bool MinimizeOnRun { get => _minimizeOnRun; set => SetProperty(ref _minimizeOnRun, value); }
        public bool ConfirmBeforeRun { get => _confirmBeforeRun; set => SetProperty(ref _confirmBeforeRun, value); }
        public int FlowEdgeStyle { get => _flowEdgeStyle; set => SetProperty(ref _flowEdgeStyle, value); }
        public bool FlowSnapToGrid { get => _flowSnapToGrid; set => SetProperty(ref _flowSnapToGrid, value); }
        public int FlowSpacingMode { get => _flowSpacingMode; set => SetProperty(ref _flowSpacingMode, value); }
        public double FlowCustomSpacing { get => _flowCustomSpacing; set => SetProperty(ref _flowCustomSpacing, value); }
        public int FlowBackgroundStyle { get => _flowBackgroundStyle; set => SetProperty(ref _flowBackgroundStyle, value); }
        public int FlowGridSize { get => _flowGridSize; set => SetProperty(ref _flowGridSize, value); }
        public int FlowPortSpacing { get => _flowPortSpacing; set => SetProperty(ref _flowPortSpacing, value); }
        public bool FlowSnapAnchorsToGrid { get => _flowSnapAnchorsToGrid; set => SetProperty(ref _flowSnapAnchorsToGrid, value); }
        public bool FocusWindowOnFinish { get => _focusWindowOnFinish; set => SetProperty(ref _focusWindowOnFinish, value); }
        public bool CloseWindowsOnFinish { get => _closeWindowsOnFinish; set => SetProperty(ref _closeWindowsOnFinish, value); }
        public bool ShowOCRRegionOnRun { get => _showOCRRegionOnRun; set => SetProperty(ref _showOCRRegionOnRun, value); }
        public bool ShowFoundImageRegionOnRun { get => _showFoundImageRegionOnRun; set => SetProperty(ref _showFoundImageRegionOnRun, value); }
        public bool ShowClickPositionOnRun { get => _showClickPositionOnRun; set => SetProperty(ref _showClickPositionOnRun, value); }
        public OverlaySetting OCRRegionOverlay { get; set; }
        public OverlaySetting FoundImageOverlay { get; set; }
        public OverlaySetting ClickPositionOverlay { get; set; }
        public bool DebugMode { get => _debugMode; set => SetProperty(ref _debugMode, value); }
        public double DefaultSimilarityThreshold { get => _defaultSimilarityThreshold; set => SetProperty(ref _defaultSimilarityThreshold, value); }
        public double DefaultWaitTime { get => _defaultWaitTime; set => SetProperty(ref _defaultWaitTime, value); }
        public double DefaultTimeout { get => _defaultTimeout; set => SetProperty(ref _defaultTimeout, value); }
        public int DefaultClicks { get => _defaultClicks; set => SetProperty(ref _defaultClicks, value); }
        public HotKeySetting StartHotKey { get => _startHotKey; set => SetProperty(ref _startHotKey, value); }
        public HotKeySetting StopHotKey { get => _stopHotKey; set => SetProperty(ref _stopHotKey, value); }


        public StepSettingsViewModel(StepSettingsModel model)
        {
            ShowErrorPopup = model.ShowErrorPopup;
            MinimizeOnRun = model.MinimizeOnRun;
            ConfirmBeforeRun = model.ConfirmBeforeRun;
            FlowEdgeStyle = model.FlowEdgeStyle;
            FlowSnapToGrid = model.FlowSnapToGrid;
            FlowSpacingMode = model.FlowSpacingMode;
            FlowCustomSpacing = model.FlowCustomSpacing;
            FlowBackgroundStyle = model.FlowBackgroundStyle;
            FlowGridSize = model.FlowGridSize;
            FlowPortSpacing = model.FlowPortSpacing;
            FlowSnapAnchorsToGrid = model.FlowSnapAnchorsToGrid;
            FocusWindowOnFinish = model.FocusWindowOnFinish;
            CloseWindowsOnFinish = model.CloseWindowsOnFinish;
            ShowOCRRegionOnRun = model.ShowOCRRegionOnRun;
            ShowFoundImageRegionOnRun = model.ShowFoundImageRegionOnRun;
            ShowClickPositionOnRun = model.ShowClickPositionOnRun;
            OCRRegionOverlay = model.OCRRegionOverlay;
            FoundImageOverlay = model.FoundImageOverlay;
            ClickPositionOverlay = model.ClickPositionOverlay;
            DebugMode = model.DebugMode;
            DefaultSimilarityThreshold = model.DefaultSimilarityThreshold;
            DefaultWaitTime = model.DefaultWaitTime;
            DefaultTimeout = model.DefaultTimeout;
            DefaultClicks = model.DefaultClicks;
            StartHotKey = model.StartHotKey;
            StopHotKey = model.StopHotKey;
        }


        public void ApplyTo(StepSettingsModel model)
        {
            model.ShowErrorPopup = ShowErrorPopup;
            model.MinimizeOnRun = MinimizeOnRun;
            model.ConfirmBeforeRun = ConfirmBeforeRun;
            model.FlowEdgeStyle = FlowEdgeStyle;
            model.FlowSnapToGrid = FlowSnapToGrid;
            model.FlowSpacingMode = FlowSpacingMode;
            model.FlowCustomSpacing = FlowCustomSpacing;
            model.FlowBackgroundStyle = FlowBackgroundStyle;
            model.FlowGridSize = FlowGridSize;
            model.FlowPortSpacing = FlowPortSpacing;
            model.FlowSnapAnchorsToGrid = FlowSnapAnchorsToGrid;
            model.FocusWindowOnFinish = FocusWindowOnFinish;
            model.CloseWindowsOnFinish = CloseWindowsOnFinish;
            model.ShowOCRRegionOnRun = ShowOCRRegionOnRun;
            model.ShowFoundImageRegionOnRun = ShowFoundImageRegionOnRun;
            model.ShowClickPositionOnRun = ShowClickPositionOnRun;
            model.OCRRegionOverlay = OCRRegionOverlay;
            model.FoundImageOverlay = FoundImageOverlay;
            model.ClickPositionOverlay = ClickPositionOverlay;
            model.DebugMode = DebugMode;
            model.DefaultSimilarityThreshold = DefaultSimilarityThreshold;
            model.DefaultWaitTime = DefaultWaitTime;
            model.DefaultTimeout = DefaultTimeout;
            model.DefaultClicks = DefaultClicks;
            model.StartHotKey = StartHotKey;
            model.StopHotKey = StopHotKey;
        }
    }

    // ===== 设置窗口主 ViewModel =====
    // ===== 日志上传设置 ViewModel =====
    public partial class UploadSettingsViewModel : ObservableObject
    {
        private bool _enabled;
        private string _serverUrl = string.Empty;
        private string _deviceId = string.Empty;
        private string _apiKey = string.Empty;
        private string _statusText = string.Empty;

        public bool Enabled { get => _enabled; set => SetProperty(ref _enabled, value); }
        public string ServerUrl { get => _serverUrl; set => SetProperty(ref _serverUrl, value); }
        public string DeviceId { get => _deviceId; set => SetProperty(ref _deviceId, value); }
        public string ApiKey { get => _apiKey; set => SetProperty(ref _apiKey, value); }
        public string StatusText { get => _statusText; set => SetProperty(ref _statusText, value); }

        public UploadSettingsViewModel(UploadSettingsModel model)
        {
            Enabled = model.Enabled;
            ServerUrl = model.ServerUrl ?? string.Empty;
            DeviceId = model.DeviceId ?? string.Empty;
            if (UploadSecretProtection.TryUnprotect(model.ApiKeyProtected, out string plain))
                ApiKey = plain;
        }

        public void ApplyTo(UploadSettingsModel model)
        {
            model.Enabled = Enabled;
            model.ServerUrl = (ServerUrl ?? string.Empty).Trim();
            model.DeviceId = (DeviceId ?? string.Empty).Trim();
            model.ApiKeyProtected = UploadSecretProtection.Protect(ApiKey ?? string.Empty);
            model.ApiKey = ApiKey ?? string.Empty;
        }

        [RelayCommand]
        private async Task TestConnectionAsync()
        {
            StatusText = LanguageService.GetLocalizedString("Settings_UploadTesting", "正在测试连接…");
            try
            {
                var result = await LogUploadService.Instance.TestConnectionAsync(ServerUrl, DeviceId, ApiKey);
                if (result.Ok)
                {
                    StatusText = string.Format(
                        LanguageService.GetLocalizedString("Settings_UploadTestOk", "连接成功：设备 {0}（{1}）"),
                        string.IsNullOrWhiteSpace(result.DeviceId) ? DeviceId : result.DeviceId,
                        string.IsNullOrWhiteSpace(result.DeviceName) ? "-" : result.DeviceName);
                }
                else if (result.Error == "MISMATCH")
                {
                    StatusText = string.Format(
                        LanguageService.GetLocalizedString("Settings_UploadDeviceMismatch",
                            "API Key 属于设备「{0}」，与填写的设备标识「{1}」不一致。"),
                        result.DeviceId, (DeviceId ?? string.Empty).Trim());
                }
                else
                {
                    StatusText = string.Format(
                        LanguageService.GetLocalizedString("Settings_UploadTestFailed", "连接失败：{0}"),
                        result.Error);
                }
            }
            catch (Exception ex)
            {
                StatusText = string.Format(
                    LanguageService.GetLocalizedString("Settings_UploadTestFailed", "连接失败：{0}"), ex.Message);
            }
        }
    }

    public partial class SettingsWindowViewModel : ObservableObject
    {
        private SettingsCategory _selectedCategory;

        private AppSettings _settings;

        public event Action WindowClosed;


        public SettingsCategory SelectedCategory { get => _selectedCategory; set => SetProperty(ref _selectedCategory, value); }
        public AppSettings Settings { get => _settings; set => SetProperty(ref _settings, value); }

        public ObservableCollection<SettingsCategory> Categories { get; } = [];


        public SettingsWindowViewModel()
        {
            Settings = SingletonLocator.Settings;
            BuildTree();
        }

        private void BuildTree()
        {
            var appNode = new SettingsCategory
            {
                Title = "App " + LanguageService.GetLocalizedString("Settings"),
                ViewModel = new AppSettingsViewModel(Settings.App),
                IsExpanded = true,
                SectionKey = "App"
            };
            appNode.Children.Add(new SettingsCategory { Title = LanguageService.GetLocalizedString("Font"), SectionKey = "App_Font" });
            appNode.Children.Add(new SettingsCategory { Title = LanguageService.GetLocalizedString("LogRetentionDays"), SectionKey = "App_Log" });

            var stepNode = new SettingsCategory
            {
                Title = "Step " + LanguageService.GetLocalizedString("Settings"),
                ViewModel = new StepSettingsViewModel(Settings.Step),
                IsExpanded = true,
                SectionKey = "Step"
            };
            stepNode.Children.Add(new SettingsCategory { Title = LanguageService.GetLocalizedString("Settings_RunBehavior"), SectionKey = "Step_Run" });
            stepNode.Children.Add(new SettingsCategory { Title = LanguageService.GetLocalizedString("DefaultStepParams"), SectionKey = "Step_Params" });
            stepNode.Children.Add(new SettingsCategory { Title = LanguageService.GetLocalizedString("Settings_FlowChart"), SectionKey = "Step_Flow" });
            stepNode.Children.Add(new SettingsCategory { Title = LanguageService.GetLocalizedString("Settings_DebugSettings"), SectionKey = "Step_Debug" });

            Categories.Add(appNode);
            Categories.Add(stepNode);

            var uploadNode = new SettingsCategory
            {
                Title = LanguageService.GetLocalizedString("Settings_Upload", "日志上传"),
                ViewModel = new UploadSettingsViewModel(Settings.Upload ?? new UploadSettingsModel()),
                IsExpanded = true,
                SectionKey = "Upload"
            };
            Categories.Add(uploadNode);

            SelectedCategory = appNode;
        }

        // 异步保存命令
        [RelayCommand]
        private async Task SaveAsync()
        {
            if (Settings.Upload == null) Settings.Upload = new UploadSettingsModel();

            // 将 ViewModel 的值回写到模型
            foreach (var cat in Categories)
            {
                if (cat.ViewModel is AppSettingsViewModel appVm)
                    appVm.ApplyTo(Settings.App);
                else if (cat.ViewModel is StepSettingsViewModel stepVm)
                    stepVm.ApplyTo(Settings.Step);
                else if (cat.ViewModel is UploadSettingsViewModel uploadVm)
                    uploadVm.ApplyTo(Settings.Upload);
            }

            bool saved = await SettingsService.SaveAsync(Settings);
            if (saved) LogUploadService.Instance.NotifySettingsChanged();
            ApplyWindowSettings();

            // 可以在这里添加保存成功的提示或关闭窗口逻辑
            string msg = LanguageService.GetLocalizedString("SaveAndBack");
            string title = LanguageService.GetLocalizedString("Save");
            var (_, popup) = WindowAsyncPopup.Show(msg, title, PopupButtons.YesCancel, MessageBoxImage.Information);
            var res = await popup;
            if (res == PopupButton.YesValue)
            {
                WindowClosed?.Invoke();
            }
        }

        private void ApplyWindowSettings()
        {
            ApplyGlobalFont(Settings.App.WindowFont);
        }

        /// <summary>
        /// 将字体设置应用到所有已打开的窗口
        /// </summary>
        public static void ApplyGlobalFont(FontModel font)
        {
            if (font == null || string.IsNullOrEmpty(font.FontFamily)) return;

            var fontFamily = new System.Windows.Media.FontFamily(font.FontFamily);
            foreach (Window window in System.Windows.Application.Current.Windows)
            {
                window.FontFamily = fontFamily;
                window.FontSize = font.FontSize;
                window.FontWeight = font.FontWeight;
                window.FontStyle = font.FontStyle;
            }
        }
    }
}
