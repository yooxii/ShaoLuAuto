using ShaoLu.Services;
using System;
using System.Windows;

namespace ShaoLu.Views
{
    /// <summary>更新下载/校验/解压进度窗口。只有准备流程结束时才允许关闭。</summary>
    public partial class WindowUpdateProgress : Window
    {
        private bool _allowClose;
        private string _downloadingText;
        private string _verifyingText;
        private string _extractingText;
        private string _doneText;
        private string _doneDetailText;

        public WindowUpdateProgress()
        {
            InitializeComponent();
            Title = LanguageService.GetLocalizedString("Update_ProgressTitle", "正在更新");
            Closing += (s, e) => { if (!_allowClose) e.Cancel = true; };
        }

        /// <summary>下载 OCR 扩展等通用下载场景可覆盖阶段文案；未传的沿用更新包文案。</summary>
        public void Configure(string title, string downloadingText, string verifyingText,
            string extractingText, string doneText, string doneDetailText)
        {
            if (!string.IsNullOrWhiteSpace(title)) Title = title;
            _downloadingText = downloadingText;
            _verifyingText = verifyingText;
            _extractingText = extractingText;
            _doneText = doneText;
            _doneDetailText = doneDetailText;
        }

        public void ApplyProgress(UpdateProgress progress)
        {
            if (progress == null) return;
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.Invoke(() => ApplyProgress(progress));
                return;
            }

            switch (progress.Stage)
            {
                case UpdateProgressStage.Downloading:
                    StageText.Text = _downloadingText ?? LanguageService.GetLocalizedString("Update_StageDownloading", "正在下载更新包…");
                    Progress.IsIndeterminate = false;
                    Progress.Value = progress.Percent;
                    DetailText.Text = string.Format(
                        LanguageService.GetLocalizedString("Update_ProgressDownloadDetail", "已下载 {0:0.0} MB / {1:0.0} MB（{2:0}%）"),
                        ToMb(progress.BytesDone), ToMb(progress.TotalBytes), progress.Percent);
                    break;
                case UpdateProgressStage.Verifying:
                    StageText.Text = _verifyingText ?? LanguageService.GetLocalizedString("Update_StageVerifying", "正在校验更新包完整性…");
                    Progress.IsIndeterminate = true;
                    DetailText.Text = LanguageService.GetLocalizedString("Update_ProgressVerifyingDetail", "下载完成，正在校验文件大小与 SHA256。");
                    break;
                case UpdateProgressStage.Extracting:
                    StageText.Text = _extractingText ?? LanguageService.GetLocalizedString("Update_StageExtracting", "正在解压更新包…");
                    Progress.IsIndeterminate = false;
                    Progress.Value = progress.Percent;
                    DetailText.Text = string.Format(
                        LanguageService.GetLocalizedString("Update_ProgressExtractDetail", "已处理 {0} / {1} 个文件，已解压 {2:0.0} MB / {3:0.0} MB（{4:0}%）"),
                        progress.FilesDone, progress.FilesTotal, ToMb(progress.BytesDone), ToMb(progress.TotalBytes), progress.Percent);
                    break;
                case UpdateProgressStage.Done:
                    StageText.Text = _doneText ?? LanguageService.GetLocalizedString("Update_StageDone", "更新包已准备完成");
                    Progress.IsIndeterminate = false;
                    Progress.Value = 100;
                    DetailText.Text = _doneDetailText ?? LanguageService.GetLocalizedString("Update_ProgressDoneDetail", "下载、校验与解压均已完成。");
                    break;
            }
        }

        public void CompleteAndClose()
        {
            _allowClose = true;
            Close();
        }

        private static double ToMb(long bytes) => bytes / 1024.0 / 1024.0;
    }
}
