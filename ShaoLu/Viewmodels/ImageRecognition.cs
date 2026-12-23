using CommunityToolkit.Mvvm.Input;
using ShaoLu.Models;
using ShaoLu.Services;
using ShaoLu.Utils;
using ShaoLu.Views;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Point = ShaoLu.Models.Point;

namespace ShaoLu.Viewmodels.AutomationStep
{
    // 图像基类
    public abstract partial class ImageRecognitionBase : AutomationStepBase, IDisposable
    {
        // 延迟解析（与 AutomationStepBase.FileServices 一致）：两者都是 DI 单例，首次访问时解析即可，
        // 避免构造步骤对象就必须依赖已注册的 DI 容器
        private MainViewModel mainVM => SingletonLocator.Main;
        private FileServices fileServer => SingletonLocator.FileServices;
        private bool _isDisposed = false;

        #region 属性

        #region 路径

        private string _imagePath;
        private string _croppedImageName;
        private string _sourceImageName;

        /// <summary>
        /// 原图路径。
        /// 截图时指向临时目录里的原图，保存工程包后指向工程目录里的副本；
        /// 用户自己选的图则保持其原始路径。
        /// </summary>
        public string ImagePath
        {
            get => _imagePath;
            set
            {
                if (SetProperty(ref _imagePath, value))
                {
                    // 路径换了，界面上的图片名与预览图都要跟着换
                    OnPropertyChanged(nameof(SourceImageFullPath));
                    OnPropertyChanged(nameof(SourceImageDisplayText));
                    OnPropertyChanged(nameof(ImgSrc));
                }
            }
        }

        /// <summary>
        /// 原图在工程包内的相对路径，如 "images/20261109_113012_1.png"。
        /// 命名规则为「时间字符串 + 编号」；保存工程包时按此名打包，加载后按此名找回原图，
        /// 所以换机打开工程也能继续编辑原图。
        /// </summary>
        public string SourceImageName
        {
            get => _sourceImageName;
            set
            {
                if (SetProperty(ref _sourceImageName, value))
                {
                    OnPropertyChanged(nameof(SourceImageFullPath));
                    OnPropertyChanged(nameof(SourceImageDisplayText));
                }
            }
        }

        /// <summary>
        /// 原图当前真实可用的路径：优先 ImagePath（存在时），
        /// 其次工程目录里的原图（SourceImageName），最后回退历史格式 images/{Uid}_src.*。
        /// 都找不到时返回 null。
        /// </summary>
        [JsonIgnore]
        public string SourceImageFullPath
        {
            get
            {
                if (!string.IsNullOrEmpty(ImagePath))
                {
                    // 懒解压：工程包里的原图还没解出来时先解出来，不然会被当成“原图已失效”
                    ShaoLu.Utils.StepsFile.EnsureImageExtracted(ImagePath);
                    if (File.Exists(ImagePath)) return ImagePath;
                }
                return FindPackagedSourceImage();
            }
        }

        /// <summary>
        /// 详情面板路径框显示的文本：只有图片名，完整路径放在提示里（换机后路径会变，名字不会）
        /// </summary>
        [JsonIgnore]
        public string SourceImageDisplayText
        {
            get
            {
                string path = SourceImageFullPath;
                if (string.IsNullOrEmpty(path))
                    return LanguageService.GetLocalizedString("SourceImage_None", "未选择图片");
                return Path.GetFileName(path);
            }
        }

        /// <summary>
        /// 裁剪图在包内的相对路径，如 "images/{Uid}.png"
        /// </summary>
        public string CroppedImageName
        {
            get => _croppedImageName;
            set => SetProperty(ref _croppedImageName, value);
        }

        /// <summary>
        /// 运行时从工作目录解析的裁剪图完整路径
        /// </summary>
        [JsonIgnore]
        public string CroppedImageFullPath
        {
            get
            {
                if (string.IsNullOrEmpty(CroppedImageName) || string.IsNullOrEmpty(mainVM.StepImageWorkDir))
                    return null;
                return Path.Combine(mainVM.StepImageWorkDir, CroppedImageName);
            }
        }

        #endregion


        private ImageSource _croppedImg;
        private Rect _croppedRect = new();
        private double _similarityThreshold = 0.85;
        private bool _highPrecision = false;
        private double _colorThreshold = 0.95;
        private List<ClickThumb> _clickThumbs = [];


        [JsonIgnore]
        public ImageSource ImgSrc
        {
            get
            {
                // 原图路径可能已失效（换机、临时目录被清理），由 SourceImageFullPath 统一回退到包内原图
                var img = LoadImage(SourceImageFullPath);
                if (img == null)
                {
                    IsError = true;
                    ErrorMessage = LanguageService.GetLocalizedString("No_img_Warning", "No picture selected");
                }
                return img;
            }
        }

        /// <summary>
        /// 在工作目录中查找打包的原图：先按 SourceImageName 精确查找（新格式），
        /// 再回退到历史约定名 images/{Uid}_src.*；未找到返回 null
        /// </summary>
        private string FindPackagedSourceImage()
        {
            try
            {
                string workDir = mainVM?.StepImageWorkDir;
                if (string.IsNullOrEmpty(workDir)) return null;

                if (!string.IsNullOrEmpty(SourceImageName))
                {
                    string exact = Path.Combine(workDir, SourceImageName.Replace('/', Path.DirectorySeparatorChar));
                    // 懒解压：图片还留在工程包里时先解到工作目录
                    ShaoLu.Utils.StepsFile.EnsureImageExtracted(exact);
                    if (File.Exists(exact)) return exact;
                }

                string imagesDir = Path.Combine(workDir, "images");
                if (!Directory.Exists(imagesDir))
                {
                    // 旧格式原图只有 images/{Uid}_src.* 这种约定名：按前缀从包里解出来
                    string legacy = ShaoLu.Utils.StepsFile.TryExtractImageByPrefix($"images/{Uid}_src");
                    if (!string.IsNullOrEmpty(legacy)) return legacy;
                    return null;
                }
                return Directory.GetFiles(imagesDir, $"{Uid}_src.*").FirstOrDefault();
            }
            catch
            {
                return null;
            }
        }

        [JsonIgnore]
        public ImageSource CroppedImg
        {
            get
            {
                _croppedImg ??= LoadImage(CroppedImageFullPath);
                EnsureFrozenCroppedImg();
                if (_croppedImg == null)
                {
                    IsError = true;
                    ErrorMessage = LanguageService.GetLocalizedString("No_Cropimage_Warning", "No Croped picture");
                }
                return _croppedImg;
            }
            set
            {
                // 裁剪图在运行时段会被后台线程使用：赋值时先尽量冻结，未冻结对象跨线程访问会抛异常
                Autogui.FreezeIfPossible(value);
                bool changed = SetProperty(ref _croppedImg, value);

                if (value == null)
                    return;

                // 图片编辑窗口点「保存」时传进来的可能就是缓存里的同一个对象（没有重新裁剪 → 引用没变），
                // 这种也要落盘：复制出来的步骤此前共用原步骤的图片文件，保存工程后该步骤的图片就找不到了。
                if (!changed && IsCroppedImagePersisted())
                    return;

                // 落盘失败必须显式记录（IsError/ErrorMessage + 日志），不能吞掉后仍提示“已保存”
                if (!SaveCroppedImageToDisk(value))
                {
                    IsError = true;
                    ErrorMessage = LanguageService.GetLocalizedString("SaveFailed", "Save failed");
                }
            }
        }

        /// <summary>
        /// 只在内存中更新裁剪图，不写磁盘。
        /// 克隆/快照等高频路径用它：避免每次属性变更或撤销快照都产生 PNG 写盘，真正的落盘交由保存动作完成。
        /// </summary>
        internal void SetCroppedImageInMemory(ImageSource image)
        {
            Autogui.FreezeIfPossible(image);
            SetProperty(ref _croppedImg, image, nameof(CroppedImg));
        }

        /// <summary>
        /// 保证缓存中的裁剪图已冻结：无法就地冻结时改用磁盘副本（LoadImage 加载后已冻结），
        /// 避免把未冻结的 WPF 对象交给运行时段的后台线程。
        /// </summary>
        private void EnsureFrozenCroppedImg()
        {
            if (!(_croppedImg is Freezable freezable) || IsFrozenSafe(freezable))
                return;

            Autogui.FreezeIfPossible(_croppedImg);
            if (IsFrozenSafe(freezable))
                return;

            var reloaded = LoadImage(CroppedImageFullPath);
            if (reloaded != null)
                _croppedImg = reloaded;
        }

        /// <summary>读取 Freezable.IsFrozen；跨线程读取未冻结对象会抛异常，此时按“未冻结”处理</summary>
        private static bool IsFrozenSafe(Freezable freezable)
        {
            try
            {
                return freezable.IsFrozen;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 运行时段取图：优先按文件路径读图（跨线程安全），取图顺序
        /// CroppedImageFullPath → FindPackagedSourceImage() → ImagePath；
        /// 有裁剪图时只取裁剪图自己的磁盘副本，避免退化成原图导致匹配区域错误。
        /// 文件路径全部不可用时才回退 WPF 图像转换，两条路都失败时抛 "Image Convert Error."。
        /// </summary>
        internal System.Drawing.Bitmap CreateRuntimeBitmap(ImageSource sourceImage, bool hasCroppedImage)
        {
            var paths = new List<string> { CroppedImageFullPath };
            if (!hasCroppedImage)
            {
                paths.Add(FindPackagedSourceImage());
                paths.Add(ImagePath);
            }
            return Autogui.CreateRuntimeBitmap(sourceImage, paths);
        }

        public Rect CroppedRect { get => _croppedRect; set => SetProperty(ref _croppedRect, value); }


        public List<ClickThumb> ClickThumbs { get => _clickThumbs; set => _clickThumbs = value; }

        [JsonIgnore]
        public List<Point> ClickPoints => ClickThumbs.Select(x => x.ClickPoint - CroppedRect.TopLeft).ToList();

        public double SimilarityThreshold
        {
            get => _similarityThreshold;
            set
            {
                if (SetProperty(ref _similarityThreshold, value))
                {
                    if (_similarityThreshold < 0)
                    {
                        _similarityThreshold = 0;
                    }
                    else if (_similarityThreshold > 1)
                    {
                        _similarityThreshold = 1;
                    }
                }
            }
        }

        /// <summary>
        /// 高识别精度（颜色识别）：勾选后除结构相似度外，还要求颜色相似度达标
        /// </summary>
        public bool HighPrecision
        {
            get => _highPrecision;
            set => SetProperty(ref _highPrecision, value);
        }

        /// <summary>
        /// 颜色相似度阈值（0~1，仅在高识别精度启用时参与判定）
        /// </summary>
        public double ColorThreshold
        {
            get => _colorThreshold;
            set
            {
                if (SetProperty(ref _colorThreshold, value))
                {
                    if (_colorThreshold < 0)
                    {
                        _colorThreshold = 0;
                    }
                    else if (_colorThreshold > 1)
                    {
                        _colorThreshold = 1;
                    }
                }
            }
        }


        #endregion

        #region 命令

        [RelayCommand]
        private void SelectImage()
        {
            var title = LanguageService.GetLocalizedString("Select_target_pic", "Open Image File");
            var filter = LanguageService.GetLocalizedString("Image_File", "Image Files") + "(*.png;*.jpg;*.jpeg)|*.png;*.jpg;*.jpeg";
            string path = PathServices.OpenPathDialog(title, filter);
            if (string.IsNullOrEmpty(path)) return;

            // 换图后旧的原图名字作废：保存工程包时按「时间字符串 + 编号」重新生成
            SourceImageName = null;
            ImagePath = path;
        }

        /// <summary>
        /// 重命名原图（详情面板路径框的右键菜单）。
        /// 文件名改了，工程包里的原图名称一起改，保存后仍然对得上。
        /// </summary>
        [RelayCommand]
        private void RenameSourceImage()
        {
            string current = SourceImageFullPath;
            if (string.IsNullOrEmpty(current))
            {
                ShowMessage(LanguageService.GetLocalizedString("SourceImage_None", "未选择图片"), MessageBoxImage.Information);
                return;
            }

            string dir = Path.GetDirectoryName(current);
            string oldBaseName = Path.GetFileNameWithoutExtension(current);
            string extension = Path.GetExtension(current);
            if (string.IsNullOrEmpty(extension)) extension = StepSourceImageStore.DefaultExtension;

            string input = WindowTextInput.ShowAndWait(
                LanguageService.GetLocalizedString("SourceImage_RenameTitle", "重命名图片"),
                LanguageService.GetLocalizedString("SourceImage_RenamePrompt", "输入新的图片名称（不用写扩展名）："),
                oldBaseName);
            if (string.IsNullOrEmpty(input)) return; // 取消

            string newBaseName = Path.GetFileNameWithoutExtension(input.Trim());
            string newExtension = Path.GetExtension(input.Trim());
            if (string.IsNullOrEmpty(newExtension)) newExtension = extension;
            string newFileName = newBaseName + newExtension;

            if (newFileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || string.IsNullOrWhiteSpace(newBaseName))
            {
                ShowMessage(LanguageService.GetLocalizedString("SourceImage_InvalidName",
                    "图片名称不能为空，也不能包含这些字符：\\ / : * ? \" < > |"), MessageBoxImage.Warning);
                return;
            }

            string newPath = Path.Combine(dir ?? string.Empty, newFileName);
            if (string.Equals(Path.GetFullPath(newPath), Path.GetFullPath(current), StringComparison.OrdinalIgnoreCase))
                return; // 名字没变

            if (File.Exists(newPath))
            {
                ShowMessage(string.Format(LanguageService.GetLocalizedString("SourceImage_NameExists", "同名图片已存在：{0}"), newFileName),
                    MessageBoxImage.Warning);
                return;
            }

            try
            {
                File.Move(current, newPath);
                ImagePath = newPath;
                SourceImageName = BuildSourceImageName(newPath);
                IsError = false;
                _logger.Info("Source image renamed: {0} -> {1}", current, newPath);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Rename source image failed: {0}", current);
                ShowMessage(string.Format(LanguageService.GetLocalizedString("SourceImage_RenameFailed", "重命名失败：{0}"), ex.Message),
                    MessageBoxImage.Error);
            }
        }

        /// <summary>在资源管理器里定位原图（右键菜单）</summary>
        [RelayCommand]
        private void OpenSourceImageFolder()
        {
            string current = SourceImageFullPath;
            if (string.IsNullOrEmpty(current))
            {
                ShowMessage(LanguageService.GetLocalizedString("SourceImage_None", "未选择图片"), MessageBoxImage.Information);
                return;
            }
            StepSourceImageStore.ShowInExplorer(current);
        }

        /// <summary>复制原图完整路径（右键菜单）</summary>
        [RelayCommand]
        private void CopySourceImagePath()
        {
            string current = SourceImageFullPath;
            if (string.IsNullOrEmpty(current)) return;
            try
            {
                Clipboard.SetText(current);
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, "Copy source image path failed: {0}", current);
            }
        }

        /// <summary>
        /// 给定原图文件路径，算出它在工程包里的名称：
        /// 已在工程目录里的按相对路径登记，临时目录/外部文件按 images/{文件名} 登记。
        /// </summary>
        private string BuildSourceImageName(string fullPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath)) return null;

            try
            {
                string workDir = mainVM?.StepImageWorkDir;
                if (!string.IsNullOrEmpty(workDir))
                {
                    string root = Path.GetFullPath(workDir)
                        .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    string full = Path.GetFullPath(fullPath);
                    if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                        return full.Substring(root.Length).Replace('\\', '/');
                }
            }
            catch
            {
                // 路径异常时退回按文件名登记
            }

            return StepSourceImageStore.GetPackageEntryName(fullPath);
        }

        /// <summary>提示消息（异步弹窗，不阻塞步骤编辑）</summary>
        private static void ShowMessage(string message, MessageBoxImage icon)
        {
            var (_, task) = WindowAsyncPopup.Show(message,
                LanguageService.GetLocalizedString("SourceImage_RenameTitle", "重命名图片"),
                PopupButtons.OK, icon);
            _ = task;
        }

        [RelayCommand]
        private void EditImage()
        {
            if (ImgSrc != null)
            {
                WindowEditImage windowEditImage = new();
                windowEditImage.Show();
                // 使用 Background 优先级，确保 CropImage 控件完成内部布局和渲染后再设置裁剪框
                windowEditImage.Dispatcher.BeginInvoke(new Action(() =>
                {
                    windowEditImage.editImageViewModel.ImgSrc = ImgSrc;
                    windowEditImage.editImageViewModel.ImgDst = CroppedImg;
                    // 强制更新布局，确保 CropImage 的 Source 变更已触发 DrawImage
                    windowEditImage.UpdateLayout();
                    if (CroppedRect != null && (CroppedRect.Width != 0 || CroppedRect.Height != 0))
                        windowEditImage.editImageViewModel.SetCropRect(CroppedRect);
                    // 同步 CropRect 到 ViewModel，防止未裁剪直接保存时置空
                    windowEditImage.editImageViewModel.CropRect = CroppedRect;
                    if (ClickThumbs != null && ClickThumbs.Count > 0)
                        windowEditImage.editImageViewModel.SetThumbs(ClickThumbs);
                    // 传递 OCR 矩形（仅传递确实设置过区域的情况，“未设置”不当作有效区域）
                    if (this is FindImageStep findStep && findStep.HasOCRRegion)
                        windowEditImage.editImageViewModel.OCRRect = findStep.OCRRect;
                }), System.Windows.Threading.DispatcherPriority.Background);
                windowEditImage.editImageViewModel.OnImageSaved += (img, rect, clickthumbs, ocrRect) =>
                {
                    CroppedImg = img;
                    CroppedRect = rect;
                    ClickThumbs = clickthumbs;
                    // 保存 OCR 矩形：清空时统一归一化为 default(Rect) 语义，避免 Rect.Empty 的 ±∞ 进入克隆/序列化
                    if (this is FindImageStep findStep)
                    {
                        findStep.OCRRect = ocrRect;
                        findStep.EnableOCR = findStep.HasOCRRegion;
                    }
                    // 落盘失败时向上抛出：图片编辑窗口会捕获并提示“保存失败”，不再继续弹“已保存”
                    if (!LastCroppedImageSaved)
                    {
                        IsError = true;
                        ErrorMessage = LanguageService.GetLocalizedString("SaveFailed", "Save failed");
                        throw new InvalidOperationException(ErrorMessage);
                    }
                    IsError = false;
                };
            }
        }

        [RelayCommand]
        private void CaptureFullScreen()
        {
            using var bmp = Autogui.CaptureScreen();
            ApplyCapture(bmp);
        }

        [RelayCommand]
        private void CaptureRegion()
        {
            var win = new WindowSelectRegion();
            if (win.ShowDialog() != true || win.SelectedRegion == Rect.Empty) return;

            // SelectedRegion 是 WPF 逻辑像素（含虚拟桌面负坐标原点），CaptureScreenRegion 需要物理像素，
            // 两者坐标系必须一致，否则高 DPI 或副屏下截取区域会偏移
            double dpiX = OCRService.CachedDpiX;
            double dpiY = OCRService.CachedDpiY;
            var region = new System.Drawing.Rectangle(
                (int)(win.SelectedRegion.X * dpiX), (int)(win.SelectedRegion.Y * dpiY),
                (int)(win.SelectedRegion.Width * dpiX), (int)(win.SelectedRegion.Height * dpiY));
            using var bmp = Autogui.CaptureScreenRegion(region);
            ApplyCapture(bmp);
        }

        [RelayCommand]
        private void CaptureWindow()
        {
            var win = new WindowSelectWindowTitle();
            if (win.ShowDialog() != true || win.SelectedHandle == IntPtr.Zero) return;

            // 将目标窗口前置后截取其区域
            NativeMethods.SetForegroundWindow(win.SelectedHandle);
            Thread.Sleep(300);
            if (!NativeMethods.GetWindowRect(win.SelectedHandle, out var rect)) return;

            // GetWindowRect 返回的已经是屏幕物理像素（与 CaptureScreenRegion 同一坐标系，含副屏负坐标），
            // 不能再除以 DPI 缩放，否则窗口截取区域会缩小偏移
            var region = new System.Drawing.Rectangle(
                rect.Left, rect.Top,
                rect.Right - rect.Left, rect.Bottom - rect.Top);
            using var bmp = Autogui.CaptureScreenRegion(region);
            ApplyCapture(bmp);
        }

        /// <summary>
        /// 截图落地为新原图：原图先存到本机临时目录（保存工程包时再打包进包内），
        /// 重置裁剪/点击点状态并打开图片编辑窗口
        /// </summary>
        private void ApplyCapture(System.Drawing.Bitmap bmp)
        {
            if (bmp == null) return;
            try
            {
                // 时间字符串 + 编号命名，落到临时目录：不占工程目录，保存时才打包
                string fullPath = StepSourceImageStore.CreateTempImagePath();
                bmp.Save(fullPath, System.Drawing.Imaging.ImageFormat.Png);

                // 重置裁剪与点击点状态，截图作为新原图
                CroppedImageName = null;
                _croppedImg = null;
                CroppedRect = new Rect();
                ClickThumbs = [];
                SourceImageName = StepSourceImageStore.GetPackageEntryName(fullPath);
                ImagePath = fullPath;
                IsError = false;
                OnPropertyChanged(nameof(ImgSrc));

                // 截图后直接打开图片编辑窗口进行裁剪
                EditImage();
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Capture failed");
            }
        }

        #endregion

        private ImageSource LoadImage(params string[] paths)
        {
            foreach (var path in paths)
            {
                try
                {
                    if (string.IsNullOrEmpty(path)) continue;
                    // 懒解压：图片还留在工程包里时先解到工作目录
                    ShaoLu.Utils.StepsFile.EnsureImageExtracted(path);
                    if (File.Exists(path))
                    {
                        // 用 StreamSource 流式加载：避免 UriSource 按 URI 缓存导致同路径文件更新后仍返回旧图，且不锁文件
                        var bitmap = new System.Windows.Media.Imaging.BitmapImage();
                        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read))
                        {
                            bitmap.BeginInit();
                            bitmap.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                            bitmap.StreamSource = fs;
                            bitmap.EndInit();
                        }
                        bitmap.Freeze(); // 冻结以提高性能并允许跨线程访问
                        IsError = false;
                        return bitmap;
                    }
                }
                catch (Exception ex)
                {
                    IsError = true;
                    ErrorMessage = LanguageService.GetLocalizedString("Loading_img_Warning", "Error loading image");
                    _logger.Error(ex, ErrorMessage);
                }
            }

            return null;
        }

        #region 文件操作

        private bool _lastCroppedImageSaved = true;

        /// <summary>
        /// 最近一次裁剪图落盘是否成功。
        /// 保存窗口在触发保存后据此判断是否提示失败（失败时不再弹“已保存”）。
        /// </summary>
        [JsonIgnore]
        public bool LastCroppedImageSaved => _lastCroppedImageSaved;

        /// <summary>
        /// 将裁剪后的图片保存到工作目录 images/{Uid}.png
        /// </summary>
        /// <returns>是否成功落盘；失败时写日志并返回 false（不抛异常）</returns>
        public bool SaveCroppedImageToDisk(ImageSource imageSource)
        {
            if (imageSource == null)
            {
                _lastCroppedImageSaved = false;
                return false;
            }

            try
            {
                string workDir = mainVM.StepImageWorkDir;
                if (string.IsNullOrEmpty(workDir))
                {
                    // 若尚未设置工作目录，使用临时目录
                    workDir = Path.Combine(Path.GetTempPath(), "AutoShaoLu", "images");
                    mainVM.StepImageWorkDir = workDir;
                }

                string imagesDir = Path.Combine(workDir, "images");
                if (!Directory.Exists(imagesDir))
                    Directory.CreateDirectory(imagesDir);

                string extension = ResolveCroppedImageExtension();
                string fileName = $"{Uid}{extension}";
                string fullPath = Path.Combine(imagesDir, fileName);

                if (imageSource is BitmapSource bitmapSource)
                {
                    var encoder = GetEncoderByExtension(extension);
                    if (encoder != null)
                    {
                        using (var stream = new FileStream(fullPath, FileMode.Create))
                        {
                            encoder.Frames.Add(BitmapFrame.Create(bitmapSource));
                            encoder.Save(stream);
                        }
                        CroppedImageName = BuildCroppedImageEntryName();
                        _lastCroppedImageSaved = true;
                        _logger.Info("Cropped image saved to: {0}", fullPath);
                        return true;
                    }
                }

                // 不是可编码的位图，视为保存失败（避免只改了名字却没有真实文件）
                _lastCroppedImageSaved = false;
                _logger.Warn("Cropped image skipped: unsupported image source type {0}", imageSource.GetType().Name);
                return false;
            }
            catch (Exception ex)
            {
                _lastCroppedImageSaved = false;
                _logger.Error(ex, "Failed to save cropped image");
                return false;
            }
        }

        /// <summary>裁剪图条目名：images/{本步骤 Uid}{扩展名}</summary>
        private string BuildCroppedImageEntryName() => $"images/{Uid}{ResolveCroppedImageExtension()}";

        /// <summary>裁剪图扩展名：跟随原图扩展名，未知时用 .png</summary>
        private string ResolveCroppedImageExtension()
        {
            string extension = string.IsNullOrEmpty(ImagePath) ? null : Path.GetExtension(ImagePath)?.ToLower();
            return string.IsNullOrEmpty(extension) ? ".png" : extension;
        }

        /// <summary>
        /// 裁剪图是否已经按本步骤自己的 Uid 落过盘（条目名对得上且文件真实存在）。
        /// 复制出来的步骤带着原步骤的图片名，必须视为“还没落盘”，否则它会一直引用别人的图片文件。
        /// </summary>
        private bool IsCroppedImagePersisted()
        {
            if (string.IsNullOrEmpty(CroppedImageName))
                return false;

            string fullPath = CroppedImageFullPath;
            if (!string.IsNullOrEmpty(fullPath)) ShaoLu.Utils.StepsFile.EnsureImageExtracted(fullPath);
            if (string.IsNullOrEmpty(fullPath) || !File.Exists(fullPath))
                return false;

            return string.Equals(CroppedImageName, BuildCroppedImageEntryName(), StringComparison.OrdinalIgnoreCase);
        }

        private BitmapEncoder GetEncoderByExtension(string extension)
        {
            return extension.ToLower() switch
            {
                ".jpg" or ".jpeg" => new JpegBitmapEncoder(),
                ".bmp" => new BmpBitmapEncoder(),
                ".gif" => new GifBitmapEncoder(),
                _ => new PngBitmapEncoder(),
            };
        }


        #region IDisposable Implementation

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (!_isDisposed)
            {
                if (disposing)
                {
                    _croppedImg = null;
                }

                _isDisposed = true;
            }
        }

        ~ImageRecognitionBase()
        {
            Dispose(false);
        }

        #endregion

        #endregion
    }


    // 识图步骤
    public class ClickImageStep : ImageRecognitionBase
    {
        private int _clicks = 1;
        private double _clickGap = 0.1;
        private double _nextClickTime = 0.2;
        private double _timeout = 3;


        public int Clicks { get => _clicks; set => SetProperty(ref _clicks, value); }
        public double ClickGap { get => _clickGap; set => SetProperty(ref _clickGap, value); }
        public double Timeout { get => _timeout; set => SetProperty(ref _timeout, value); }
        public double NextClickTime { get => _nextClickTime; set => SetProperty(ref _nextClickTime, value); }

        private System.Collections.ObjectModel.ObservableCollection<Models.MouseActionItem> _mouseActions = new() { new Models.MouseActionItem() };
        /// <summary>鼠标动作序列（顺序执行）</summary>
        public System.Collections.ObjectModel.ObservableCollection<Models.MouseActionItem> MouseActions { get => _mouseActions; set => SetProperty(ref _mouseActions, value); }

        [System.Text.Json.Serialization.JsonIgnore]
        private RelayCommand addMouseActionCommand;
        [System.Text.Json.Serialization.JsonIgnore]
        public RelayCommand AddMouseActionCommand => addMouseActionCommand ??= new RelayCommand(() => MouseActions.Add(new Models.MouseActionItem()));

        [System.Text.Json.Serialization.JsonIgnore]
        private RelayCommand removeMouseActionCommand;
        [System.Text.Json.Serialization.JsonIgnore]
        public RelayCommand RemoveMouseActionCommand => removeMouseActionCommand ??= new RelayCommand(() => { if (MouseActions.Count > 1) MouseActions.RemoveAt(MouseActions.Count - 1); });

        [System.Text.Json.Serialization.JsonIgnore]
        private RelayCommand<object> editDragPathCommand;
        /// <summary>编辑指定动作的拖拽路径（参数：MouseActionItem）</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public RelayCommand<object> EditDragPathCommand => editDragPathCommand ??= new RelayCommand<object>(EditDragPath, null);

        private void EditDragPath(object parameter)
        {
            // 图像步骤的拖拽：预览原图与点击点，按住左键在相邻点击点间绘制移动轨迹
            if (parameter is Models.MouseActionItem item)
            {
                var window = new Views.WindowDragPathClick(ImgSrc, ClickThumbs, CroppedRect, item);
                window.Show();
                window.Activate();
            }
        }

        public ClickImageStep() : base()
        {
            Type = StepType.ClickImage;
        }
        public ClickImageStep(string name) : base()
        {
            Type = StepType.ClickImage;
            Name = name;
        }
        public ClickImageStep(string name, string description) : base()
        {
            Type = StepType.ClickImage;
            Name = name;
            Description = description;
        }

        public override AutomationStepBase Clone()
        {
            var clonedImg = (CroppedImg as BitmapSource)?.Clone();
            var res = new ClickImageStep(Name, Description)
            {
                Type = Type,
                TrueGotoUid = TrueGotoUid,
                FalseGotoUid = FalseGotoUid,
                IsNeed = IsNeed,
                EnableLog = EnableLog,
                GotoLimitGotoUid = GotoLimitGotoUid, TrueGotoMaxCount = TrueGotoMaxCount, FalseGotoMaxCount = FalseGotoMaxCount, TrueGotoTimeoutSeconds = TrueGotoTimeoutSeconds, FalseGotoTimeoutSeconds = FalseGotoTimeoutSeconds,
                ImagePath = ImagePath,
                SourceImageName = SourceImageName,
                // 复用原步骤在包内的裁剪图，保证克隆体保存后仍能解析到同一张图
                CroppedImageName = CroppedImageName,
                CroppedRect = new(CroppedRect.X, CroppedRect.Y, CroppedRect.Width, CroppedRect.Height),
                ClickThumbs = ClickThumbs?.Select(t => t.Clone()).ToList(),
                SimilarityThreshold = SimilarityThreshold,
                HighPrecision = HighPrecision,
                ColorThreshold = ColorThreshold,
                Clicks = Clicks,
                ClickGap = ClickGap,
                WaitTime = WaitTime,
                Timeout = Timeout,
                MouseActions = new(MouseActions?.Select(a => a.Clone()).ToList()),
            };
            // 裁剪图只做内存克隆：克隆/快照是高频路径，不再每次都写 PNG（落盘由保存动作负责）
            if (clonedImg != null)
                res.SetCroppedImageInMemory(clonedImg);
            return res;
        }

        public override async Task<bool> RunAsync(CancellationToken cancellationToken)
        {
            var cropped = CroppedImg;
            var sourceImage = (cropped ?? ImgSrc) ?? throw new Exception("No image available for clicking.");

            // 优先按磁盘文件取图，子线程不再依赖 WPF ImageSource 的线程归属
            var img = CreateRuntimeBitmap(sourceImage, cropped != null);

            try
            {
                // 如果没有设置点击点，使用图像中心点作为默认点击位置
                var clickPoints = ClickPoints;
                if (clickPoints == null || clickPoints.Count == 0)
                {
                    var center = new Point(
                        (int)(sourceImage.Width / 2),
                        (int)(sourceImage.Height / 2));
                    clickPoints = new List<Point> { center };
                }

                // 等待时间按秒换算毫秒：必须 (int)(WaitTime * 1000)，否则小数秒会被截断成 0
                var rect = await Task.Run(async () =>
                {
                    await Task.Delay((int)(WaitTime * 1000), cancellationToken);
                    if (MouseActions != null && MouseActions.Count > 0)
                        return Autogui.ClickImageOnScreenEx(img, Autogui.Position.LeftTop, clickPoints, SimilarityThreshold, MouseActions.ToList(), NextClickTime, 0, Timeout, HighPrecision, ColorThreshold);
                    return Autogui.ClickImageOnScreenEx(img, Autogui.Position.LeftTop, clickPoints, SimilarityThreshold, Clicks, ClickGap, NextClickTime, 0, Timeout, HighPrecision, ColorThreshold);
                });
                IsTrue = !rect.IsEmpty;
                IsError = false;
                ErrorType = StepErrorType.None;

                // 填充执行结果
                LastResult = new StepExecutionResult
                {
                    IsTrue = IsTrue,
                    Similarity = rect.Similarity,
                    ClickPosition = rect.IsEmpty ? null : rect.Center,
                };

                return IsTrue;
            }
            finally
            {
                // 无论成功、失败还是取消都释放 GDI+ 位图，避免长时间运行泄漏
                img.Dispose();
            }
        }
    }

    // 条件步骤
    public class FindImageStep : ImageRecognitionBase
    {

        private double _gaptime = 0.1;
        public double GapTime { get => _gaptime; set => SetProperty(ref _gaptime, value); }


        private double _timeout = 3;
        public double Timeout { get => _timeout; set => SetProperty(ref _timeout, value); }

        #region OCR 功能

        private bool _enableOCR = false;
        /// <summary>
        /// 是否启用 OCR 识别（在找到图片后对指定区域进行文字识别）
        /// </summary>
        public bool EnableOCR { get => _enableOCR; set => SetProperty(ref _enableOCR, value); }

        private Rect _ocrRect = new();
        /// <summary>
        /// OCR 识别区域（相对于原图像素坐标，在编辑窗口中设置）。
        /// “未设置”统一用 default(Rect)（X/Y/Width/Height 均为 0）表示：
        /// Rect.Empty 的 X/Y 为 +∞、Width/Height 为 -∞，用 new Rect(...) 重建会抛 ArgumentException，
        /// JSON 序列化 ±∞ 也会失败。写入时统一归一化，读取时由 SafeRectJsonConverter 兜底，保证克隆与旧文件反序列化正常。
        /// </summary>
        [JsonConverter(typeof(SafeRectJsonConverter))]
        public Rect OCRRect
        {
            get => _ocrRect;
            set
            {
                // Rect.Empty（含 ±∞ 的哨兵值）一律归一化为 default(Rect)，其余数值保持原样
                var normalized = value.IsEmpty ? default : value;
                if (SetProperty(ref _ocrRect, normalized))
                    OnPropertyChanged(nameof(OCRRegionText));
            }
        }

        /// <summary>
        /// 是否已设置有效的 OCR 区域（宽高都大于 0 才算；未设置时为 default(Rect)）
        /// </summary>
        [JsonIgnore]
        public bool HasOCRRegion => !OCRRect.IsEmpty && OCRRect.Width > 0 && OCRRect.Height > 0;

        /// <summary>OCR 扩展是否可用（OCR 区域识别需要单独的扩展包）</summary>
        [JsonIgnore]
        public bool IsOcrAvailable => Services.OCRService.IsAvailable;

        public override void OnOcrAvailabilityChanged()
        {
            OnPropertyChanged(nameof(IsOcrAvailable));
            OnPropertyChanged(nameof(OcrUnavailableHint));
            OnPropertyChanged(nameof(OcrUnavailableVisibility));
        }

        /// <summary>OCR 扩展不可用提示文字（可用时为空字符串）</summary>
        [JsonIgnore]
        public string OcrUnavailableHint => Services.OCRService.IsAvailable
            ? string.Empty
            : Services.OCRService.UnavailableReason;

        /// <summary>OCR 扩展不可用提示的可见性（已设置 OCR 区域但扩展未安装时提示）</summary>
        [JsonIgnore]
        public System.Windows.Visibility OcrUnavailableVisibility =>
            !Services.OCRService.IsAvailable && HasOCRRegion
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;

        private string _ocrResultPreview;
        /// <summary>
        /// OCR 识别结果预览
        /// </summary>
        [JsonIgnore]
        public string OCRResultPreview
        {
            get => _ocrResultPreview;
            set => SetProperty(ref _ocrResultPreview, value);
        }

        /// <summary>
        /// OCR 区域描述文本（用于 UI 显示）
        /// </summary>
        [JsonIgnore]
        public string OCRRegionText
        {
            get
            {
                if (!HasOCRRegion)
                    return LanguageService.GetLocalizedString("OCR_NoRegion", "未选择区域");
                return $"X:{OCRRect.X:F0}, Y:{OCRRect.Y:F0}, W:{OCRRect.Width:F0}, H:{OCRRect.Height:F0}";
            }
        }

        #endregion

        public FindImageStep() : base()
        {
            Type = StepType.FindImage;
        }
        public FindImageStep(string name) : base()
        {
            Type = StepType.FindImage;
            Name = name;
        }
        public FindImageStep(string name, string description) : base()
        {
            Type = StepType.FindImage;
            Name = name;
            Description = description;
        }

        public override AutomationStepBase Clone()
        {
            var clonedImg = (CroppedImg as BitmapSource)?.Clone();
            var res = new FindImageStep(Name, Description)
            {
                Type = Type,
                TrueGotoUid = TrueGotoUid,
                FalseGotoUid = FalseGotoUid,
                IsNeed = IsNeed,
                ImagePath = ImagePath,
                SourceImageName = SourceImageName,
                // 复用原步骤在包内的裁剪图，保证克隆体保存后仍能解析到同一张图
                CroppedImageName = CroppedImageName,
                CroppedRect = new(CroppedRect.X, CroppedRect.Y, CroppedRect.Width, CroppedRect.Height),
                ClickThumbs = ClickThumbs?.Select(t => t.Clone()).ToList(),
                SimilarityThreshold = SimilarityThreshold,
                HighPrecision = HighPrecision,
                ColorThreshold = ColorThreshold,
                WaitTime = WaitTime,
                GapTime = GapTime,
                Timeout = Timeout,
                EnableOCR = EnableOCR,
                // OCRRect 用 IsEmpty 判断后再重建：Rect.Empty 的 ±∞ 直接 new Rect(...) 会抛 ArgumentException
                OCRRect = OCRRect.IsEmpty ? default : new(OCRRect.X, OCRRect.Y, OCRRect.Width, OCRRect.Height),
                EnableLog = EnableLog,
                GotoLimitGotoUid = GotoLimitGotoUid, TrueGotoMaxCount = TrueGotoMaxCount, FalseGotoMaxCount = FalseGotoMaxCount, TrueGotoTimeoutSeconds = TrueGotoTimeoutSeconds, FalseGotoTimeoutSeconds = FalseGotoTimeoutSeconds,
                ConditionMode = ConditionMode,
                Conditions = new(Conditions),
            };
            // 裁剪图只做内存克隆：克隆/快照是高频路径，不再每次都写 PNG（落盘由保存动作负责）
            if (clonedImg != null)
                res.SetCroppedImageInMemory(clonedImg);
            return res;
        }

        public override async Task<bool> RunAsync(CancellationToken cancellationToken)
        {
            var cropped = CroppedImg;
            var sourceImage = (cropped ?? ImgSrc) ?? throw new Exception("No image available for finding.");
            // 优先按磁盘文件取图，子线程不再依赖 WPF ImageSource 的线程归属
            var img = CreateRuntimeBitmap(sourceImage, cropped != null);
            AutoRect res;
            try
            {
                res = await Task.Run(async () =>
                {
                    // 等待时间按秒换算毫秒：必须 (int)(WaitTime * 1000)，否则小数秒会被截断成 0
                    await Task.Delay((int)(WaitTime * 1000), cancellationToken);
                    return Autogui.FindImageOnScreen(img, SimilarityThreshold, GapTime, Timeout, HighPrecision, ColorThreshold);
                });
            }
            finally
            {
                // 无论成功、失败还是取消都释放 GDI+ 位图
                img.Dispose();
            }
            IsTrue = !res.IsEmpty;
            IsError = false;
            ErrorType = StepErrorType.None;

            // 调试：标示找到图像的区域
            if (IsTrue && Utils.SingletonLocator.Settings.Step.ShowFoundImageRegionOnRun)
            {
                double dpiX = Services.OCRService.CachedDpiX;
                double dpiY = Services.OCRService.CachedDpiY;
                var srcImg = (CroppedImg ?? ImgSrc) as System.Windows.Media.Imaging.BitmapSource;
                double imgW = srcImg?.PixelWidth ?? 0;
                double imgH = srcImg?.PixelHeight ?? 0;
                var foundRegion = new Rect(
                    res.LeftTop.X / dpiX, res.LeftTop.Y / dpiY,
                    imgW / dpiX, imgH / dpiY);
                await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                    Views.WindowRegionOverlay.ShowRegion(foundRegion, Utils.SingletonLocator.Settings.Step.FoundImageOverlay.Color, Utils.SingletonLocator.Settings.Step.FoundImageOverlay.Duration));
            }

            // OCR 识别（如果启用且找到图片）
            string ocrText = null;
            if (EnableOCR && IsTrue && HasOCRRegion)
            {
                if (!Services.OCRService.IsAvailable)
                {
                    // OCR 引擎由单独的扩展提供：未安装时图像匹配照常成功，只跳过文字识别并提示原因
                    OCRResultPreview = Services.OCRService.UnavailableReason;
                    _logger.Warn("OCR skipped (extension not installed): {0}", Name);
                }
                else
                {
                    // res.LeftTop 是物理像素坐标（来自 OpenCV 模板匹配），需除以 DPI 缩放转为逻辑像素
                    // OCRRect 是相对于原图的坐标，需减去 CroppedRect 偏移得到相对于裁剪图的坐标
                    double dpiX = Services.OCRService.CachedDpiX;
                    double dpiY = Services.OCRService.CachedDpiY;
                    double ocrScreenX = (res.LeftTop.X + OCRRect.X - CroppedRect.X) / dpiX;
                    double ocrScreenY = (res.LeftTop.Y + OCRRect.Y - CroppedRect.Y) / dpiY;
                    var screenRegion = new Rect(ocrScreenX, ocrScreenY, OCRRect.Width / dpiX, OCRRect.Height / dpiY);

                    // 如果设置开启，在屏幕上标示 OCR 区域
                    if (Utils.SingletonLocator.Settings.Step.ShowOCRRegionOnRun)
                    {
                        await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                            Views.WindowRegionOverlay.ShowRegion(screenRegion, Utils.SingletonLocator.Settings.Step.OCRRegionOverlay.Color, Utils.SingletonLocator.Settings.Step.OCRRegionOverlay.Duration));
                    }

                    ocrText = await Task.Run(() => Services.OCRService.RecognizeRegion(screenRegion), cancellationToken);
                    OCRResultPreview = string.IsNullOrWhiteSpace(ocrText)
                        ? LanguageService.GetLocalizedString("OCR_NoResult", "未识别到文本")
                        : ocrText;
                }
            }

            // 填充执行结果
            LastResult = new StepExecutionResult
            {
                IsTrue = IsTrue,
                Similarity = res.Similarity,
                ClickPosition = res.IsEmpty ? null : res.Center,
                OCRText = ocrText,
                TextSource = "OCR",
            };

            return IsTrue;
        }
    }

    /// <summary>
    /// 矩形 JSON 读写转换器（仅用于 OCR 区域这类“可能未设置”的矩形）。
    /// 目的：永远不写出 ±∞/NaN（Rect.Empty 的哨兵会导致 Utf8JsonWriter 抛异常），
    /// 并能兼容历史文件里已经写坏的 ±∞/负宽高数据（读取时归一化为 default(Rect)，不抛异常、不丢整个步骤文件）。
    /// 字段名保持 X/Y/Width/Height，与 System.Text.Json 默认格式一致，旧版本读取新文件不受影响。
    /// </summary>
    internal sealed class SafeRectJsonConverter : JsonConverter<Rect>
    {
        public override Rect Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                // 兼容历史上可能出现的 null / 数字等异常写法：直接跳过并视为未设置
                reader.Skip();
                return default;
            }

            double x = 0, y = 0, width = 0, height = 0;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    break;
                }
                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    reader.Skip();
                    continue;
                }

                string name = reader.GetString();
                reader.Read();
                double value = 0;
                if (reader.TokenType == JsonTokenType.Number)
                {
                    value = reader.GetDouble();
                }
                else
                {
                    // 值不是数字（null/嵌套对象等异常写法）：跳过，按未设置处理
                    reader.Skip();
                }
                switch (name)
                {
                    case nameof(Rect.X): x = value; break;
                    case nameof(Rect.Y): y = value; break;
                    case nameof(Rect.Width): width = value; break;
                    case nameof(Rect.Height): height = value; break;
                }
            }

            // ±∞ / NaN / 负宽高（Rect.Empty 或历史坏数据）统一视为“未设置区域”
            if (!IsFinite(x) || !IsFinite(y) || !IsFinite(width) || !IsFinite(height)
                || width <= 0 || height <= 0)
            {
                return default;
            }
            return new Rect(x, y, width, height);
        }

        public override void Write(Utf8JsonWriter writer, Rect value, JsonSerializerOptions options)
        {
            // 未设置时写全 0，且对任何非有限值/非正宽高做兜底，绝不把 ±∞ 写进文件
            Rect rect = value.IsEmpty ? default : value;
            double width = IsFinite(rect.Width) && rect.Width > 0 ? rect.Width : 0;
            double height = IsFinite(rect.Height) && rect.Height > 0 ? rect.Height : 0;
            double x = width > 0 && height > 0 && IsFinite(rect.X) ? rect.X : 0;
            double y = width > 0 && height > 0 && IsFinite(rect.Y) ? rect.Y : 0;

            writer.WriteStartObject();
            writer.WriteNumber(nameof(Rect.X), x);
            writer.WriteNumber(nameof(Rect.Y), y);
            writer.WriteNumber(nameof(Rect.Width), width);
            writer.WriteNumber(nameof(Rect.Height), height);
            writer.WriteEndObject();
        }

        private static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
    }
}
