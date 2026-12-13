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

        [Test]
        public void PairWiderThanTheRoomDoesNotFit()
        {
            Assert.That(RoomLayout.SideBySide(0.2f, 0.25f, 0.45f, 0.02f, out float avatarX, out float chairX), Is.False);
            Assert.That(avatarX, Is.EqualTo(0f));
            Assert.That(chairX, Is.EqualTo(0f));
        }
    }
}
