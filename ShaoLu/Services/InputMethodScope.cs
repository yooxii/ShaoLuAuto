using NLog;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace ShaoLu.Services
{
    /// <summary>
    /// 「只收英文 / 数字」窗口（例如扫码窗口）的输入法保护。
    ///
    /// 弹出这类窗口前先切到英文状态，让扫码枪送进来的字符不再被中文输入法截走、组合或变成全角：
    /// <list type="number">
    /// <item>把当前线程的键盘布局切到英文——优先用系统已装好的英文布局（en-US 最优先），
    /// 没有时临时加载美式布局（00000409，Windows 自带）；</item>
    /// <item>窗口句柄就绪后，再把这个窗口的输入法上下文摘掉：无论现场装的是微软拼音、搜狗、日文还是韩文输入法，
    /// 都不会在这张窗口上组合输入（任何 Win32 输入法都走同一个上下文接口，所以不用一种种去适配）。</item>
    /// </list>
    /// 窗口关闭时还原原来的键盘布局与输入法上下文，不改变使用者平时用的输入法。
    ///
    /// 所有 Win32 调用都容错：切不过去也只是照原样弹窗（扫码仍然可用），绝不抛异常打断步骤。
    /// </summary>
    public sealed class InputMethodScope : IDisposable
    {
        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

        /// <summary>英文这一主语言的 LANGID 主语言编号（en-US / en-GB / en-AU… 都是 0x09）。</summary>
        private const ushort PrimaryLanguageEnglish = 0x09;

        /// <summary>en-US 的 LANGID（优先选它）。</summary>
        private const ushort LangIdEnUs = 0x0409;

        /// <summary>美式键盘布局的 KLID：几乎每台 Windows 都能加载。</summary>
        private const string UsKeyboardLayoutId = "00000409";

        [DllImport("user32.dll")]
        private static extern IntPtr GetKeyboardLayout(uint idThread);

        [DllImport("user32.dll")]
        private static extern IntPtr ActivateKeyboardLayout(IntPtr hkl, uint flags);

        [DllImport("user32.dll")]
        private static extern int GetKeyboardLayoutList(int nBuff, [Out] IntPtr[] lpList);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr LoadKeyboardLayout(string pwszKLID, uint flags);

        [DllImport("imm32.dll")]
        private static extern IntPtr ImmGetContext(IntPtr hWnd);

        [DllImport("imm32.dll")]
        private static extern IntPtr ImmAssociateContext(IntPtr hWnd, IntPtr hIMC);

        private IntPtr _savedLayout;
        private IntPtr _detachedContext;
        private IntPtr _hwnd;
        private bool _layoutSwitched;
        private bool _contextDetached;
        private bool _disposed;

        /// <summary>这次实际做了什么（写进程序日志 / 调试日志，现场排查输入法问题时用）。</summary>
        public string Description { get; private set; } = string.Empty;

        private InputMethodScope() { }

        /// <summary>
        /// 进入英文输入状态（切当前线程的键盘布局）。弹窗**之前**调用；
        /// 窗口句柄建好后把句柄交给 <see cref="ProtectWindow"/>。永不抛异常。
        /// </summary>
        public static InputMethodScope Enter()
        {
            var scope = new InputMethodScope();
            scope.SwitchToEnglishLayout();
            return scope;
        }

        /// <summary>
        /// 摘掉某个窗口的输入法上下文：该窗口上的任何输入法都不再组合输入（相当于强制英文/直接输入）。
        /// 句柄为 0、窗口没有输入法上下文、或已经摘过一次时静默跳过。
        /// </summary>
        public void ProtectWindow(IntPtr windowHandle)
        {
            if (_disposed || windowHandle == IntPtr.Zero) return;
            if (_contextDetached) return;

            try
            {
                IntPtr context = ImmGetContext(windowHandle);
                if (context == IntPtr.Zero) return;

                if (ImmAssociateContext(windowHandle, IntPtr.Zero) != IntPtr.Zero)
                {
                    _hwnd = windowHandle;
                    _detachedContext = context;
                    _contextDetached = true;
                    UpdateDescription();
                }
            }
            catch
            {
                // 输入法上下文不可用（没有 IME / 精简系统）：忽略，扫码照旧
            }
        }

        /// <summary>还原键盘布局与输入法上下文。可重复调用。</summary>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            // 先还原上下文、再还原布局：上下文属于原来的输入语言
            try
            {
                if (_contextDetached && _hwnd != IntPtr.Zero)
                {
                    _contextDetached = false;
                    ImmAssociateContext(_hwnd, _detachedContext);
                    _detachedContext = IntPtr.Zero;
                }
            }
            catch { }

            try
            {
                if (_layoutSwitched && _savedLayout != IntPtr.Zero)
                {
                    _layoutSwitched = false;
                    ActivateKeyboardLayout(_savedLayout, 0);
                }
            }
            catch { }
        }

        private void SwitchToEnglishLayout()
        {
            try
            {
                _savedLayout = GetKeyboardLayout(0);

                // 已经是英文布局：什么都不用换（关窗口时也不用还原）
                if (IsEnglishLayout(_savedLayout))
                {
                    UpdateDescription();
                    return;
                }

                IntPtr english = PickEnglishLayout(GetInstalledLayouts());
                if (english == IntPtr.Zero)
                {
                    // 系统没装英文布局：临时加载美式布局（Windows 自带，几乎不会失败）
                    english = LoadKeyboardLayout(UsKeyboardLayoutId, 0);
                }

                if (english != IntPtr.Zero && ActivateKeyboardLayout(english, 0) != IntPtr.Zero)
                {
                    _layoutSwitched = true;
                }
            }
            catch
            {
                // 切布局失败：还有「摘输入法上下文」兜底，最差也照原样弹窗
            }
            finally
            {
                UpdateDescription();
            }
        }

        private void UpdateDescription()
        {
            bool alreadyEnglish = IsEnglishLayout(_savedLayout);

            var parts = new List<string>();
            if (alreadyEnglish) parts.Add("已是英文输入");
            else if (_layoutSwitched) parts.Add("已切换到英文输入");
            else parts.Add("未能切换键盘布局");

            parts.Add(_contextDetached ? "已关闭本窗口的输入法组合" : "输入法上下文不可用");

            Description = string.Join("，", parts);

            // 正常情况只写调试级别；连键盘布局都换不过去才升级为告警，方便现场排查
            if (alreadyEnglish || _layoutSwitched)
                Logger.Debug("输入法保护：{0}", Description);
            else
                Logger.Warn("输入法保护：{0}（扫码可能受输入法影响）", Description);

            try { DebugLogService.Note("扫码窗口：" + Description); } catch { }
        }

        #region 布局选择（纯逻辑，便于单元测试）

        /// <summary>这个键盘布局的主语言是不是英文（en-US / en-GB / en-AU… 都算）。</summary>
        public static bool IsEnglishLayout(IntPtr hkl)
            => hkl != IntPtr.Zero && (GetLangId(hkl) & 0x03FF) == PrimaryLanguageEnglish;

        /// <summary>
        /// 从已安装的布局里挑一个英文布局：优先 en-US，其次任何英文布局；
        /// 一个都没有时返回 0（调用方再尝试加载美式布局）。
        /// </summary>
        public static IntPtr PickEnglishLayout(IReadOnlyList<IntPtr> layouts)
        {
            if (layouts == null) return IntPtr.Zero;

            foreach (IntPtr hkl in layouts)
            {
                if (GetLangId(hkl) == LangIdEnUs) return hkl;
            }

            foreach (IntPtr hkl in layouts)
            {
                if (IsEnglishLayout(hkl)) return hkl;
            }

            return IntPtr.Zero;
        }

        /// <summary>取 HKL 低 16 位的 LANGID（高 16 位是布局的设备句柄，不参与判断）。</summary>
        public static ushort GetLangId(IntPtr hkl)
            => hkl == IntPtr.Zero ? (ushort)0 : (ushort)(hkl.ToInt64() & 0xFFFF);

        private static IntPtr[] GetInstalledLayouts()
        {
            try
            {
                int count = GetKeyboardLayoutList(0, null);
                if (count <= 0) return Array.Empty<IntPtr>();

                var layouts = new IntPtr[count];
                int written = GetKeyboardLayoutList(count, layouts);
                if (written <= 0) return Array.Empty<IntPtr>();
                if (written < layouts.Length) Array.Resize(ref layouts, written);
                return layouts;
            }
            catch
            {
                return Array.Empty<IntPtr>();
            }
        }

        #endregion
    }
}
