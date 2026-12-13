// RoomLayout.SideBySide（アバターと椅子を横に並べ、その組を幅の中央に置く）の単体テスト
using NUnit.Framework;

namespace SrdCompanion.Tests
{
    public class RoomLayoutTests
    {
        [Test]
        public void PairIsCenteredAndSideBySide()
        {
            Assert.That(RoomLayout.SideBySide(0.2f, 0.25f, 0.6f, 0.02f, out float avatarX, out float chairX), Is.True);
            // 組の両端が中央から同じ距離
            Assert.That(avatarX - 0.2f, Is.EqualTo(-(chairX + 0.25f)).Within(1e-6f));
            // 間は gap
            Assert.That((chairX - 0.25f) - (avatarX + 0.2f), Is.EqualTo(0.02f).Within(1e-6f));
        }

        [Test]
        public void PairEndsAtTheEdgeOfTheRoomWhenItJustFits()
        {
            Assert.That(RoomLayout.SideBySide(0.2f, 0.25f, 0.461f, 0.02f, out float avatarX, out float chairX), Is.True);
            Assert.That(avatarX - 0.2f, Is.EqualTo(-0.46f).Within(1e-5f));
            Assert.That(chairX + 0.25f, Is.EqualTo(0.46f).Within(1e-5f));
        }

        // 実際の入力（m）: ELF-MN1 の表示空間の幅 0.06804 と内側の余白 0.01（CompanionApp.PanelWidth、RoomLayout.Inset）、
        // 倍率 19.38（身長 1.50 m の IMERIS。unity-pr の配置ログ）、椅子の幅 0.375 m（0.20 単位 × 1.875 m/単位。ビルドのログ）。
        // 体の半幅は両上腕の間の 0.8 倍で、余裕を見て 0.30 m まで。端末の画面（iPhone の縦向き）は同じ配置をアバターの正面から
        // アバターに合わせて写すので、椅子がアバターと重ならなければ前をふさがない
        const float Scale = 19.38f;
        const float HalfWidth = 0.06804f * (0.5f - 0.01f);
        const float ChairHalf = 0.375f / 2 / Scale;
        const float Gap = 0.02f / Scale;

        [TestCase(0.20f)]
        [TestCase(0.25f)]
        [TestCase(0.30f)]
        public void ImerisAndTheChairFitSideBySideInTheElfMn1(float bodyHalfMeters)
        {
            float bodyHalf = bodyHalfMeters / Scale;
            Assert.That(RoomLayout.SideBySide(bodyHalf, ChairHalf, HalfWidth, Gap, out float avatarX, out float chairX), Is.True);
            Assert.That(avatarX - bodyHalf, Is.GreaterThan(-HalfWidth));
            Assert.That(chairX + ChairHalf, Is.LessThan(HalfWidth));
            // 椅子はアバターと重ならない（端末の画面でもアバターの前に来ない）
            Assert.That((chairX - ChairHalf) - (avatarX + bodyHalf), Is.EqualTo(Gap).Within(1e-6f));
        }

        [Test]
        public void PairWiderThanTheRoomDoesNotFit()
        {
            Assert.That(RoomLayout.SideBySide(0.2f, 0.25f, 0.45f, 0.02f, out float avatarX, out float chairX), Is.False);
            Assert.That(avatarX, Is.EqualTo(0f));
            Assert.That(chairX, Is.EqualTo(0f));
        }
    }
}
