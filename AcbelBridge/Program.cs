// -----------------------------------------------------------------------------
//  AcbelBridge —— x86 桥接进程
//
//  为什么需要它：Reference\Acbel_Chroma_Test.dll 是 32 位原生 Delphi DLL，
//  64 位的 ShaoLu 主程序无法加载它（LoadLibrary 会返回 ERROR_BAD_EXE_FORMAT 193）。
//  本进程用 x86 编译，独占加载该 DLL，并通过 stdin/stdout 协议对外提供调用。
//
//  当前只暴露两个函数（按需求）：
//     open    -> ACBEL_DATABASE_OPEN()                        验证与数据库是否连通
//     insert  -> ACBEL_INSERT_DATA(db, 上传资料, 镭雕程式文件名)  ★会写入 MES 生产库
//
//  协议（UTF-8，一行一请求，一行一响应；参数一律 Base64(UTF-8) 以免分隔符/编码问题）
//     请求:  <命令>[\t<base64 arg1>[\t<base64 arg2>]]
//            ping
//            open
//            validate\t<base64 上传资料>                     （只做字段校验，不碰数据库/DLL 调用）
//            insert\t<base64 上传资料>\t<base64 镭雕程式文件名>
//            quit
//     响应:  OK\t<base64 负载>      负载是文本（可能是多行 key=value）
//            FAIL\t<base64 说明>
//
//  返回值口径（见 Reference\镭雕DLL說明-文本.md）：
//      ACBEL_DATABASE_OPEN 成功返回 "database"，失败返回 "0}數據庫無法連接" / "連接DB Connection ERROR"
//      ACBEL_INSERT_DATA   成功返回 "1"，失败返回 "0}…"（业务卡控）或 "2}…"（内部异常，需重试）
//  两者都是 ANSI 字符串指针（PChar），不是整数。
//
//  运行环境（DLL 里硬编码的绝对路径，实测行为）：
//      D:\CHROMA\FAC_CODE.txt   缺失 → OPEN 内部读取异常被吞掉，返回 "0}數據庫無法連接"（看着像连不上库）
//                               内容第一行第一个字符决定 BDE 别名：H→BSFC / P→BSFC2 / E→ESFC / M→MMRP2，
//                               其它字符→AMDB。文件必须是**无 BOM** 的纯文本，否则首字符不是 H。
//      D:\AMZ_LOG\              缺失 → OPEN 一开始写 D:\AMZ_LOG\DB_LOG.txt 就抛 Delphi 异常（0xEEDFADE）冲出 DLL
//      D:\TEST_DATA1\           缺失 → ACBEL_INSERT_DATA 写 D:\TEST_DATA1\LOG1.txt 时同样抛异常
//      以上三项启动时自动补齐（只补缺失的，已存在不动）；--no-prepare-env 可关闭，
//      --fac-code 可指定写入 FAC_CODE.txt 的厂区代码（默认 H）。
//
//  安全约束：
//      * insert 必须先用 open 成功拿到 database 串，否则直接拒绝，**不会调用 DLL**；
//      * insert 的第 2 个参数（上传资料）按 27 段字段规范二次校验（共享源码 Shared\AcbelInsertDataSpec.cs），
//        不通过同样拒绝且不写库；--no-validate 可关闭，--allow-extra-fields 允许字段数多于 27；
//      * 任何一次调用都带超时（默认 60s），超时返回 FAIL，避免数据库不可达时永久挂住；
//      * stdout 只输出协议行，诊断信息走 stderr。
//
//  命令行：
//      AcbelBridge.exe [--dll <Acbel_Chroma_Test.dll 路径>] [--call-timeout <秒>]
//                      [--no-validate] [--allow-extra-fields]
//                      [--no-prepare-env] [--fac-code <厂区代码>] [--version]
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using AcbelMes;

namespace AcbelBridge
{
    internal static class Program
    {
        private const string DefaultDllName = "Acbel_Chroma_Test.dll";

        // 两套系统同名 DLL 的导出在运行期按系统显式 LoadLibrary / GetProcAddress 调用：
        // 不能依赖 DllImport("Acbel_Chroma_Test.dll")，否则程序目录里的同名文件可能被误加载。
        [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi)]
        private delegate IntPtr Export0();
        [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi)]
        private delegate IntPtr Export1(IntPtr a1);
        [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi)]
        private delegate IntPtr Export2(IntPtr a1, IntPtr a2);
        [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi)]
        private delegate IntPtr Export3(IntPtr a1, IntPtr a2, IntPtr a3);
        [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi)]
        private delegate IntPtr Export4(IntPtr a1, IntPtr a2, IntPtr a3, IntPtr a4);
        [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi)]
        private delegate IntPtr Export5(IntPtr a1, IntPtr a2, IntPtr a3, IntPtr a4, IntPtr a5);
        [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi)]
        private delegate IntPtr Export6(IntPtr a1, IntPtr a2, IntPtr a3, IntPtr a4, IntPtr a5, IntPtr a6);
        [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi)]
        private delegate IntPtr Export7(IntPtr a1, IntPtr a2, IntPtr a3, IntPtr a4, IntPtr a5, IntPtr a6, IntPtr a7);
        [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi)]
        private delegate IntPtr Export8(IntPtr a1, IntPtr a2, IntPtr a3, IntPtr a4, IntPtr a5, IntPtr a6, IntPtr a7, IntPtr a8);
        [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi)]
        private delegate IntPtr Export9(IntPtr a1, IntPtr a2, IntPtr a3, IntPtr a4, IntPtr a5, IntPtr a6, IntPtr a7, IntPtr a8, IntPtr a9);
        [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi)]
        private delegate IntPtr Export10(IntPtr a1, IntPtr a2, IntPtr a3, IntPtr a4, IntPtr a5, IntPtr a6, IntPtr a7, IntPtr a8, IntPtr a9, IntPtr a10);

        [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Ansi)]
        private static extern IntPtr LoadLibraryA(string path);

        [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Ansi)]
        private static extern IntPtr GetProcAddress(IntPtr module, string name);

        private static string _dllPath;
        private static AcbelSystem _system = AcbelSystem.Legacy;
        private static string _dllOverride;
        private static IntPtr _dllHandle;
        private static readonly object _exportGate = new object();
        private static readonly Dictionary<string, Delegate> _exportCache = new Dictionary<string, Delegate>(StringComparer.OrdinalIgnoreCase);
        private static int _callTimeoutMs = 60000;
        private static bool _validate = true;
        private static bool _allowExtraFields;
        private static bool _prepareEnv = true;
        private static string _facCode = "H";
        private static string _envError;
        private static bool _consoleMode;
        private static bool _protocolMode;
        private static bool _allowWrite;
        private static StreamWriter _out;
        private static StreamReader _in;

        /// <summary>--console：进入控制台命令集（手工控制全部 23 个导出）。</summary>
        internal static bool AllowWrite { get { return _allowWrite; } }
        internal static string DllPath { get { return _dllPath; } }
        internal static AcbelSystem SelectedSystem { get { return _system; } }
        internal static int CallTimeoutMs { get { return _callTimeoutMs; } }

        /// <summary>当前库名（open 成功后的返回值），控制台里可用 @db 引用。</summary>
        internal static string Database
        {
            get { return _database; }
            set { _database = value; }
        }

        // ---- DLL 硬编码依赖的 D 盘运行环境（缺哪个会出什么事，见文件头注释） ----
        private static readonly string[] EnvDirectories =
        {
            @"D:\AMZ_LOG",
            @"D:\TEST_DATA1",
            @"D:\CHROMA"
        };

        private const string FacCodePath = @"D:\CHROMA\FAC_CODE.txt";

        /// <summary>上一次 ACBEL_DATABASE_OPEN 成功返回的库名，作为 ACBEL_INSERT_DATA 的第 1 个参数。</summary>
        private static string _database;

        private static int Main(string[] args)
        {
            try
            {
                var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
                stdout.AutoFlush = true;
                _out = stdout;
                _in = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
                Console.OutputEncoding = new UTF8Encoding(false);

                if (!ParseArgs(args)) return 2;
                PrepareEnvironment();

                // 双击启动（标准输入没被重定向）＝人机交互，直接进控制台；
                // 被主程序拉起（stdin 走管道）时保持行协议。--console / --protocol 可强制指定。
                if (_consoleMode || (!_protocolMode && !Console.IsInputRedirected)) return ConsoleSession.Run();

                string line;
                while ((line = _in.ReadLine()) != null)
                {
                    line = line.TrimEnd('\r', '\n');
                    if (line.Length == 0) continue;

                    string[] parts = line.Split('\t');
                    string cmd = parts[0].Trim().ToLowerInvariant();
                    Log("→ " + DescribeRequest(line));

                    if (cmd == "quit") return 0;
                    if (cmd == "ping") { ReplyOk(PingReport()); continue; }
                    if (cmd == "help") { ReplyOk(ConsoleSession.BuildHelp()); continue; }
                    if (cmd == "validate")
                    {
                        if (parts.Length < 2) { ReplyFail("validate 需要 1 个参数：上传资料"); continue; }
                        string payload;
                        try { payload = FromB64(parts[1]); }
                        catch (Exception ex) { ReplyFail("参数不是合法的 Base64：" + ex.Message); continue; }
                        AcbelPayloadValidationResult v = AcbelInsertDataValidator.Validate(payload, _allowExtraFields);
                        if (!v.IsValid) { ReplyFail(v.ToErrorText()); continue; }
                        ReplyOk(v.Warnings.Count == 0
                            ? "校验通过：字段数 " + AcbelInsertDataSpec.FieldCount + " 段齐全"
                            : v.ToErrorText());
                        continue;
                    }
                    if (cmd == "open") { ReplyOkOrFail(CallOpen); continue; }
                    if (cmd == "set_basic_info")
                    {
                        if (parts.Length < 4) { ReplyFail("set_basic_info 需要 3 个参数：工单号、站别/工号、线别"); continue; }
                        string wo, se, ln;
                        try
                        {
                            wo = FromB64(parts[1]);
                            se = FromB64(parts[2]);
                            ln = FromB64(parts[3]);
                        }
                        catch (Exception ex) { ReplyFail("参数不是合法的 Base64：" + ex.Message); continue; }
                        ReplyOkOrFail(() => CallSetBasicInfo(wo, se, ln));
                        continue;
                    }
                    if (cmd == "chkbar_code")
                    {
                        if (parts.Length < 3) { ReplyFail("chkbar_code 需要 2 个参数：条码、站别/工号"); continue; }
                        string barcode, se;
                        try
                        {
                            barcode = FromB64(parts[1]);
                            se = FromB64(parts[2]);
                        }
                        catch (Exception ex) { ReplyFail("参数不是合法的 Base64：" + ex.Message); continue; }
                        ReplyOkOrFail(() => CallCheckBarcode(barcode, se));
                        continue;
                    }
                    if (cmd == "insert")
                    {
                        if (parts.Length < 3) { ReplyFail("insert 需要 2 个参数：上传资料、镭雕程式文件名"); continue; }
                        string payload, program;
                        try
                        {
                            payload = FromB64(parts[1]);
                            program = FromB64(parts[2]);
                        }
                        catch (Exception ex) { ReplyFail("参数不是合法的 Base64：" + ex.Message); continue; }
                        ReplyOkOrFail(() => CallInsert(payload, program));
                        continue;
                    }
                    ReplyFail("未知命令：" + cmd + "（可用：ping / help / open / set_basic_info / chkbar_code / insert / quit）");
                }
                return 0;
            }
            catch (Exception ex)
            {
                try { ReplyFail("桥接进程异常：" + ex.GetType().Name + ": " + ex.Message); } catch { }
                return 1;
            }
        }

        // ------------------------------------------------------------------ 参数
        private static bool ParseArgs(string[] args)
        {
            _dllPath = null;
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--help":
                    case "-h":
                        Console.Error.WriteLine("AcbelBridge [--console|--protocol] [--system legacy|mas] [--allow-write] [--dll <path>] [--call-timeout <seconds>] [--no-validate] [--allow-extra-fields] [--no-prepare-env] [--fac-code <code>] [--log|--no-log] [--version]");
                        Console.Error.WriteLine("  双击运行（或加 --console）＝控制台命令集；被主程序用管道拉起时自动走行协议。");
                        Console.Error.WriteLine("  --system         目标系统：legacy=旧系统（默认），mas=新系统（MAS/MES）");
                        Console.Error.WriteLine("  --protocol      强制走行协议（stdin 管道 + Base64）");
                        Console.Error.WriteLine("  --allow-write   允许执行会写 MES 生产库的命令（控制台默认拒绝）");
                        return false;
                    case "--version":
                        Console.Error.WriteLine("AcbelBridge 1.1.0 (x86 bridge for Acbel_Chroma_Test.dll)");
                        return false;
                    case "--console":
                        _consoleMode = true;
                        break;
                    case "--protocol":
                        _protocolMode = true;
                        break;
                    case "--allow-write":
                        _allowWrite = true;
                        break;
                    case "--log":
                        _logEnabled = true;
                        break;
                    case "--no-log":
                        _logEnabled = false;
                        break;
                    case "--dll":
                        if (i + 1 >= args.Length) { Console.Error.WriteLine("--dll 缺少参数"); return false; }
                        _dllOverride = Path.GetFullPath(args[++i]);
                        break;
                    case "--system":
                        if (i + 1 >= args.Length) { Console.Error.WriteLine("--system 缺少参数（legacy|mas）"); return false; }
                        if (!AcbelSystemRules.TryParseKey(args[++i], out _system))
                        {
                            Console.Error.WriteLine("--system 只能是 legacy 或 mas");
                            return false;
                        }
                        break;
                    case "--call-timeout":
                        if (i + 1 >= args.Length) { Console.Error.WriteLine("--call-timeout 缺少参数"); return false; }
                        int sec;
                        if (!int.TryParse(args[++i], out sec) || sec <= 0) { Console.Error.WriteLine("--call-timeout 需要正整数秒"); return false; }
                        _callTimeoutMs = sec * 1000;
                        break;
                    case "--no-validate":
                        _validate = false;
                        break;
                    case "--allow-extra-fields":
                        _allowExtraFields = true;
                        break;
                    case "--no-prepare-env":
                        _prepareEnv = false;
                        break;
                    case "--fac-code":
                        if (i + 1 >= args.Length) { Console.Error.WriteLine("--fac-code 缺少参数"); return false; }
                        string code = args[++i];
                        if (string.IsNullOrWhiteSpace(code) || code.IndexOf('\r') >= 0 || code.IndexOf('\n') >= 0)
                        {
                            Console.Error.WriteLine("--fac-code 需要一行非空文本（如 H）");
                            return false;
                        }
                        _facCode = code.Trim();
                        break;
                    default:
                        Console.Error.WriteLine("未知参数：" + args[i]);
                        return false;
                }
            }
            _dllPath = ResolveDllPath(_system, _dllOverride);
            return true;
        }

        /// <summary>按系统定位 DLL：每个系统放在独立子目录，避免同名 DLL 混淆；旧系统兼容根目录旧布局。</summary>
        internal static string ResolveDllPath(AcbelSystem system, string explicitPath = null)
        {
            if (!string.IsNullOrWhiteSpace(explicitPath)) return Path.GetFullPath(explicitPath);

            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string folder = system == AcbelSystem.Mas ? "Mas" : "Legacy";
            string path = Path.Combine(baseDir, "Acbel", folder, DefaultDllName);
            if (system == AcbelSystem.Legacy && !File.Exists(path))
            {
                string legacyRoot = Path.Combine(baseDir, DefaultDllName);
                if (File.Exists(legacyRoot)) return legacyRoot;
            }
            return path;
        }

        // ------------------------------------------------------------------ 运行环境
        /// <summary>
        /// 补齐 DLL 硬编码依赖的 D 盘目录与 FAC_CODE.txt。只补缺失项，已存在的一律不动。
        /// 失败时记录 _envError，由 open/insert 在调用 DLL 之前直接拒绝，避免把
        /// “环境没准备好”伪装成 “0}數據庫無法連接”。
        /// </summary>
        private static void PrepareEnvironment()
        {
            if (!_prepareEnv) return;
            try
            {
                foreach (string dir in EnvDirectories)
                {
                    if (Directory.Exists(dir)) continue;
                    Directory.CreateDirectory(dir);
                    Console.Error.WriteLine("[AcbelBridge] 已创建目录 " + dir);
                }

                if (_system == AcbelSystem.Legacy && !File.Exists(FacCodePath))
                {
                    // 必须写成无 BOM 的纯文本：DLL 取第一行第一个字符当厂区代码。
                    File.WriteAllText(FacCodePath, _facCode, new UTF8Encoding(false));
                    Console.Error.WriteLine("[AcbelBridge] 已创建 " + FacCodePath + "，内容=" + _facCode);
                }
            }
            catch (Exception ex)
            {
                _envError = ex.GetType().Name + ": " + ex.Message;
                Console.Error.WriteLine("[AcbelBridge] 运行环境准备失败：" + _envError);
            }
        }

        /// <summary>调用 DLL 之前检查运行环境是否准备就绪。</summary>
        internal static void EnsureEnvironmentReady()
        {
            if (_envError == null) return;
            throw new InvalidOperationException(
                "DLL 依赖的 D 盘运行环境准备失败（D:\\AMZ_LOG、D:\\TEST_DATA1"
                + (_system == AcbelSystem.Legacy ? "、D:\\CHROMA\\FAC_CODE.txt" : string.Empty) + "）："
                + _envError + "。已拒绝调用 DLL。");
        }

        // ------------------------------------------------------------------ ping
        /// <summary>只做 LoadLibrary/GetProcAddress，不调用任何 DLL 函数。</summary>
        internal static string PingReport()
        {
            var sb = new StringBuilder();
            bool x86 = !Environment.Is64BitProcess;
            sb.AppendLine("bitness=" + (x86 ? "x86" : "x64"));
            sb.AppendLine("system=" + AcbelSystemRules.ToKey(_system));
            sb.AppendLine("dll=" + _dllPath);
            sb.AppendLine("dllExists=" + File.Exists(_dllPath).ToString().ToLowerInvariant());
            sb.AppendLine("callTimeoutSeconds=" + (_callTimeoutMs / 1000));
            sb.AppendLine("validateInsertData=" + _validate.ToString().ToLowerInvariant());
            sb.AppendLine("allowExtraFields=" + _allowExtraFields.ToString().ToLowerInvariant());
            sb.AppendLine("prepareEnvironment=" + _prepareEnv.ToString().ToLowerInvariant());
            sb.AppendLine("env.amzLog=" + Directory.Exists(@"D:\AMZ_LOG").ToString().ToLowerInvariant());
            sb.AppendLine("env.testData1=" + Directory.Exists(@"D:\TEST_DATA1").ToString().ToLowerInvariant());
            if (_system == AcbelSystem.Legacy)
            {
                sb.AppendLine("env.facCodeFile=" + File.Exists(FacCodePath).ToString().ToLowerInvariant());
                sb.AppendLine("env.facCode=" + _facCode);
            }
            if (_envError != null) sb.AppendLine("env.error=" + _envError);
            sb.AppendLine("insertFieldCount=" + AcbelInsertDataSpec.FieldCount);
            sb.AppendLine("insertRequiredFields=" + string.Join("/", System.Linq.Enumerable.Select(AcbelInsertDataSpec.RequiredFields, f => f.Name)));

            IntPtr h = IntPtr.Zero;
            try
            {
                h = LoadLibraryA(_dllPath);
                int err = Marshal.GetLastWin32Error();
                sb.AppendLine("loadLibrary=" + (h != IntPtr.Zero ? "ok" : "failed"));
                if (h == IntPtr.Zero) sb.AppendLine("loadLibraryError=" + err);
                foreach (string name in new[] { "ACBEL_DATABASE_OPEN", "ACBEL_SET_BASIC_INFO", "CHKBAR_CODE", "ACBEL_INSERT_DATA" })
                {
                    IntPtr p = h == IntPtr.Zero ? IntPtr.Zero : GetProcAddress(h, name);
                    sb.AppendLine("export." + name + "=" + (p != IntPtr.Zero).ToString().ToLowerInvariant());
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine("loadLibrary=exception");
                sb.AppendLine("loadLibraryError=" + ex.GetType().Name + ": " + ex.Message);
            }
            return sb.ToString();
        }

        // ------------------------------------------------------------------ 调用
        internal static string CallOpen()
        {
            EnsureEnvironmentReady();
            LogNetworkCheck("open");
            string result = RunGuarded(() => InvokeExport("ACBEL_DATABASE_OPEN", new IntPtr[0]));
            // 旧系统成功返回库名 database；新系统返回存储过程 P_RESULT 原文
            if (AcbelSystemRules.IsOk(_system, result))
                _database = result;
            else
                _database = null;
            return result;
        }

        /// <summary>
        /// 调用 DLL 前打印一次网络/环境检查（一律走 stderr，主程序会落进日志）。
        /// DLL 内部的「验证网络」步骤由厂商 DLL 自己输出，这里补充我们这一侧能看到的信息。
        /// </summary>
        internal static void LogNetworkCheck(string phase)
        {
            try
            {
                var sb = new StringBuilder();
                sb.Append("[AcbelBridge] 网络检查(" + phase + ")：time=" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                try
                {
                    sb.Append("; networkAvailable=" + System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable());
                    int up = 0;
                    foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                    {
                        if (nic.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up) up++;
                    }
                    sb.Append("; nicsUp=" + up);
                }
                catch (Exception ex)
                {
                    sb.Append("; networkCheckError=" + ex.Message);
                }
                sb.Append("; dll=" + _dllPath);
                sb.Append("; db=" + (_database ?? "（未 open）"));
                Console.Error.WriteLine(sb.ToString());
            }
            catch { }
        }

        private static string CallInsert(string uploadData, string programFile)
        {
            EnsureEnvironmentReady();
            LogNetworkCheck("insert");
            if (string.IsNullOrEmpty(_database))
                throw new InvalidOperationException(
                    "尚未成功执行 open：ACBEL_INSERT_DATA 的第 1 个参数必须是 ACBEL_DATABASE_OPEN 返回的库名。已拒绝调用（未写库）。");
            if (string.IsNullOrEmpty(uploadData))
                throw new InvalidOperationException("上传资料为空，已拒绝调用（未写库）。");

            // 第 2 道闸门：按 27 段字段规范校验上传资料（客户端已校验过，这里防绕过）
            if (_validate)
            {
                AcbelPayloadValidationResult v = AcbelInsertDataValidator.Validate(uploadData, _allowExtraFields);
                if (!v.IsValid)
                    throw new InvalidOperationException("上传资料校验未通过，已拒绝调用（未写库）：\n" + v.ToErrorText());
                if (v.Warnings.Count > 0)
                    Console.Error.WriteLine("[AcbelBridge] 上传资料校验提示：" + v.ToErrorText());
            }

            string db = _database;
            return RunGuardedString(() => InvokeExportString("ACBEL_INSERT_DATA", db, uploadData, programFile ?? string.Empty));
        }

        /// <summary>基础资料校验（扫码后写入工单/站别工号/线别）。</summary>
        private static string CallSetBasicInfo(string workOrder, string stationEmp, string line)
        {
            EnsureEnvironmentReady();
            if (string.IsNullOrEmpty(_database))
                throw new InvalidOperationException("尚未成功执行 open：ACBEL_SET_BASIC_INFO 的第 1 个参数必须是 ACBEL_DATABASE_OPEN 返回的库名。已拒绝调用。");
            LogNetworkCheck("set_basic_info");
            return RunGuardedString(() => InvokeExportString("ACBEL_SET_BASIC_INFO", _database, workOrder ?? string.Empty, stationEmp ?? string.Empty, line ?? string.Empty));
        }

        /// <summary>条码检查（扫码得到的条码）。</summary>
        private static string CallCheckBarcode(string barcode, string stationEmp)
        {
            EnsureEnvironmentReady();
            if (string.IsNullOrEmpty(_database))
                throw new InvalidOperationException("尚未成功执行 open：CHKBAR_CODE 需要先打开数据库。已拒绝调用。");
            if (string.IsNullOrWhiteSpace(barcode))
                throw new InvalidOperationException("条码为空，已拒绝调用。");
            LogNetworkCheck("chkbar_code");
            // 厂商签名：CHKBAR_CODE(db, 站别+工号, 条码)；旧桥接曾把三个参数传错位，这里统一按真实签名调用
            return RunGuardedString(() => InvokeExportString("CHKBAR_CODE", _database, stationEmp ?? string.Empty, barcode));
        }

        /// <summary>调用导出：参数是已分配的 ANSI 缓冲指针，返回 DLL 的 PChar 指针。</summary>
        internal static IntPtr InvokeExport(string exportName, IntPtr[] args)
        {
            Delegate fn = GetExportDelegate(exportName, args == null ? 0 : args.Length);
            try
            {
                switch (args == null ? 0 : args.Length)
                {
                    case 0: return ((Export0)fn)();
                    case 1: return ((Export1)fn)(args[0]);
                    case 2: return ((Export2)fn)(args[0], args[1]);
                    case 3: return ((Export3)fn)(args[0], args[1], args[2]);
                    case 4: return ((Export4)fn)(args[0], args[1], args[2], args[3]);
                    case 5: return ((Export5)fn)(args[0], args[1], args[2], args[3], args[4]);
                    case 6: return ((Export6)fn)(args[0], args[1], args[2], args[3], args[4], args[5]);
                    case 7: return ((Export7)fn)(args[0], args[1], args[2], args[3], args[4], args[5], args[6]);
                    case 8: return ((Export8)fn)(args[0], args[1], args[2], args[3], args[4], args[5], args[6], args[7]);
                    case 9: return ((Export9)fn)(args[0], args[1], args[2], args[3], args[4], args[5], args[6], args[7], args[8]);
                    case 10: return ((Export10)fn)(args[0], args[1], args[2], args[3], args[4], args[5], args[6], args[7], args[8], args[9]);
                    default: throw new NotSupportedException("导出参数个数不支持：" + args.Length);
                }
            }
            catch (Exception ex) when (!(ex is EntryPointNotFoundException) && !(ex is DllNotFoundException))
            {
                // 保持厂商包装层原有的异常分类由调用方处理；这里只补充日志上下文
                Console.Error.WriteLine("[AcbelBridge] 调用导出失败 " + exportName + "：" + ex.Message);
                throw;
            }
        }

        /// <summary>把托管字符串按 ANSI 写入临时缓冲后调用导出，结果按 ANSI 转回字符串。</summary>
        internal static string InvokeExportString(string exportName, params string[] args)
        {
            int n = args == null ? 0 : args.Length;
            IntPtr[] buffers = new IntPtr[n];
            try
            {
                for (int i = 0; i < n; i++)
                {
                    byte[] bytes = Encoding.Default.GetBytes(args[i] ?? string.Empty);
                    buffers[i] = Marshal.AllocHGlobal(bytes.Length + 1);
                    Marshal.Copy(bytes, 0, buffers[i], bytes.Length);
                    Marshal.WriteByte(buffers[i], bytes.Length, 0);
                }
                IntPtr ret = InvokeExport(exportName, buffers);
                return ret == IntPtr.Zero ? string.Empty : (Marshal.PtrToStringAnsi(ret) ?? string.Empty);
            }
            finally
            {
                for (int i = 0; i < n; i++)
                {
                    if (buffers[i] != IntPtr.Zero) Marshal.FreeHGlobal(buffers[i]);
                }
            }
        }

        private static Delegate GetExportDelegate(string exportName, int argCount)
        {
            string key = exportName + "#" + argCount;
            lock (_exportGate)
            {
                Delegate cached;
                if (_exportCache.TryGetValue(key, out cached)) return cached;

                EnsureDllLoaded();
                IntPtr proc = GetProcAddress(_dllHandle, exportName);
                if (proc == IntPtr.Zero)
                    throw new EntryPointNotFoundException("DLL 缺少导出：" + exportName + "（" + _dllPath + "）");

                Type delegateType;
                switch (argCount)
                {
                    case 0: delegateType = typeof(Export0); break;
                    case 1: delegateType = typeof(Export1); break;
                    case 2: delegateType = typeof(Export2); break;
                    case 3: delegateType = typeof(Export3); break;
                    case 4: delegateType = typeof(Export4); break;
                    case 5: delegateType = typeof(Export5); break;
                    case 6: delegateType = typeof(Export6); break;
                    case 7: delegateType = typeof(Export7); break;
                    case 8: delegateType = typeof(Export8); break;
                    case 9: delegateType = typeof(Export9); break;
                    case 10: delegateType = typeof(Export10); break;
                    default: throw new NotSupportedException("导出参数个数不支持：" + argCount);
                }
                Delegate fn = Marshal.GetDelegateForFunctionPointer(proc, delegateType);
                _exportCache[key] = fn;
                return fn;
            }
        }

        private static void EnsureDllLoaded()
        {
            if (_dllHandle != IntPtr.Zero) return;
            if (string.IsNullOrEmpty(_dllPath) || !File.Exists(_dllPath))
                throw new FileNotFoundException("找不到 DLL：" + _dllPath, _dllPath);
            IntPtr h = LoadLibraryA(_dllPath);
            if (h == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                throw new InvalidOperationException("加载 DLL 失败（Win32=" + err + "）：" + _dllPath);
            }
            _dllHandle = h;
        }

        /// <summary>当前所选 DLL 是否导出该函数（只查询，不调用）。</summary>
        internal static bool IsExportAvailable(string exportName)
        {
            try
            {
                lock (_exportGate) EnsureDllLoaded();
                return GetProcAddress(_dllHandle, exportName) != IntPtr.Zero;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>把 ANSI 字符串指针转成 string。</summary>
        private static string PtrToString(IntPtr p)
        {
            return p == IntPtr.Zero ? null : Marshal.PtrToStringAnsi(p);
        }

        /// <summary>带超时地执行一次 DLL 调用；超时抛 TimeoutException（不阻塞桥接进程）。</summary>
        private static string RunGuarded(Func<IntPtr> call)
        {
            return PtrToString(RunGuardedPtr(call));
        }

        /// <summary>带超时地执行一次返回托管字符串的调用（参数缓冲与结果转换都在调用线程内完成）。</summary>
        private static string RunGuardedString(Func<string> call)
        {
            string result = null;
            Exception error = null;
            var done = new ManualResetEventSlim(false);
            var t = new Thread(() =>
            {
                try { result = call(); }
                catch (Exception ex) { error = ex; }
                finally { done.Set(); }
            });
            t.IsBackground = true;
            t.Name = "AcbelCall";
            t.Start();
            if (!done.Wait(_callTimeoutMs))
                throw new TimeoutException("调用超过 " + (_callTimeoutMs / 1000) + " 秒未返回（数据库不可达或 DLL 弹出对话框）；桥接进程仍可用，但该调用线程已放弃。");
            if (error != null) throw error;
            return result;
        }

        /// <summary>带超时地执行一次 DLL 调用，返回原始指针（控制台命令需要读回输出参数）。</summary>
        internal static IntPtr RunGuardedPtr(Func<IntPtr> call)
        {
            IntPtr result = IntPtr.Zero;
            Exception error = null;
            var done = new ManualResetEventSlim(false);

            var t = new Thread(() =>
            {
                try { result = call(); }
                catch (Exception ex) { error = ex; }
                finally { done.Set(); }
            });
            t.IsBackground = true;
            t.Name = "AcbelCall";
            t.Start();

            if (!done.Wait(_callTimeoutMs))
                throw new TimeoutException("调用超过 " + (_callTimeoutMs / 1000) + " 秒未返回（数据库不可达或 DLL 弹出对话框）；桥接进程仍可用，但该调用线程已放弃。");
            if (error != null) throw error;
            return result;
        }

        // ------------------------------------------------------------------ 协议
        private static void ReplyOk(string text) { WriteLine("OK\t" + ToB64(text ?? string.Empty)); }

        private static void ReplyOkOrFail(Func<string> call)
        {
            try { ReplyOk(call()); }
            catch (TimeoutException ex) { ReplyFail("TIMEOUT: " + ex.Message); }
            catch (Exception ex) { ReplyFail(ex.GetType().Name + ": " + ex.Message); }
        }

        private static void ReplyFail(string message) { WriteLine("FAIL\t" + ToB64(message ?? string.Empty)); }

        private static void WriteLine(string s)
        {
            Log("← " + DescribeReply(s));
            _out.Write(s);
            _out.Write('\n');
            _out.Flush();
        }

        private static readonly object _logGate = new object();

#if DEBUG
        private static bool _logEnabled = true;
#else
        private static bool _logEnabled = false;
#endif

        private static string _logPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "AcbelBridge.log");

        /// <summary>请求日志：把 Base64 参数还原成文本（换行转义成 \n，保证一条请求只占一行）。</summary>
        private static string DescribeRequest(string line)
        {
            string[] parts = line.Split('\t');
            var sb = new StringBuilder(parts[0]);
            for (int i = 1; i < parts.Length; i++)
            {
                sb.Append('\t');
                try { sb.Append(FromB64(parts[i])); }
                catch { sb.Append(parts[i]); }
            }
            return Escape(sb.ToString());
        }

        /// <summary>响应日志：把 Base64 负载还原成文本。</summary>
        private static string DescribeReply(string s)
        {
            int tab = s.IndexOf('\t');
            if (tab < 0) return Escape(s);
            string payload;
            try { payload = FromB64(s.Substring(tab + 1)); }
            catch { payload = s.Substring(tab + 1); }
            return s.Substring(0, tab) + "\t" + Escape(payload);
        }

        private static string Escape(string text)
            => (text ?? string.Empty).Replace("\r", "\\r").Replace("\n", "\\n");

        /// <summary>把每一条命令与响应写入 AcbelBridge.log（Debug 默认开、Release 默认关，可用 --log / --no-log 覆盖）。</summary>
        private static void Log(string text)
        {
            if (!_logEnabled) return;
            try
            {
                string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " + text;
                if (line.Length > 2000) line = line.Substring(0, 2000) + "…";
                lock (_logGate)
                    File.AppendAllText(_logPath, line + Environment.NewLine, new UTF8Encoding(false));
            }
            catch { }
        }

        private static string ToB64(string s) { return Convert.ToBase64String(Encoding.UTF8.GetBytes(s ?? string.Empty)); }

        private static string FromB64(string s) { return Encoding.UTF8.GetString(Convert.FromBase64String(s)); }
    }
}
