using System.Linq;

namespace SrdCompanion
{
    // 集中した時間の合計から決まるレベルと、レベルが上がると使える物。Chill with You の、作業の時間でレベルが上がり、飾りと服が開く仕様に倣う。
    // はじめから使える服と家具は、ここに入れない。
    public static class WorkLevel
    {
        public sealed class Unlock
        {
            public int Level;
            // server.py の UNLOCKS、IMERIS.json の outfits の unlock、シーンの GameObject の名前（WorkUnlocks）と同じにする。
            public string Id;
            public string Label;
            public string Icon;
        }

        public static readonly Unlock[] Unlocks =
        {
            new() { Level = 2, Id = "mug", Label = "机のマグカップ", Icon = "coffee" },
            new() { Level = 3, Id = "plant", Label = "机の観葉植物", Icon = "potted-plant" },
            new() { Level = 4, Id = "outfit_pink", Label = "ルームウェア（ピンク）", Icon = "t-shirt" },
            new() { Level = 5, Id = "lights", Label = "電球の飾りの 2 本目", Icon = "lightbulb" },
            new() { Level = 6, Id = "books", Label = "机の本", Icon = "books" },
            new() { Level = 7, Id = "outfit_blue", Label = "ルームウェア（水色）", Icon = "t-shirt" },
        };

        // 25 分の集中を、レベル 2 までに 2 回、次のレベルまでに 4 回、6 回と、2 回ずつ増やす。
        public static int SecondsFor(int level) => 25 * 60 * level * (level - 1);

        public static int Of(int totalSeconds)
        {
            var level = 1;
            while (totalSeconds >= SecondsFor(level + 1)) level++;
            return level;
        }

        public static Unlock Find(string id) => Unlocks.First(u => u.Id == id);
    }
}
