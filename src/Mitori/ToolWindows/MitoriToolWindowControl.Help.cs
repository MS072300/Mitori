using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using static Mitori.Localization.Text;

namespace Mitori.ToolWindows
{
    /// <summary>
    /// 「使い方」タブ: Mitori が何をするか、どこを押せばよいか、困ったときの見方を、初めての人向けにまとめる。
    /// 詳しい説明は README にあり、ここは「全体の地図」。タブの名前はリンクで、押すとそのタブへ移る。
    /// 文を読まなくても流れが分かるよう、手順は絵（アイコンと矢印）で、印は実物の見た目で出す。
    /// まとまりとアイコンは、上のタブの切り替え（MitoriToolWindowControl.Navigation.cs）と同じにする。
    /// 中身は固定なので、ウィンドウを作るときに 1 回だけ組み立てる。
    /// </summary>
    public partial class MitoriToolWindowControl
    {
        /// <summary>やりたいこと別の入口の 1 行。</summary>
        private sealed class HelpEntry
        {
            public HelpEntry(string want, TabItem tab, string how)
            {
                Want = want;
                Tab = tab;
                How = how;
            }

            public string Want { get; }

            public TabItem Tab { get; }

            public string How { get; }
        }

        private void HelpButton_Click(object sender, RoutedEventArgs e) => HelpTab.IsSelected = true;

        private void BuildHelp()
        {
            HelpPanel.Children.Clear();

            AddHelpTitle(L("Mitori の使い方"));
            AddHelpText(F($"C++ のコード（特に DirectX 12 のゲーム）を図や一覧にし、デバッガで止めたときの値を見やすくし、提出の前に気になる所を探します。コードを書き換えることはありません。"));

            AddHelpHeading(L("使い方は 3 通り"));
            AddHelpFlow(L("コードを読む"),
                (KnownMonikers.Cursor, L("名前・関数の中に\nカーソルを置く")),
                (KnownMonikers.ClassDetails, L("上のボタンを押す\n（右クリックでも）")),
                (KnownMonikers.Diagram, L("タブに\n図・一覧が出る")));
            AddHelpFlow(L("デバッグ中"),
                (KnownMonikers.Bug, L("ブレークポイントで\n止める")),
                (KnownMonikers.History, L("開いているタブが\n止まった所の値を読む")));
            AddHelpFlow(L("全体チェック"),
                (KnownMonikers.Checklist, L("「全体チェック」「DirectX」\nのタブを開く")),
                (KnownMonikers.Search, L("タブの中の\nボタンを押す")));

            AddHelpHeading(L("はじめに"));
            AddHelpStep(1, L("ソリューションを開くと、裏で「索引」（プロジェクト全体の下調べ）を作り始めます。"));
            AddHelpStep(2, L("上の「索引: 作成中 n / m」が「索引: プロジェクト全体 m ファイル」になれば準備完了。作成中でも、できた分は使えます。"));
            AddHelpStep(3, L("上の段でまとまり（コードを読む・デバッグ中…）を選び、下の段でタブを選びます。"));

            AddHelpHeading(L("画面の見方"));
            AddHelpMark(NewHelpBadge(3, 0), L("直すべき所の数（タブとまとまりの横に出る）"));
            AddHelpMark(NewHelpBadge(0, 2), L("注意（たぶん問題）の数"));
            AddHelpMark(HelpGlyph("⇱"), L("一覧の行・図の箱はダブルクリックで、そのコードへ移動"));
            AddHelpMark(HelpGlyph("?"), L("ボタン・列・図にマウスを乗せると説明。押せないボタンには、押せるようになる条件"));
            AddHelpMark(new CrispImage { Moniker = KnownMonikers.Output, Width = 16, Height = 16 }, L("長い結果や細かい理由は、出力ウィンドウ（表示 > 出力）の「Mitori」"));

            AddHelpHeading(L("やりたいこと別"));
            AddHelpText(L("タブの名前を押すと、そのタブへ移ります。"));

            AddHelpGroup(TrackingTab, new[]
            {
                new HelpEntry(L("変数・関数がどこで使われ、どこで書き換えられているか"), TrackingTab, L("名前にカーソルを置いて「カーソル位置を追跡」")),
                new HelpEntry(L("クラスどうしの関係（継承・持っている・使っている）"), ClassDiagramTab, L("クラス名にカーソルを置いて「クラス図」")),
                new HelpEntry(L("関数を誰が呼んで、何を呼んでいるか"), CallGraphTab, L("関数名にカーソルを置いて「呼び出しグラフ」")),
                new HelpEntry(L("自分が変えた関数と、その影響（コミット前・レビュー）"), CallGraphTab, L("タブの「変更の図」")),
                new HelpEntry(L("プログラム全体の構造（main から下へ 1 枚で）"), CallGraphTab, L("タブの「全体の構造図」")),
                new HelpEntry(L("どのオブジェクトが、どの順に何を呼ぶか"), SequenceTab, L("関数の中にカーソルを置いて「シーケンス図」")),
                new HelpEntry(L("関数の処理の流れ・複雑さ"), FlowchartTab, L("関数の中にカーソルを置いて「フローチャート」")),
                new HelpEntry(L("関数の流れを N-S チャート（箱の入れ子）で"), FlowchartTab, L("フローチャートを出して「図:」を「N-S チャート」に")),
                new HelpEntry(L("状態（enum）の切り替わり"), StateMachineTab, L("「状態遷移図」")),
                new HelpEntry(L("#include のつながり"), IncludeGraphTab, L("「#include」")),
                new HelpEntry(L("フォルダどうしの依存（エンジンとゲームの分け方）"), IncludeGraphTab, L("タブの「フォルダの依存」")),
                new HelpEntry(L("仮想関数の上書き・メモリの並び（隙間）"), InspectTab, L("クラス名にカーソルを置いて「仮想関数・配置」")),
                new HelpEntry(L("今のファイルの宣言の一覧"), DeclarationsTab, L("「ファイルを解析」")),
            });

            AddHelpGroup(HistoryTab, new[]
            {
                new HelpEntry(L("値がいつ・どこで変わったかを時系列で"), HistoryTab, L("式を「追加」、または追跡タブの「変更箇所で値を記録」")),
                new HelpEntry(L("いくつもの値・状態の変化を同じ時間軸で（タイミング図）"), HistoryTab, L("「グラフ」を開いて「タイミング図」に")),
                new HelpEntry(L("「hp_ >= 0」のような条件が破れたら知りたい"), ConditionTab, L("条件を書いて「追加」")),
                new HelpEntry(L("前に止まったときから何が変わったか"), SnapshotTab, L("「止まるたびに this のメンバを比べる」をオン")),
                new HelpEntry(L("行列・ベクトルが何をしているか（移動・回転・拡大）"), MathTab, L("「止まるたびに読む」をオンにして止める")),
                new HelpEntry(L("NaN がどこから来たか"), MathTab, L("止めて、NaN の行を選んで「NaN の出どころ」")),
                new HelpEntry(L("今メモリにあるオブジェクトのつながり"), ObjectGraphTab, L("止めて「今の値で描く」")),
                new HelpEntry(L("delete し忘れたメモリの一覧（終わったときの Detected memory leaks!）"), LeakTab, L("デバッグを終えるだけ（一覧が並ぶ）")),
                new HelpEntry(L("そのメモリを確保した瞬間で止めて、new した所を知りたい"), LeakTab, L("1 件選んで「この番号で止めてデバッグを始める」")),
                new HelpEntry(L("フローチャートのどこで止まっているか"), FlowchartTab, L("フローチャートを出しておいて止める")),
                new HelpEntry(L("ウォッチに打たずに値を見る"), TrackingTab, L("止まっているときに追跡・クラス図の詳細欄を見る")),
            });

            AddHelpGroup(GpuTab, new[]
            {
                new HelpEntry(L("シェーダーの cbuffer と C++ の構造体がずれていないか"), GpuTab, L("「シェーダーと比べる」")),
                new HelpEntry(L("GPU が実際にどの値を読むか"), GpuTab, L("止めて、バッファを選んで「止まっている所の値を読む」")),
                new HelpEntry(L("PSO の作成が失敗する・何も描かれない"), PipelineTab, L("「パイプラインを調べる」")),
                new HelpEntry(L("エラーは出ないのに絵がおかしい（全部同じ位置・ちらつく・何も映らない・向きが変）"), SmellTab, L("「調べる」→「描画」のチェック")),
                new HelpEntry(L("頂点・インデックスの中身（NaN・全部 0・法線の長さ・範囲の外の番号）"), BufferTab, L("止めて、式を入れて「読む」")),
                new HelpEntry(L("メッシュの形を線で見る（どの三角形がおかしいか）"), BufferTab, L("「読む」の後、右の絵（ドラッグで回す）")),
                new HelpEntry(L("デバッグレイヤーのエラーの意味と、どの行か"), D3dTab, L("デバッグ実行するだけ（エラーが出ると並ぶ）")),
                new HelpEntry(L("COM の Release 漏れ・参照カウント"), ComTab, L("「持ち方を調べる」・止めて「今の参照カウント」")),
            });

            AddHelpGroup(SmellTab, new[]
            {
                new HelpEntry(L("delete し忘れ・読めないファイル・変なファイル名・ゴミ"), SmellTab, L("デバッグしていないときに「調べる」")),
                new HelpEntry(L("別の PC で clone してそのまま動くか"), SmellTab, L("「調べる」→「提出」のチェック")),
                new HelpEntry(L("使っていない素材・重すぎる素材"), SmellTab, L("「調べる」→「ゴミ」のチェック")),
                new HelpEntry(L("Release でだけ落ちる原因（assert の中の処理・#ifdef _DEBUG）"), SmellTab, L("「調べる」→「コード」のチェック")),
                new HelpEntry(L("memcpy の大きさの間違い・Map した先からのはみ出し"), SmellTab, L("「調べる」→「メモリ」のチェック")),
                new HelpEntry(L("通信でゲームが止まる・証明書を切っている・API キーを書いている"), SmellTab, L("「調べる」→「通信」のチェック")),
                new HelpEntry(L("提出用の zip（ビルドの出力・ゴミ抜き）"), SmellTab, L("「提出用 zip…」")),
                new HelpEntry(L("だんだん重くなる・メモリが増え続ける"), FrameTab, L("「毎フレームの重い処理を探す」")),
                new HelpEntry(L("キー操作・当たり判定・ImGui・調整値・シーンの切り替えの一覧"), ListTab, L("「一覧を作る」")),
            });

            AddHelpHeading(L("知っておくと迷わないこと"));
            AddHelpBullet(L("ゲームを重くしません。動くのはボタンを押したときと、デバッガで止まったときだけ。止まったときも、開いているタブの分だけ読みます。"));
            AddHelpBullet(L("解析は別のプロセス（Mitori.Analyzer）で行うので、VS は固まりません。大きいファイルは数秒かかります。"));
            AddHelpBullet(L("索引はディスクに保存され、次からは変わったファイルだけ作り直します。Debug / Release を切り替えたら「索引を集め直す」。"));
            AddHelpBullet(L("結果は「コードに書いてある形」からの推測です。関数ポインタ・マクロの中などは分からないことがあります。"));
            AddHelpBullet(F($"「読み取り: 解析エラー n 件」は、Mitori がコードを正しく読めているかの目安です（コードの間違いではありません）。0 でないと結果が欠けることがあり、中身は「ファイルを解析」で出力ウィンドウに出ます。"));

            AddHelpHeading(L("困ったとき"));
            AddHelpTrouble(L("何も出ない・ほかのファイルの結果が出ない"), L("上の索引ができているか見る。「失敗 n」があれば出力ウィンドウの「Mitori」に理由。"));
            AddHelpTrouble(L("ボタンが押せない"), L("マウスを乗せると、押せるようになる条件が出る（止めてから・行を選んでから、など）。"));
            AddHelpTrouble(L("結果が古い・ファイルが足りない"), L("「索引を集め直す」。保存していない変更は、索引には保存するまで入らない。"));
            AddHelpTrouble(L("デバッグ中に索引が進まない"), L("ゲームを重くしないよう止めている。デバッグを終えると続きから作る。"));
            AddHelpTrouble(L("「気になる所」が間違って出る"), L("右クリック →「この件は出さない」で隠せる。"));
            AddHelpTrouble(L("動きがおかしい"), L("「解析サーバー情報」で解析のプロセスが動いているか確かめる。"));
            AddHelpTrouble(L("「バッファ」で読めない"), L("void* なら (VertexData*)ptr のように型を付ける。DEFAULT ヒープ（GPU だけのメモリ）は読めないので、Map した先か CPU 側の vector を読む。"));
            AddHelpTrouble(L("メモリリークの一覧が出ない"), L("main の最初に _CrtSetDbgFlag(_CRTDBG_ALLOC_MEM_DF | _CRTDBG_LEAK_CHECK_DF); を書いて Debug で動かす。"));
            AddHelpTrouble(L("ここに無い問題・おかしな結果"), L("下の「不具合を報告する」から送ってください。"));

            AddHelpFeedback();
        }

        private void AddHelpTitle(string text) =>
            HelpPanel.Children.Add(new TextBlock { Text = text, FontSize = 18, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 6), TextWrapping = TextWrapping.Wrap });

        private void AddHelpHeading(string text)
        {
            var heading = new TextBlock { Text = text, FontSize = 14, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 18, 0, 6), TextWrapping = TextWrapping.Wrap };
            HelpPanel.Children.Add(heading);
        }

        private void AddHelpText(string text) =>
            HelpPanel.Children.Add(new TextBlock { Text = text, Margin = new Thickness(0, 2, 0, 2), TextWrapping = TextWrapping.Wrap, LineHeight = 20 });

        private void AddHelpBullet(string text) => AddHelpRow(Bullet, text);

        private void AddHelpStep(int number, string text) => AddHelpRow(number + ".", text);

        /// <summary>行頭の印（・や 1.）と、折り返したときにそろう本文の 2 列。</summary>
        private void AddHelpRow(string mark, string text)
        {
            var grid = new Grid { Margin = new Thickness(4, 3, 0, 3) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.Children.Add(new TextBlock { Text = mark });
            var body = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, LineHeight = 20 };
            Grid.SetColumn(body, 1);
            grid.Children.Add(body);
            HelpPanel.Children.Add(grid);
        }

        /// <summary>手順の絵: 「名前」の横に、アイコン付きの箱を矢印でつないで並べる。</summary>
        private void AddHelpFlow(string title, params (ImageMoniker Icon, string Text)[] steps)
        {
            var row = new WrapPanel { Margin = new Thickness(4, 2, 0, 6) };
            row.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, Width = 96, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, 4) });
            for (var i = 0; i < steps.Length; i++)
            {
                if (i > 0)
                {
                    row.Children.Add(new TextBlock { Text = "→", FontSize = 18, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 6, 4) });
                }

                var card = new Border
                {
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(8, 5, 10, 5),
                    Margin = new Thickness(0, 0, 0, 4),
                    MinWidth = 150,
                };
                card.SetResourceReference(Border.BorderBrushProperty, VsBrushes.ToolWindowTabMouseOverBackgroundBeginKey);
                card.SetResourceReference(Border.BackgroundProperty, VsBrushes.ToolWindowTabSelectedTabKey);
                var content = new StackPanel { Orientation = Orientation.Horizontal };
                content.Children.Add(new TextBlock { Text = ((char)('①' + i)).ToString(), FontSize = 15, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
                content.Children.Add(new CrispImage { Moniker = steps[i].Icon, Width = 24, Height = 24, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
                content.Children.Add(new TextBlock { Text = steps[i].Text, VerticalAlignment = VerticalAlignment.Center });
                card.Child = content;
                row.Children.Add(card);
            }

            HelpPanel.Children.Add(row);
        }

        /// <summary>見本（印・アイコン）と説明の 1 行。</summary>
        private void AddHelpMark(FrameworkElement sample, string text)
        {
            var row = new DockPanel { Margin = new Thickness(4, 3, 0, 3) };
            var holder = new Border { Width = 40, Child = sample };
            sample.HorizontalAlignment = HorizontalAlignment.Left;
            sample.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(holder, Dock.Left);
            row.Children.Add(holder);
            row.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
            HelpPanel.Children.Add(row);
        }

        private static Border NewHelpBadge(int problems, int warnings)
        {
            var badge = NewBadge();
            SetBadge(badge, problems, warnings, problems > 0 ? L("直すべき所（×）の数") : L("注意（!）の数"));
            badge.Margin = new Thickness(0);
            return badge;
        }

        private static TextBlock HelpGlyph(string text) => new TextBlock { Text = text, FontSize = 15, FontWeight = FontWeights.Bold, Opacity = 0.8 };

        /// <summary>困ったとき: 太字の「症状」と、その下の「どうするか」。</summary>
        private void AddHelpTrouble(string symptom, string action)
        {
            var panel = new StackPanel { Margin = new Thickness(4, 3, 0, 5) };
            panel.Children.Add(new TextBlock { Text = symptom, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(new TextBlock { Text = "→ " + action, TextWrapping = TextWrapping.Wrap, Opacity = 0.85, Margin = new Thickness(12, 1, 0, 0) });
            HelpPanel.Children.Add(panel);
        }

        /// <summary>
        /// やりたいこと・タブ（アイコンとリンク）・押すもの、の 3 列の表を 1 まとまり分。
        /// 見出しは、そのタブが入っている上のまとまりの名前とアイコン。
        /// </summary>
        private void AddHelpGroup(TabItem representative, HelpEntry[] entries)
        {
            var group = navGroups.First(g => g.Tabs.Any(t => ReferenceEquals(t.Tab, representative)));
            var title = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 4) };
            title.Children.Add(new CrispImage { Moniker = group.Icon, Width = 16, Height = 16, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
            title.Children.Add(new TextBlock { Text = group.Name, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center });
            title.Children.Add(new TextBlock { Text = Gap + group.Hint, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center });
            HelpPanel.Children.Add(title);

            var grid = new Grid { Margin = new Thickness(4, 0, 0, 0) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star), MinWidth = 160 });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star), MinWidth = 140 });

            for (var i = 0; i < entries.Length; i++)
            {
                var entry = entries[i];
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                // 1 行おきに薄い背景を付けて、横に目で追いやすくする。
                if (i % 2 == 1)
                {
                    var stripe = new Border { Opacity = 0.5 };
                    stripe.SetResourceReference(Border.BackgroundProperty, VsBrushes.ToolWindowTabMouseOverBackgroundBeginKey);
                    Grid.SetRow(stripe, i);
                    Grid.SetColumnSpan(stripe, 3);
                    grid.Children.Add(stripe);
                }

                var want = new TextBlock { Text = entry.Want, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 4, 8, 4) };
                Grid.SetRow(want, i);
                grid.Children.Add(want);

                var nav = navGroups.SelectMany(g => g.Tabs).First(t => ReferenceEquals(t.Tab, entry.Tab));
                var tabName = nav.Label.Text;
                var link = new Hyperlink(new Run(tabName)) { ToolTip = F($"「{tabName}」タブを開く") };
                // VS のテーマのリンクの色（ダークテーマでも読める青）。
                link.SetResourceReference(TextElement.ForegroundProperty, EnvironmentColors.ControlLinkTextBrushKey);
                var tab = entry.Tab;
                link.Click += (_, _) => tab.IsSelected = true;
                var linkCell = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 8, 4) };
                linkCell.Children.Add(new CrispImage { Moniker = nav.Icon, Width = 16, Height = 16, Margin = new Thickness(0, 0, 4, 0), VerticalAlignment = VerticalAlignment.Top });
                linkCell.Children.Add(new TextBlock(link));
                Grid.SetRow(linkCell, i);
                Grid.SetColumn(linkCell, 1);
                grid.Children.Add(linkCell);

                var how = new TextBlock { Text = entry.How, TextWrapping = TextWrapping.Wrap, Opacity = 0.85, Margin = new Thickness(0, 4, 4, 4) };
                Grid.SetRow(how, i);
                Grid.SetColumn(how, 2);
                grid.Children.Add(how);
            }

            HelpPanel.Children.Add(grid);
        }
    }
}
