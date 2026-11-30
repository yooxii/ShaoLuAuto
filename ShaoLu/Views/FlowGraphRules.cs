using System;

namespace ShaoLu.Views
{
    /// <summary>
    /// 流程图的连线显示规则（纯判断、不依赖任何控件，便于单独测试）。
    /// </summary>
    internal static class FlowGraphRules
    {
        /// <summary>
        /// 判断这个跳转目标是否算「跳到别的步骤」：有值、不是空 Guid、也不是指回自己。
        /// 自引用在流程图上不画线，所以不算跳走。
        /// </summary>
        internal static bool JumpsElsewhere(Guid? targetUid, Guid selfUid)
            => targetUid.HasValue && targetUid.Value != Guid.Empty && targetUid.Value != selfUid;

        /// <summary>
        /// 真、假两个分支都跳到别的步骤时，顺序执行永远不会发生，
        /// 流程图上不再画「顺序连线」，避免误以为还有一条向下走的路。
        /// </summary>
        internal static bool HidesSequenceEdge(Guid? trueGotoUid, Guid? falseGotoUid, Guid selfUid)
            => JumpsElsewhere(trueGotoUid, selfUid) && JumpsElsewhere(falseGotoUid, selfUid);
    }
}
