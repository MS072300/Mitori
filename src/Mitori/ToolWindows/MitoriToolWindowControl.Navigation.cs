using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using static Mitori.Localization.Text;

namespace Mitori.ToolWindows
{
    /// <summary>
    /// タブの切り替えと、上のボタンの見た目。
    /// </summary>
    /// <remarks>
    /// 24 個のタブを 1 列に並べると、狭いウィンドウで何段にも折り返し、選んだ段が下へ動く（WPF の TabControl の仕様）。
    /// そこで 5 つのまとまり（コードを読む・デバッグ中・DirectX・全体チェック・使い方）を選び、その中のタブだけを並べる。
    /// タブの中身と、コードからの「XxxTab.IsSelected = true」はそのまま使い、見出しだけをここで作り直す。
    /// 見出しの「×n」「!n」（コードが Header に書く）は、色付きの数字の印にして、まとまりの方にも合計を出す。
    /// </remarks>
    public partial class MitoriToolWindowControl
    {
        /// <summary>まとまりの中の 1 タブ。</summary>
        private sealed class NavTab
        {
            public NavTab(TabItem tab, ImageMoniker icon, string tip)
            {
                Tab = tab;
                Icon = icon;
                Tip = tip;
            }

            public TabItem Tab { get; }

            public ImageMoniker Icon { get; }

            public string Tip { get; }

            public NavGroup Group { get; set; } = null!;

            public RadioButton Button { get; set; } = null!;

            public TextBlock Label { get; set; } = null!;

            public Border Badge { get; set; } = null!;

            /// <summary>× の数（直すべき所）。</summary>
            public int Problems { get; set; }

            /// <summary>! の数（注意）。</summary>
            public int Warnings { get; set; }
        }

        /// <summary>タブのまとまり。</summary>
        private sealed class NavGroup
        {
            public NavGroup(string name, string hint, ImageMoniker icon, params NavTab[] tabs)
            {
                Name = name;
                Hint = hint;
                Icon = icon;
                Tabs = tabs;
                foreach (var tab in tabs)
                {
                    tab.Group = this;
                }
            }

            public string Name { get; }

            public string Hint { get; }

            public ImageMoniker Icon { get; }

            public NavTab[] Tabs { get; }

            public RadioButton Button { get; set; } = null!;

            public Border Badge { get; set; } = null!;

            /// <summary>このまとまりで最後に開いていたタブ（まとまりを選び直したときに戻る先）。</summary>
            public NavTab? Last { get; set; }
        }

        private static readonly Regex HeaderCount = new Regex(@"^(.*?)\s*([×!])(\d+)$");
        private static readonly Brush ProblemBadgeBrush = FrozenBrush(Color.FromRgb(0xD1, 0x34, 0x38));
        private static readonly Brush WarningBadgeBrush = FrozenBrush(Color.FromRgb(0xC8, 0x7A, 0x1E));

        private readonly List<NavGroup> navGroups = new List<NavGroup>();
        private readonly WrapPanel navTabBar = new WrapPanel();
        private readonly Border navTabRow = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(0, 0, 0, 1) };
        private NavGroup? currentGroup;

        private void InitializeNavigation()
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            // アイコンを VS のテーマ（ダーク・ライト）に合わせる。
            ApplyImageTheme();
            VSColorTheme.ThemeChanged += _ => ApplyImageTheme();

            DecorateToolbar();

            navGroups.Add(new NavGroup(L("コードを読む"), L("カーソル位置から図・一覧を作る"), KnownMonikers.Code,
                new NavTab(TrackingTab, KnownMonikers.FindSymbol, L("変数・関数がどこで使われ、どこで書き換えられているか")),
                new NavTab(ClassDiagramTab, KnownMonikers.ClassDetails, L("クラスどうしの関係（継承・持っている・使っている）")),
                new NavTab(CallGraphTab, KnownMonikers.CallHierarchy, L("誰が呼んで、何を呼ぶか・変更の図・全体の構造図")),
                new NavTab(SequenceTab, KnownMonikers.SequenceDiagram, L("どのオブジェクトが、どの順に何を呼ぶか")),
                new NavTab(FlowchartTab, KnownMonikers.ControlFlow, L("関数の処理の流れ（フローチャート・N-S チャート）と複雑さ")),
                new NavTab(StateMachineTab, KnownMonikers.StateMachine, L("状態（enum）の切り替わり")),
                new NavTab(IncludeGraphTab, KnownMonikers.DependancyGraph, L("#include のつながり・フォルダの依存")),
                new NavTab(InspectTab, KnownMonikers.MemoryWindow, L("仮想関数の上書きと、メモリの並び（隙間）")),
                new NavTab(DeclarationsTab, KnownMonikers.Reference, L("今のファイルの宣言の一覧"))));
            navGroups.Add(new NavGroup(L("デバッグ中"), L("デバッガで止めると、止まった所の値を読む"), KnownMonikers.Bug,
                new NavTab(HistoryTab, KnownMonikers.History, L("値がいつ・どこで変わったか（表・グラフ・タイミング図）")),
                new NavTab(ConditionTab, KnownMonikers.ConditionalRule, L("「hp_ >= 0」のような条件が破れたら知らせる")),
                new NavTab(SnapshotTab, KnownMonikers.CompareFiles, L("前に止まったときから何が変わったか")),
                new NavTab(MathTab, KnownMonikers.Matrix, L("行列・ベクトルが何をしているか・NaN の出どころ")),
                new NavTab(ObjectGraphTab, KnownMonikers.ObjectLifetimeView, L("今メモリにあるオブジェクトのつながり")),
                new NavTab(LeakTab, KnownMonikers.Memory, L("delete し忘れたメモリの一覧と、確保した瞬間で止める"))));
            navGroups.Add(new NavGroup("DirectX", L("シェーダー・パイプライン・デバッグレイヤー・COM"), KnownMonikers.DirectXThreeD,
                new NavTab(GpuTab, KnownMonikers.Shader, L("シェーダーの cbuffer と C++ の構造体のずれ・GPU が読む値")),
                new NavTab(PipelineTab, KnownMonikers.Pipeline, L("PSO・ルートシグネチャとシェーダーの突き合わせ")),
                new NavTab(BufferTab, KnownMonikers.MemoryArray, L("頂点・インデックスなどバッファの中身を表と絵で（止めて読む）")),
                new NavTab(D3dTab, KnownMonikers.StatusWarning, L("デバッグレイヤーのメッセージの意味と、どの行か")),
                new NavTab(ComTab, KnownMonikers.Interface, L("COM の持ち方・Release 漏れ・参照カウント"))));
            navGroups.Add(new NavGroup(L("全体チェック"), L("プロジェクト全体を調べる（カーソル位置は関係ない）"), KnownMonikers.Checklist,
                new NavTab(SmellTab, KnownMonikers.CodeInformationWarning, L("気になる所（エラーは出ないのに絵がおかしい・memcpy・通信・delete し忘れ・ゴミ・clone して動くか）")),
                new NavTab(FrameTab, KnownMonikers.Performance, L("毎フレーム通る重い処理（だんだん重くなる原因）")),
                new NavTab(ListTab, KnownMonikers.BulletList, L("キー操作・当たり判定・ImGui・調整値・シーンの一覧"))));
            navGroups.Add(new NavGroup(L("使い方"), L("何ができるか・どこを押すか・困ったとき"), KnownMonikers.QuestionMark,
                new NavTab(HelpTab, KnownMonikers.QuestionMark, L("何ができるか・どこを押すか・困ったとき"))));

            var groupBar = new WrapPanel();
            foreach (var group in navGroups)
            {
                var badge = NewBadge();
                group.Badge = badge;
                group.Button = new RadioButton
                {
                    Style = (Style)FindResource("NavGroupButtonStyle"),
                    Content = IconAndText(group.Icon, new TextBlock { Text = group.Name, VerticalAlignment = VerticalAlignment.Center }, badge),
                    ToolTip = group.Hint,
                };
                var target = group;
                group.Button.Click += (_, _) => (target.Last ?? target.Tabs[0]).Tab.IsSelected = true;
                groupBar.Children.Add(group.Button);

                foreach (var tab in group.Tabs)
                {
                    tab.Label = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
                    tab.Badge = NewBadge();
                    tab.Button = new RadioButton
                    {
                        Style = (Style)FindResource("NavTabButtonStyle"),
                        Content = IconAndText(tab.Icon, tab.Label, tab.Badge),
                        ToolTip = tab.Tip,
                    };
                    var item = tab;
                    tab.Button.Click += (_, _) => item.Tab.IsSelected = true;

                    // コードが Header に「COM ×2」のように数を書いたら、印を付け直す。
                    DependencyPropertyDescriptor.FromProperty(HeaderedContentControl.HeaderProperty, typeof(TabItem))
                        .AddValueChanged(tab.Tab, (_, _) => UpdateNavTab(item));
                    UpdateNavTab(item);
                }
            }

            navTabRow.SetResourceReference(Border.BorderBrushProperty, VsBrushes.ToolWindowTabMouseOverBackgroundBeginKey);
            navTabRow.Child = navTabBar;
            NavPanel.Children.Add(groupBar);
            NavPanel.Children.Add(navTabRow);

            SyncNavigation(MainTabs.SelectedItem as TabItem ?? HelpTab);

            // 長い説明を折り返し、読み終わる前に消えないようにする。
            WrapToolTips(this);

            // ウィンドウが見えるようになったら、止まっている間に読めていなかった値を読む（MitoriToolWindowControl.Debugging.cs）。
            IsVisibleChanged += (_, _) => ReadVisibleValues();
        }

        private void MainTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // 中のコンボボックス・一覧の SelectionChanged も上がってくるので、TabControl 自身のものだけ。
            // InitializeComponent の途中（最初のタブが選ばれたとき）は、まだ何も作っていない。
            if (!ReferenceEquals(e.OriginalSource, MainTabs) || navGroups.Count == 0)
            {
                return;
            }

            ThreadHelper.ThrowIfNotOnUIThread();
            if (MainTabs.SelectedItem is TabItem tab)
            {
                SyncNavigation(tab);
            }

            ReadVisibleValues();
        }

        /// <summary>選ばれたタブに合わせて、まとまりとタブの見出しを選び直す。</summary>
        private void SyncNavigation(TabItem selected)
        {
            var nav = navGroups.SelectMany(g => g.Tabs).FirstOrDefault(t => ReferenceEquals(t.Tab, selected));
            if (nav is null)
            {
                return;
            }

            var group = nav.Group;
            group.Last = nav;
            if (currentGroup != group)
            {
                currentGroup = group;
                navTabBar.Children.Clear();
                foreach (var tab in group.Tabs)
                {
                    navTabBar.Children.Add(tab.Button);
                }

                navTabBar.Children.Add(new TextBlock
                {
                    Text = group.Hint,
                    Opacity = 0.6,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(10, 0, 0, 0),
                    TextWrapping = TextWrapping.Wrap,
                });

                // 1 タブだけのまとまり（使い方）は、タブの列を出さない。
                navTabRow.Visibility = group.Tabs.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
            }

            foreach (var g in navGroups)
            {
                g.Button.IsChecked = g == group;
            }

            foreach (var tab in group.Tabs)
            {
                tab.Button.IsChecked = tab == nav;
            }
        }

        /// <summary>タブの見出し（「COM ×2」など）から、名前と印を作り、まとまりの合計も付け直す。</summary>
        private static void UpdateNavTab(NavTab tab)
        {
            var header = tab.Tab.Header as string ?? "";
            var match = HeaderCount.Match(header);
            tab.Problems = 0;
            tab.Warnings = 0;
            if (match.Success)
            {
                header = match.Groups[1].Value;
                var count = int.Parse(match.Groups[3].Value);
                if (match.Groups[2].Value == "×")
                {
                    tab.Problems = count;
                }
                else
                {
                    tab.Warnings = count;
                }
            }

            tab.Label.Text = header;
            SetBadge(tab.Badge, tab.Problems, tab.Warnings, tab.Problems > 0 ? L("直すべき所（×）の数") : L("注意（!）の数"));

            var group = tab.Group;
            SetBadge(group.Badge, group.Tabs.Sum(t => t.Problems), group.Tabs.Sum(t => t.Warnings), L("このまとまりのタブの、× と ! の数の合計"));
        }

        private static void SetBadge(Border badge, int problems, int warnings, string tip)
        {
            var count = problems + warnings;
            badge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
            badge.Background = problems > 0 ? ProblemBadgeBrush : WarningBadgeBrush;
            ((TextBlock)badge.Child).Text = (problems > 0 ? "×" : "!") + count;
            badge.ToolTip = tip;
        }

        private static Border NewBadge() => new Border
        {
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(5, 0, 5, 1),
            Margin = new Thickness(5, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Child = new TextBlock { FontSize = 10, FontWeight = FontWeights.Bold, Foreground = Brushes.White },
        };

        private static StackPanel IconAndText(ImageMoniker icon, UIElement text, UIElement? badge = null)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            panel.Children.Add(Icon(icon));
            panel.Children.Add(text);
            if (badge is not null)
            {
                panel.Children.Add(badge);
            }

            return panel;
        }

        private static CrispImage Icon(ImageMoniker moniker) => new CrispImage
        {
            Moniker = moniker,
            Width = 16,
            Height = 16,
            Margin = new Thickness(0, 0, 5, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };

        /// <summary>上のボタンにアイコンを付け、折り返したときの余白をそろえる。</summary>
        private void DecorateToolbar()
        {
            var icons = new Dictionary<Button, ImageMoniker>
            {
                [TrackButton] = KnownMonikers.FindSymbol,
                [ClassDiagramButton] = KnownMonikers.ClassDetails,
                [CallGraphButton] = KnownMonikers.CallHierarchy,
                [SequenceButton] = KnownMonikers.SequenceDiagram,
                [FlowchartButton] = KnownMonikers.ControlFlow,
                [StateMachineButton] = KnownMonikers.StateMachine,
                [IncludeGraphButton] = KnownMonikers.DependancyGraph,
                [InspectButton] = KnownMonikers.MemoryWindow,
                [AnalyzeButton] = KnownMonikers.Reference,
                [InfoButton] = KnownMonikers.StatusInformation,
                [HelpButton] = KnownMonikers.QuestionMark,
                [RebuildIndexButton] = KnownMonikers.Refresh,
            };

            foreach (var pair in icons)
            {
                var text = (pair.Key.Content as string ?? "").Replace("？ ", "");
                pair.Key.Content = IconAndText(pair.Value, new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
            }

            foreach (var button in Toolbar.Children.OfType<Button>())
            {
                button.Margin = new Thickness(0, 0, 6, 4);
            }

            // カーソル位置を使うボタンと、それ以外の間を空ける。
            AnalyzeButton.Margin = new Thickness(10, 0, 6, 4);
            Toolbar.Children.Insert(0, new TextBlock
            {
                Text = L("カーソル位置から:"),
                Opacity = 0.65,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 4),
            });
        }

        private void ApplyImageTheme()
        {
            var color = VSColorTheme.GetThemedColor(EnvironmentColors.ToolWindowBackgroundColorKey);
            ImageThemingUtilities.SetImageBackgroundColor(this, Color.FromArgb(color.A, color.R, color.G, color.B));
        }

        /// <summary>
        /// 文字だけのヒントを、幅 440 で折り返す TextBlock にし、表示を 30 秒にする
        /// （既定では 1 行のまま横に伸び、5 秒で消える）。中身は変えない。
        /// </summary>
        private static void WrapToolTips(DependencyObject root)
        {
            if (root is FrameworkElement element && element.ToolTip is string text && text.Length > 0)
            {
                element.ToolTip = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 440 };
                ToolTipService.SetShowDuration(element, 30000);
            }

            foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            {
                WrapToolTips(child);
            }
        }

        private static Brush FrozenBrush(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }
    }
}
