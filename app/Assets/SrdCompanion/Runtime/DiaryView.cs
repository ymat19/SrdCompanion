using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using Unity.AppUI.UI;
using UnityEngine;
using UnityEngine.UIElements;
using Text = Unity.AppUI.UI.Text;

namespace SrdCompanion
{
    // 日記の一覧。「エルフの時間」（App Store 6840237882）の日記帳と同じく、シートの上に見出し、その下に、日付と曜日、題、本文、右下の署名を
    // 1 枚のカードにして置く。日付ごとに、新しい順に縦に並べる（Apple のジャーナルの「すべてのエントリー」）。
    public sealed class DiaryView : ScrollView
    {
        readonly string author;

        public DiaryView(string author, float maxWidth) : base(ScrollViewMode.Vertical)
        {
            this.author = author;
            horizontalScrollerVisibility = ScrollerVisibility.Hidden;
            verticalScrollerVisibility = ScrollerVisibility.Hidden;
            contentContainer.AddToClassList("companion-messages");
            contentContainer.AddToClassList("companion-conversation__column");
            contentContainer.style.maxWidth = maxWidth;
            Add(new Heading("日記") { size = HeadingSize.M });
        }

        public async UniTaskVoid LoadAsync(string baseUrl, string apiKey, CancellationToken closed)
        {
            var progress = new CircularProgress { size = Size.L };
            progress.AddToClassList("companion-diary__message");
            Add(progress);
            List<Diary.Entry> entries = null;
            try
            {
                entries = await Diary.FetchAsync(baseUrl, apiKey, closed);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                // JSON の例外のメッセージには日記の本文が入りうるので、型だけを出す。
                Debug.LogWarning($"[Diary] 日記を取得できなかった: {(e is UnityWebRequestException web ? $"{web.Result} {web.ResponseCode}" : e.GetType().Name)}");
            }
            progress.RemoveFromHierarchy();
            if (entries == null || entries.Count == 0)
            {
                var message = new Text(entries == null ? "日記を読み込めませんでした" : "日記はまだありません") { size = TextSize.L };
                message.AddToClassList("companion-diary__message");
                Add(message);
                return;
            }
            Debug.Log($"[Diary] 日記を表示した（{entries.Count} 件）");
            // 会話で伝えると日記が直ることは、「エルフの時間」の日記帳と同じ言葉で知らせる。
            Add(new Text("まちがってたら教えてね") { size = TextSize.M, primary = false });
            foreach (var entry in entries) Add(Card(entry));
        }

        VisualElement Card(Diary.Entry entry)
        {
            var card = new VisualElement();
            card.AddToClassList("companion-diary");
            var year = entry.Date.Year == DateTime.Now.Year ? "" : $"{entry.Date.Year}年";
            card.Add(new Text($"{year}{entry.Date.Month}月{entry.Date.Day}日（{"日月火水木金土"[(int)entry.Date.DayOfWeek]}）") { size = TextSize.M, primary = false });
            var title = new Heading(entry.Title) { size = HeadingSize.S };
            title.AddToClassList("companion-diary__title");
            card.Add(title);
            var body = new Text(entry.Body) { size = TextSize.L };
            body.AddToClassList("companion-diary__body");
            card.Add(body);
            var signature = new Text($"— {author}") { size = TextSize.M, primary = false };
            signature.AddToClassList("companion-diary__signature");
            card.Add(signature);
            return card;
        }
    }
}
