using System;
using System.Collections.Generic;
using System.Linq;
using ShaoLu.Models;
using ShaoLu.Viewmodels;
using ShaoLu.Viewmodels.AutomationStep;

namespace ShaoLu.Services
{
    /// <summary>
    /// 执行日志「详细日志」内容的生成：把步骤本次**真正产出的内容**与诊断指标汇总成一行，
    /// 步骤勾选「详细日志」后写入执行日志的详情，调试模式下同样写进调试日志。
    /// 汇总内容包括：上传 Acbel 的 27 段上传资料与各次返回码、实际键入的文本、用户输入填写的字段值
    /// （密码字段按 ****** 记录）、发出的/收到的信号内容、相似度、点击坐标、取点与超时、弹窗选择等。
    /// 纯逻辑、不依赖 WPF，便于单元测试。
    /// </summary>
    public static class StepLogDetails
    {
        /// <summary>单段内容的最大长度（字符）：超长的识别文本 / 键入文本按此截断，避免一条日志被撑爆。</summary>
        public const int MaxContentLength = 300;

        /// <summary>
        /// 生成详细日志文本；没有任何可记录内容时返回 null（调用方据此不写详情）。
        /// </summary>
        public static string Build(AutomationStepBase step, StepExecutionResult result)
        {
            if (step == null) return null;

            try
            {
                var parts = new List<string>();
                if (result != null && result.ExecutionTimeMs > 0)
                    parts.Add($"耗时 {result.ExecutionTimeMs:F0} ms");
                if (step.WaitTime > 0) parts.Add($"等待 {step.WaitTime:F2} s");
                // 失败原因（含上传Acbel 的连不上数据库/业务拒绝/函数执行失败等）统一写进详情，便于定位
                if (result != null && !string.IsNullOrEmpty(result.ErrorMessage))
                    parts.Add($"失败：{result.ErrorMessage}");

                AppendStepContent(step, result, parts);

                return parts.Count == 0 ? null : string.Join("；", parts);
            }
            catch
            {
                // 详情只是日志，取不到就当作没有，绝不影响步骤执行
                return null;
            }
        }

        /// <summary>按步骤类型取它真正产出的内容：每类只读自己真正有意义的字段。</summary>
        private static void AppendStepContent(AutomationStepBase step, StepExecutionResult result, List<string> parts)
        {
            switch (step)
            {
                case AcbelUploadStep acbel:
                    // 写库 / 试运行 + 本次上传的 27 段资料与各次返回码（详细内容由步骤在运行中收集）
                    parts.Add(acbel.DryRun ? "试运行（未写库）" : "写库上传");
                    AddIfAny(parts, acbel.LastUploadDetail);
                    break;

                case UserInputStep userInput:
                    AddIfAny(parts, BuildUserInputText(userInput));
                    break;

                case TypeTextStep typeText:
                    AddTypedText(parts, result, typeText.TextToType);
                    break;

                case TypeTextMoreStep typeMore:
                    AddTypedText(parts, result, typeMore.TextToType);
                    break;

                case TypeTextFromFileStep typeFile:
                    AddTypedText(parts, result, typeFile.TextToType);
                    break;

                case SendSignalStep send:
                    AddIfAny(parts, BuildSendSignalText(send));
                    break;

                case ReceiveSignalStep receive:
                    if (result != null && !string.IsNullOrEmpty(result.SignalValue))
                        parts.Add($"收到信号 {Describe(receive.SignalName)}={Quote(result.SignalValue)}");
                    break;

                case MouseActionStep mouse:
                    if (mouse.MouseActions != null)
                        parts.Add($"动作 {mouse.MouseActions.Count}");
                    break;

                case GetInputStep getInput:
                    parts.Add($"超时 {getInput.Timeout:F1} s");
                    if (getInput.TextPoints != null && getInput.TextPoints.Count > 0)
                        parts.Add($"取点 {getInput.TextPoints.Count}");
                    break;

                case ImageRecognitionBase image:
                    AppendImageResult(parts, result);
                    break;

                // 多图点击 / 多图查找：同样把相似度、点击坐标记进详情
                case ImagesRecognitionBase images:
                    AppendImageResult(parts, result);
                    break;

                case PopupStep popup:
                    if (result != null && !string.IsNullOrEmpty(result.PopupResult))
                        parts.Add($"选择 {result.PopupResult}");
                    break;
            }
        }

        /// <summary>图像识别结果：相似度、点击坐标、识别文本长度（识别文本本身在执行日志的「结果」列已完整显示）。</summary>
        private static void AppendImageResult(List<string> parts, StepExecutionResult result)
        {
            if (result == null) return;
            if (result.Similarity >= 0) parts.Add($"相似度 {result.Similarity:F3}");
            var click = result.ClickPosition;
            if (click != null && (click.X > 0 || click.Y > 0)) parts.Add($"点击 ({click.X:F0},{click.Y:F0})");
            if (!string.IsNullOrEmpty(result.OCRText)) parts.Add($"文本 {result.OCRText.Length} 字");
        }

        /// <summary>键入文本步骤：记下本次实际键入的内容（引用了其他步骤时取引用值）。</summary>
        private static void AddTypedText(List<string> parts, StepExecutionResult result, string fallback)
        {
            string text = result != null && result.TypedText != null ? result.TypedText : fallback;
            if (text == null) return;
            parts.Add($"键入 {Quote(text)}");
        }

        /// <summary>「用户输入」步骤：列出本次填写的字段值与字段名（密码类字段只记 ******）。</summary>
        private static string BuildUserInputText(UserInputStep step)
        {
            var fields = step.Fields;
            if (fields == null || fields.Count == 0) return null;

            var pairs = new List<string>();
            foreach (var field in fields)
            {
                if (field == null || string.IsNullOrWhiteSpace(field.Name)) continue;
                string value = field.IsPassword
                    ? (string.IsNullOrEmpty(field.Value) ? "（空）" : "******")
                    : (string.IsNullOrEmpty(field.Value) ? "（空）" : Quote(Truncate(field.Value)));
                pairs.Add(field.Name.Trim() + "=" + value);
            }

            return pairs.Count == 0 ? null : "用户输入 " + string.Join("、", pairs);
        }

        /// <summary>发出信号步骤：记下本次发出的信号名与值（取配置值，与运行时发出的一致）。</summary>
        private static string BuildSendSignalText(SendSignalStep step)
        {
            if (string.IsNullOrWhiteSpace(step.SignalName)) return null;
            string value;
            switch (step.SignalKind)
            {
                case SignalValueKind.Int:
                    value = step.SignalInt.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    break;
                case SignalValueKind.String:
                    value = step.SignalString ?? string.Empty;
                    break;
                default:
                    value = step.SignalBool ? "true" : "false";
                    break;
            }

            return $"发出信号 {Describe(step.SignalName)}={Quote(value)}";
        }

        private static void AddIfAny(List<string> parts, string text)
        {
            if (!string.IsNullOrWhiteSpace(text)) parts.Add(text);
        }

        private static string Quote(string text) => "\"" + Truncate(text) + "\"";

        private static string Truncate(string text)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= MaxContentLength) return text;
            return text.Substring(0, MaxContentLength) + "…";
        }

        private static string Describe(string text)
            => string.IsNullOrWhiteSpace(text) ? "（未命名）" : text.Trim();
    }
}
