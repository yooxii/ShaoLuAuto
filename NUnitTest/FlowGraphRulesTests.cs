using System;
using NUnit.Framework;
using ShaoLu.Views;

namespace NUnitTest
{
    /// <summary>
    /// 流程图连线显示规则：真、假两个分支都跳到别的步骤时，顺序执行永远不会发生，
    /// 图上不再画顺序连线；只有一个分支跳走、自引用指回自己、或留空时，顺序连线照常保留。
    /// </summary>
    [TestFixture]
    public class FlowGraphRulesTests
    {
        private static readonly Guid Self = Guid.Parse("11111111-1111-1111-1111-111111111111");
        private static readonly Guid Other = Guid.Parse("22222222-2222-2222-2222-222222222222");
        private static readonly Guid Third = Guid.Parse("33333333-3333-3333-3333-333333333333");

        [Test]
        public void BothBranchesJumpAway_HidesSequenceEdge()
        {
            Assert.That(FlowGraphRules.HidesSequenceEdge(Other, Third, Self), Is.True,
                "真、假都跳到别的步骤时，顺序执行走不到，顺序连线要隐藏");
        }

        [Test]
        public void OnlyTrueBranchJumps_KeepsSequenceEdge()
        {
            Assert.That(FlowGraphRules.HidesSequenceEdge(Other, null, Self), Is.False, "假分支没跳转：仍可能顺序往下");
            Assert.That(FlowGraphRules.HidesSequenceEdge(Other, Guid.Empty, Self), Is.False, "空 Guid 视为没设置");
        }

        [Test]
        public void SelfReferenceIsNotJumpingAway()
        {
            Assert.That(FlowGraphRules.HidesSequenceEdge(Self, Other, Self), Is.False,
                "真分支指回自己：图上不画自环，顺序连线要保留");
            Assert.That(FlowGraphRules.HidesSequenceEdge(Self, Self, Self), Is.False);
        }

        [Test]
        public void BothEmpty_KeepsSequenceEdge()
        {
            Assert.That(FlowGraphRules.HidesSequenceEdge(null, null, Self), Is.False);
        }
    }
}
