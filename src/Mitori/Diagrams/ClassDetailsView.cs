using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Mitori.Protocol;
using Mitori.Protocol.Classes;
using Microsoft.VisualStudio.Shell;
using static Mitori.Localization.Text;

namespace Mitori.Diagrams
{
    /// <summary>
    /// クラス図の横に出す、選んだクラスの詳細。図には出しきれないもの（メンバ全部、どのクラスが持っているか、
    /// どこで作り・使っているか）を文字で並べる。場所はクリックでコードへ、クラス名はクリックでそのクラスを中心に描き直す。
    /// </summary>
    internal sealed class ClassDetailsView : UserControl
    {
        private readonly StackPanel panel = new StackPanel { Margin = new Thickness(8, 4, 8, 8) };

        public ClassDetailsView()
        {
            Content = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = panel,
            };
            SetResourceReference(BackgroundProperty, VsBrushes.ToolWindowBackgroundKey);
            SetResourceReference(ForegroundProperty, VsBrushes.WindowTextKey);
            ShowMessage(L("クラスをクリックすると、ここに詳細を出します。"));
        }

        /// <summary>場所がクリックされた。</summary>
        public event Action<SourceLocation>? NavigateRequested;

        /// <summary>クラス名がクリックされた（そのクラスを中心にクラス図を描き直す）。</summary>
        public event Action<string>? CenterRequested;

        // メンバ変数の行（止まっているとき、今の値を後ろに足す）。
        private readonly List<FieldLine> fieldLines = new List<FieldLine>();
        private TextBlock? fieldHeading;
        private string fieldHeadingText = "";

        private sealed class FieldLine
        {
            public FieldLine(string name, bool isStatic, TextBlock block)
            {
                Name = name;
                IsStatic = isStatic;
                Block = block;
            }

            public string Name { get; }
            public bool IsStatic { get; }
            public TextBlock Block { get; }
            public Run? Value { get; set; }
        }

        /// <summary>いま詳細を出しているクラスの名前（名前空間付き）。出していなければ null。</summary>
        public string? ShownClass { get; private set; }

        /// <summary>今の値を読むためのメンバ変数（名前と、static か）。</summary>
        public IReadOnlyList<(string Name, bool IsStatic)> FieldNames => fieldLines.Select(f => (f.Name, f.IsStatic)).ToList();

        /// <summary>
        /// メンバ変数の後ろに今の値を出す。values が null なら消す。
        /// where は止まっている関数（見出しに出す）。
        /// </summary>
        public void SetFieldValues(IReadOnlyDictionary<string, string>? values, string? where)
        {
            foreach (var line in fieldLines)
            {
                if (line.Value is not null)
                {
                    line.Block.Inlines.Remove(line.Value);
                    line.Value = null;
                }

                if (values is not null && values.TryGetValue(line.Name, out var value))
                {
                    line.Value = new Run("  = " + value) { FontWeight = FontWeights.Bold, Foreground = DiagramStyle.Inheritance };
                    line.Block.Inlines.Add(line.Value);
                }
            }

            if (fieldHeading is not null)
            {
                fieldHeading.Text = values is null ? fieldHeadingText : F($"{fieldHeadingText}　（今の値: {where} で停止中）");
            }
        }

        public void ShowMessage(string message)
        {
            panel.Children.Clear();
            fieldLines.Clear();
            fieldHeading = null;
            ShownClass = null;
            panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Opacity = 0.7, Margin = new Thickness(0, 4, 0, 0) });
        }

        public void Show(ClassDetailsResult d, bool isCenter)
        {
            panel.Children.Clear();
            fieldLines.Clear();
            fieldHeading = null;
            ShownClass = null;
            if (!d.Succeeded)
            {
                ShowMessage(d.Message ?? L("詳細を取得できませんでした。"));
                return;
            }

            // ---- 見出し ----
            panel.Children.Add(new TextBlock
            {
                Text = d.QualifiedName,
                FontSize = 15,
                FontWeight = FontWeights.Bold,
                TextWrapping = TextWrapping.Wrap,
            });

            var kind = d.Kind switch
            {
                "struct" => L("構造体"),
                "template" => L("クラステンプレート"),
                _ => L("クラス"),
            };
            var facts = new List<string> { d.IsAbstract ? F($"抽象{kind}（純粋仮想関数があるので、直接は作れない）") : kind };
            if (!string.IsNullOrEmpty(d.Namespace))
            {
                facts.Add(F($"名前空間 {d.Namespace}"));
            }

            AddText(string.Join(Gap, facts), opacity: 0.8);
            AddText(d.Size is { } size
                ? F($"sizeof {size} バイト・alignof {d.Alignment}（x64・MSVC の規則）")
                : L("大きさ: 決まらない（テンプレートなど）"), opacity: 0.8);

            var actions = AddLine();
            if (d.Location is { } location)
            {
                actions.Inlines.Add(Link(L("定義へ移動"), () => NavigateRequested?.Invoke(location)));
                actions.Inlines.Add(new Run(Paren(Place(location))));
            }

            if (!isCenter)
            {
                actions.Inlines.Add(new Run(Gap));
                actions.Inlines.Add(Link(L("このクラスを中心に描き直す"), () => CenterRequested?.Invoke(d.Key)));
            }

            // ---- ほかのクラスとのつながり ----
            AddLinks(L("基底クラス"), d.Bases, L("なし"));
            AddLinks(L("派生クラス（直接）"), d.Derived, L("なし"));
            AddLinks(L("このクラスを持っているクラス"), d.HeldBy, L("なし（メンバ変数として持っているクラスはない）"));

            // ---- 作っている所・使っている所 ----
            AddHeading(F($"作っている所（new・make_unique・make_shared）{Count(d.Creations.Count)}"));
            if (d.Creations.Count == 0)
            {
                AddText(L("見つかりません（値のメンバ変数・ローカル変数として作っている場合は「使っている関数」に出ます）"), opacity: 0.6);
            }

            foreach (var c in d.Creations)
            {
                var line = AddLine();
                if (c.Location is { } at)
                {
                    line.Inlines.Add(Link(Place(at), () => NavigateRequested?.Invoke(at)));
                }

                if (c.Container is { } container)
                {
                    line.Inlines.Add(new Run(Gap + container));
                }

                if (!string.IsNullOrEmpty(c.LineText))
                {
                    AddCode(c.LineText!, indent: 12);
                }
            }

            var functionCount = d.Users.Count;
            AddHeading(F($"使っている所 {d.UsageCount} か所{((functionCount > 0 ? F($"（{functionCount} か所の関数・クラス{(functionCount >= 30 ? L("、多い順に 30 まで") : "")}）") : ""))}"));
            if (d.Users.Count == 0)
            {
                AddText(L("このクラスの外からは使われていません（型として書いている所が見つかりません）"), opacity: 0.6);
            }

            foreach (var u in d.Users)
            {
                var line = AddLine();
                if (u.Location is { } at)
                {
                    line.Inlines.Add(Link(u.Container, () => NavigateRequested?.Invoke(at)));
                }
                else
                {
                    line.Inlines.Add(new Run(u.Container));
                }

                line.Inlines.Add(new Run($"{Gap}×{u.Count}"));
            }

            // ---- メンバ（図では件数を絞っているので、ここでは全部） ----
            fieldHeadingText = F($"メンバ変数 {d.Fields.Count}");
            AddMembers(fieldHeadingText, d.Fields, isField: true);
            AddMembers(F($"メンバ関数 {d.Methods.Count}"), d.Methods, isField: false);
            ShownClass = d.QualifiedName;

            if (d.Scope is { } scope)
            {
                AddText(scope, opacity: 0.6).Margin = new Thickness(0, 10, 0, 0);
            }
        }

        private static string Count(int count) => count == 0 ? "" : $" {count}";

        private static string Place(SourceLocation location) => $"{Path.GetFileName(location.FilePath)}:{location.Line}";

        private void AddLinks(string heading, List<ClassLink> links, string empty)
        {
            AddHeading(heading + Count(links.Count));
            if (links.Count == 0)
            {
                AddText(empty, opacity: 0.6);
                return;
            }

            foreach (var link in links)
            {
                var line = AddLine();
                if (link.Key is { } key)
                {
                    line.Inlines.Add(Link(link.Name, () => CenterRequested?.Invoke(key), L("このクラスを中心に描き直す")));
                }
                else
                {
                    line.Inlines.Add(new Run(link.Name));
                }

                if (!string.IsNullOrEmpty(link.Note))
                {
                    line.Inlines.Add(new Run(Gap + link.Note) { FontSize = 11 });
                }

                if (link.Location is { } at)
                {
                    line.Inlines.Add(new Run(Gap));
                    line.Inlines.Add(Link(Place(at), () => NavigateRequested?.Invoke(at)));
                }
            }
        }

        private void AddMembers(string heading, List<MemberLine> members, bool isField)
        {
            var headingBlock = AddHeading(heading);
            if (isField)
            {
                fieldHeading = headingBlock;
            }

            foreach (var member in members)
            {
                var code = AddCode(member.Text, indent: 0);

                // "- int hp_"、"+ static const float kMax"、"- int counts_[4]" の最後の名前。
                if (isField && System.Text.RegularExpressions.Regex.Match(member.Text, @"(\w+)\s*(\[[^\]]*\]\s*)*$") is { Success: true } name)
                {
                    fieldLines.Add(new FieldLine(name.Groups[1].Value, member.Text.Contains(" static "), code));
                }
                if (member.Location is { } at)
                {
                    code.Cursor = System.Windows.Input.Cursors.Hand;
                    code.ToolTip = F($"{Place(at)}（クリックでコードへ移動）");
                    code.MouseLeftButtonUp += (_, _) => NavigateRequested?.Invoke(at);
                }
            }
        }

        private TextBlock AddHeading(string text)
        {
            var heading = new TextBlock
            {
                Text = text,
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 10, 0, 2),
                TextWrapping = TextWrapping.Wrap,
            };
            panel.Children.Add(heading);
            return heading;
        }

        private TextBlock AddText(string text, double opacity = 1.0)
        {
            var block = new TextBlock { Text = text, Opacity = opacity, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 1) };
            panel.Children.Add(block);
            return block;
        }

        private TextBlock AddLine()
        {
            var block = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 1) };
            panel.Children.Add(block);
            return block;
        }

        private TextBlock AddCode(string text, double indent)
        {
            var block = new TextBlock
            {
                Text = text,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(indent, 0, 0, 2),
                Opacity = 0.9,
            };
            panel.Children.Add(block);
            return block;
        }

        private static Hyperlink Link(string text, Action onClick, string? tip = null)
        {
            var link = new Hyperlink(new Run(text)) { ToolTip = tip };
            link.SetResourceReference(TextElement.ForegroundProperty, VsBrushes.ControlLinkTextKey);
            link.Click += (_, _) => onClick();
            return link;
        }
    }
}
