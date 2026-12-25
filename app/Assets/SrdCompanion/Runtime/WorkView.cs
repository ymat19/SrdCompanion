using System;
using System.Collections.Generic;
using System.Linq;
using Cysharp.Threading.Tasks;
using Unity.AppUI.Core;
using Unity.AppUI.UI;
using UnityEngine.UIElements;
using Text = Unity.AppUI.UI.Text;

namespace SrdCompanion
{
    // やることリストと、集中した時間とレベル。レベルの円とやることの一覧は Chill with You（円の進捗の中のレベル、項目ごとのチェック）、
    // 週の集計は Fenestra の「作業統計」（前後の週への移動、合計と平均と回数のタイル、曜日ごとの棒グラフと平均の線）に倣う。
    public sealed class WorkView : ScrollView
    {
        // グラフの目盛りの間隔（分）。いちばん長い日が、4 目盛りに収まるものを選ぶ。
        static readonly int[] Steps = { 15, 30, 60, 120, 240, 360 };
        const string Weekdays = "日月火水木金土";

        readonly WorkLog work;
        readonly Panel panel;
        readonly VisualElement level = Card(), todos = Card(), week = Card(), unlocks = Card();
        // 表示している週の日曜日と、値を出す日。
        DateTime sunday = StartOfWeek(DateTime.Now);
        DateTime? picked;

        public WorkView(WorkLog work, Panel panel, float maxWidth) : base(ScrollViewMode.Vertical)
        {
            (this.work, this.panel) = (work, panel);
            horizontalScrollerVisibility = ScrollerVisibility.Hidden;
            verticalScrollerVisibility = ScrollerVisibility.Hidden;
            contentContainer.AddToClassList("companion-messages");
            contentContainer.AddToClassList("companion-conversation__column");
            contentContainer.style.maxWidth = maxWidth;
            Add(new Heading("やることと成長") { size = HeadingSize.M });
            foreach (var card in new[] { level, todos, week, unlocks }) Add(card);
            RegisterCallback<AttachToPanelEvent>(_ => work.Changed += Build);
            RegisterCallback<DetachFromPanelEvent>(_ => work.Changed -= Build);
            Build();
            LoadAsync().Forget();
        }

        async UniTaskVoid LoadAsync()
        {
            if (!await work.RefreshAsync()) Notify("最新の内容を読み込めませんでした");
        }

        void Notify(string text)
        {
            if (this.panel != null) Toast.Build(panel, text, NotificationDuration.Short).Show();
        }

        // 終えた直後に戻せるのは、Todoist と同じ。
        // App UI の Long は 2.75 秒で、読んで押すには短い。ミリ秒の値なので、Material の Snackbar で最長の 10 秒を渡す。
        void OfferUndo(string id)
        {
            Toast.Build(panel, "項目を終えました", (NotificationDuration)10000)
                .AddAction(1, "元に戻す", _ => UndoAsync(id).Forget())
                .Show();
        }

        async UniTaskVoid UndoAsync(string id)
        {
            if (!await work.ReopenAsync(id)) Notify("通信できませんでした");
        }

        static DateTime StartOfWeek(DateTime day) => day.Date.AddDays(-(int)day.DayOfWeek);

        static VisualElement Card()
        {
            var card = new VisualElement();
            card.AddToClassList("companion-diary");
            return card;
        }

        static T Styled<T>(T element, params string[] classes) where T : VisualElement
        {
            foreach (var name in classes) element.AddToClassList(name);
            return element;
        }

        static VisualElement Group(string style, params VisualElement[] children)
        {
            var group = Styled(new VisualElement(), style);
            foreach (var child in children) group.Add(child);
            return group;
        }

        public static string Duration(int seconds)
        {
            var minutes = seconds / 60;
            return minutes < 60 ? $"{minutes}分" : minutes % 60 == 0 ? $"{minutes / 60}時間" : $"{minutes / 60}時間{minutes % 60}分";
        }

        void Build()
        {
            BuildLevel();
            BuildTodos();
            BuildWeek();
            BuildUnlocks();
        }

        void BuildLevel()
        {
            level.Clear();
            var (current, total) = (work.Level, work.TotalSeconds);
            var (from, to) = (WorkLevel.SecondsFor(current), WorkLevel.SecondsFor(current + 1));
            var ring = new CircularProgress { variant = Unity.AppUI.UI.Progress.Variant.Determinate, size = Size.L, value = (float)(total - from) / (to - from), bufferValue = 1f, bufferOpacity = 0.2f };
            var number = Styled(new Text(current.ToString()) { size = TextSize.XL }, "companion-pomodoro__fill", "companion-pomodoro__cycle");
            // 残りは切り上げる。切り捨てると、レベルが上がる直前に「あと 0分」になる。
            var left = Duration((to - total + 59) / 60 * 60);
            var next = WorkLevel.Unlocks.FirstOrDefault(u => u.Level == current + 1);
            level.Add(Group("companion-work__row",
                Group("companion-work__ring", Styled(ring, "companion-pomodoro__fill"), number),
                Group("companion-work__titles",
                    new Heading($"レベル {current}") { size = HeadingSize.S },
                    new Text($"集中した時間 {Duration(total)}") { size = TextSize.M },
                    Styled(new Text($"あと {left}で レベル {current + 1}{(next == null ? "" : $"（{next.Label}）")}") { size = TextSize.M, primary = false }, "companion-work__wrap"))));
        }

        void BuildTodos()
        {
            todos.Clear();
            todos.Add(Group("companion-work__header", new Heading("やること") { size = HeadingSize.S }, new Text($"{work.Todos.Count} 件") { size = TextSize.M, primary = false }));
            if (work.Todos.Count == 0) todos.Add(Styled(new Text("「資料作りをやることに入れて」と話すと、ここに入ります") { size = TextSize.M, primary = false }, "companion-work__wrap"));
            foreach (var todo in work.Todos)
            {
                var check = new Checkbox { emphasized = true, tooltip = "終わった" };
                var remove = new IconButton("trash") { quiet = true, tooltip = "消す" };
                var titles = Group("companion-work__titles", Styled(new Text(todo.Title) { size = TextSize.L }, "companion-work__wrap"));
                var notes = new List<string>();
                if (work.Working && todo == work.Current) notes.Add("取り組み中");
                if (todo.Seconds >= 60) notes.Add($"集中 {Duration(todo.Seconds)}");
                if (notes.Count > 0) titles.Add(new Text(string.Join("・", notes)) { size = TextSize.S, primary = false });
                var row = Group("companion-work__row", check, titles, remove);
                async UniTaskVoid Change(Func<string, UniTask<bool>> change, bool undo = false)
                {
                    row.SetEnabled(false);
                    if (await change(todo.Id))
                    {
                        if (undo) OfferUndo(todo.Id);
                        return;
                    }
                    check.SetValueWithoutNotify(CheckboxState.Unchecked);
                    row.SetEnabled(true);
                    Notify("通信できませんでした。もう一度押してください");
                }
                check.RegisterValueChangedCallback(_ => Change(work.CompleteAsync, undo: true).Forget());
                remove.clicked += () =>
                {
                    var dialog = new AlertDialog { title = "この項目を消しますか？", description = todo.Title, variant = AlertSemantic.Destructive };
                    dialog.SetPrimaryAction(1, "消す", () => Change(work.RemoveAsync).Forget());
                    dialog.SetCancelAction(2, "キャンセル");
                    Modal.Build(panel, dialog).Show();
                };
                todos.Add(row);
            }
        }

        void Move(int weeks)
        {
            (sunday, picked) = (sunday.AddDays(weeks * 7), null);
            BuildWeek();
        }

        void BuildWeek()
        {
            week.Clear();
            var days = Enumerable.Range(0, 7).Select(i => work.DayOf(sunday.AddDays(i))).ToArray();
            var last = sunday.AddDays(6);
            var previous = new IconButton("caret-left", () => Move(-1)) { quiet = true, tooltip = "前の週" };
            previous.SetEnabled(work.FirstDay is { } first && first < sunday);
            var next = new IconButton("caret-right", () => Move(1)) { quiet = true, tooltip = "次の週" };
            next.SetEnabled(sunday < StartOfWeek(DateTime.Now));
            week.Add(Group("companion-work__header", new Heading("集中した時間") { size = HeadingSize.S },
                Group("companion-work__pager", previous, new Text($"{sunday.Month}/{sunday.Day} – {last.Month}/{last.Day}") { size = TextSize.M }, next)));

            var total = days.Sum(d => d.Seconds);
            var worked = days.Count(d => d.Seconds > 0);
            var average = worked == 0 ? 0 : total / worked;
            VisualElement Tile(string name, string value) => Group("companion-work__tile", new Text(name) { size = TextSize.S, primary = false }, Styled(new Text(value) { size = TextSize.L }, "companion-work__nowrap"));
            week.Add(Group("companion-work__tiles", Tile("合計", Duration(total)), Tile("1日の平均", Duration(average)), Tile("集中の回数", $"{days.Sum(d => d.Sessions)}回"), Tile("終えたこと", $"{days.Sum(d => d.Done)}件")));
            week.Add(Chart(days, average));
        }

        // App UI にも UI Toolkit にもグラフのコンポーネントが無い（App UI 2.3.3 の Runtime/UI/Components と、Unity 6000.3 の UI Toolkit の要素の
        // 一覧を調べた）ので、棒を VisualElement の高さで描く。
        VisualElement Chart(WorkLog.Day[] days, int average)
        {
            var longest = Math.Max(1, days.Max(d => d.Seconds) / 60);
            var step = Steps.FirstOrDefault(s => s * 4 >= longest);
            if (step == 0) step = Steps[^1];
            var lines = Math.Max(2, (longest + step - 1) / step);
            // 24 時間を超える日は無いので、目盛りは必ず 4 本に収まる。
            var top = lines * step * 60f;
            var plot = Styled(new VisualElement(), "companion-work__plot");
            var axis = Styled(new VisualElement(), "companion-work__axis");
            void Rule(float seconds, string style)
            {
                var rule = Styled(new VisualElement { pickingMode = PickingMode.Ignore }, "companion-work__rule", style);
                rule.style.bottom = Length.Percent(seconds / top * 100f);
                plot.Add(rule);
            }
            for (var i = 0; i <= lines; i++)
            {
                Rule(i * step * 60f, "companion-work__rule--grid");
                var label = Styled(new Text(i == 0 ? "0" : step < 60 ? $"{i * step}分" : $"{i * step / 60}時間") { size = TextSize.XS, primary = false }, "companion-work__tick");
                label.style.bottom = Length.Percent((float)i / lines * 100f);
                axis.Add(label);
            }
            // 値の文字は、押した日か、今日（ほかの週では、いちばん長い日）だけに付ける。
            var shown = picked ?? (days.Any(d => d.Date == DateTime.Now.Date && d.Seconds > 0) ? DateTime.Now.Date : days.OrderByDescending(d => d.Seconds).First().Date);
            var (columns, names) = (Styled(new VisualElement(), "companion-work__columns"), Styled(new VisualElement(), "companion-work__names"));
            foreach (var day in days)
            {
                var column = Styled(new VisualElement(), "companion-work__column");
                column.RegisterCallback<ClickEvent>(_ =>
                {
                    picked = day.Date;
                    BuildWeek();
                });
                var bar = Styled(new VisualElement { pickingMode = PickingMode.Ignore }, "companion-work__bar");
                bar.style.height = Length.Percent(day.Seconds / top * 100f);
                bar.EnableInClassList("companion-work__bar--shown", day.Date == shown);
                if (day.Date == shown && (day.Seconds > 0 || picked != null)) bar.Add(Styled(new Text(Duration(day.Seconds)) { size = TextSize.S }, "companion-work__value"));
                column.Add(bar);
                columns.Add(column);
                names.Add(Styled(new Text($"{Weekdays[(int)day.Date.DayOfWeek]}\n{day.Date.Day}") { size = TextSize.S, primary = day.Date == DateTime.Now.Date }, "companion-work__name"));
            }
            plot.Add(columns);
            if (average > 0)
            {
                Rule(average, "companion-work__rule--average");
                var label = Styled(new Text("平均") { size = TextSize.XS, primary = false }, "companion-work__average");
                label.style.bottom = Length.Percent(average / top * 100f);
                plot.Add(label);
            }
            return Group("companion-work__chart", axis, Group("companion-work__area", plot, names));
        }

        void BuildUnlocks()
        {
            unlocks.Clear();
            unlocks.Add(Group("companion-work__header", new Heading("レベルで使える物") { size = HeadingSize.S }, new Text($"{WorkLevel.Unlocks.Count(u => u.Level <= work.Level)}/{WorkLevel.Unlocks.Length}") { size = TextSize.M, primary = false }));
            var grid = Styled(new VisualElement(), "companion-work__tiles");
            foreach (var unlock in WorkLevel.Unlocks)
            {
                var open = unlock.Level <= work.Level;
                var tile = Group("companion-work__unlock",
                    new Icon { iconName = open ? unlock.Icon : "lock", size = IconSize.L },
                    Styled(new Text(unlock.Label) { size = TextSize.S, primary = open }, "companion-work__wrap", "companion-work__label"),
                    new Text(open ? "使えます" : $"レベル {unlock.Level}") { size = TextSize.XS, primary = false });
                tile.EnableInClassList("companion-work__unlock--locked", !open);
                grid.Add(tile);
            }
            unlocks.Add(grid);
        }
    }
}
