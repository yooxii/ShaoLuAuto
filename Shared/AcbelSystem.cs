using System;

namespace AcbelMes
{
    /// <summary>
    /// 上传 Acbel 数据的目标系统：旧系统（原版 APITECH / BDE）/ 新系统（MAS，EMESC 存储过程）。
    /// 两套原生 DLL 同名不同实现，因此运行期必须按系统分开桥接进程与数据库连接。
    /// </summary>
    public enum AcbelSystem
    {
        Legacy = 0,
        Mas = 1,
    }

    /// <summary>两套系统共用的口径/解析规则（主程序与桥接进程链接同一份源码）。</summary>
    public static class AcbelSystemRules
    {
        public const string LegacyKey = "legacy";
        public const string MasKey = "mas";
        public const string LegacyDisplay = "旧系统（Acbel 原版）";
        public const string MasDisplay = "新系统（MAS/MES）";

        public static string ToKey(AcbelSystem system) => system == AcbelSystem.Mas ? MasKey : LegacyKey;

        public static string ToDisplay(AcbelSystem system) => system == AcbelSystem.Mas ? MasDisplay : LegacyDisplay;

        /// <summary>解析命令行键（legacy/mas）。</summary>
        public static bool TryParseKey(string text, out AcbelSystem system)
        {
            system = AcbelSystem.Legacy;
            if (string.IsNullOrWhiteSpace(text)) return false;
            switch (text.Trim().ToLowerInvariant())
            {
                case LegacyKey:
                case "old":
                    system = AcbelSystem.Legacy;
                    return true;
                case MasKey:
                case "new":
                    system = AcbelSystem.Mas;
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// 解析「上传系统」用户输入值：兼容旧系统/新系统显示名与常用简写。
        /// 不认识的文本返回 false，调用方应拒绝上传，绝不默认落到某一套生产库。
        /// </summary>
        public static bool TryParseChoice(string text, out AcbelSystem system)
        {
            system = AcbelSystem.Legacy;
            if (string.IsNullOrWhiteSpace(text)) return false;
            string value = text.Trim();
            switch (value.ToUpperInvariant())
            {
                case "旧系统":
                case "旧系统（ACBEL 原版）":
                case "旧":
                case "原系统":
                case "老系统":
                case "LEGACY":
                case "OLD":
                case "ACBEL":
                case "1":
                    system = AcbelSystem.Legacy;
                    return true;
                case "新系统":
                case "新系统（MAS/MES）":
                case "新":
                case "MAS":
                case "MES":
                case "NEW":
                case "EMESC":
                case "2":
                    system = AcbelSystem.Mas;
                    return true;
                default:
                    string upper = value.ToUpperInvariant();
                    if (upper.Contains("新系统") || upper.Contains("MAS") || upper.Contains("MES"))
                    {
                        system = AcbelSystem.Mas;
                        return true;
                    }
                    if (upper.Contains("旧系统") || upper.Contains("原系统") || upper.Contains("LEGACY") || upper.Contains("ACBEL"))
                    {
                        system = AcbelSystem.Legacy;
                        return true;
                    }
                    return false;
            }
        }

        /// <summary>业务卡控失败：两版都是 0 开头（旧 0}、新 0{）。</summary>
        public static bool IsBusinessFail(string dllResult)
            => !string.IsNullOrEmpty(dllResult) && dllResult[0] == '0';

        /// <summary>内部异常需重调一次：旧 2}、新 2{（或其它 2 开头）。</summary>
        public static bool IsRetryNeeded(string dllResult)
            => !string.IsNullOrEmpty(dllResult) && dllResult[0] == '2';

        /// <summary>
        /// 成功判定：旧系统沿用 1 / database 口径；新系统正常时返回存储过程 P_RESULT 原文，
        /// 只要不是空串、不是 0/2 类别就按成功处理（新系统的真实返回文本需在站点机确认）。
        /// </summary>
        public static bool IsOk(AcbelSystem system, string dllResult)
        {
            if (string.IsNullOrWhiteSpace(dllResult)) return false;
            if (IsBusinessFail(dllResult) || IsRetryNeeded(dllResult)) return false;
            if (dllResult == "1" || string.Equals(dllResult, "database", StringComparison.OrdinalIgnoreCase)) return true;
            return system == AcbelSystem.Mas;
        }

        /// <summary>取出 0 类别返回串里的错误码（兼容 0} 与 0{ 分隔）。</summary>
        public static string ExtractErrorCode(string dllResult)
        {
            if (string.IsNullOrEmpty(dllResult) || dllResult[0] != '0') return null;
            int brace = dllResult.IndexOfAny(new[] { '}', '{' });
            if (brace < 0 || brace + 1 >= dllResult.Length) return null;
            int end = brace + 1;
            while (end < dllResult.Length && !char.IsWhiteSpace(dllResult[end]) && dllResult[end] != '-' && dllResult[end] != '（')
                end++;
            return dllResult.Substring(brace + 1, end - brace - 1);
        }
    }
}
