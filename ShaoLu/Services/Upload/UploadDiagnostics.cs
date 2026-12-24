using System;
using System.IO;
using System.Text;

namespace ShaoLu.Services.Upload
{
    /// <summary>
    /// 上传器的本机诊断日志（%AppData%\AutoShaoLu\upload.log，超过 1MB 轮换一份）。
    /// 故意不走 NLog：否则「上传成功」写进程序日志、程序日志又被上传，会形成自我循环。
    /// 这里只记状态变化与失败原因，永远不记 API Key。
    /// </summary>
    public static class UploadDiagnostics
    {
        private const long MaxBytes = 1024 * 1024;
        private static readonly object Gate = new();
        private static string _directoryOverride;

        /// <summary>测试用：改写诊断日志目录（为 null 时用 %AppData%\AutoShaoLu）</summary>
        internal static string DirectoryOverride
        {
            get => _directoryOverride;
            set => _directoryOverride = value;
        }

        public static string LogPath
        {
            get
            {
                string dir = _directoryOverride ?? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AutoShaoLu");
                return Path.Combine(dir, "upload.log");
            }
        }

        public static void Write(string message)
        {
            if (string.IsNullOrWhiteSpace(message)) return;
            try
            {
                lock (Gate)
                {
                    string path = LogPath;
                    string dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                    var info = new FileInfo(path);
                    if (info.Exists && info.Length > MaxBytes)
                    {
                        string old = path + ".old";
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(path, old);
                    }

                    string line = string.Format("{0:yyyy-MM-dd HH:mm:ss} {1}{2}",
                        DateTime.Now, message, Environment.NewLine);
                    File.AppendAllText(path, line, new UTF8Encoding(false));
                }
            }
            catch
            {
                // 诊断日志写失败不能影响上传本身
            }
        }
    }
}

