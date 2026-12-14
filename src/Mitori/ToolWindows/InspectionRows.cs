using System.IO;
using Mitori.Protocol;
using Mitori.Protocol.Classes;
using static Mitori.Localization.Text;

namespace Mitori.ToolWindows
{
    /// <summary>
    /// 「仮想関数・配置」タブの仮想関数の一覧の 1 行。
    /// 仮想関数 1 つの行の下に、その関数を上書きしている派生クラスの行（IsOverrider）が続く。
    /// </summary>
    internal sealed class VirtualRow
    {
        private VirtualRow(string name, string state, string implementedIn, string introducedIn, string signature, SourceLocation? location)
        {
            Name = name;
            State = state;
            ImplementedIn = implementedIn;
            IntroducedIn = introducedIn;
            Signature = signature;
            Location = location;
        }

        public string Name { get; }

        /// <summary>このクラスでの扱い（上書き・受け継ぐ・追加 など）。</summary>
        public string State { get; }

        public string ImplementedIn { get; }
        public string IntroducedIn { get; }

        /// <summary>マウスを乗せると出る、書いてあるとおりの宣言。</summary>
        public string Signature { get; }

        public SourceLocation? Location { get; }

        /// <summary>枠の識別子。カーソルのあった関数の行を選ぶのに使う。派生クラスの行は null。</summary>
        public string? Slot { get; private set; }

        /// <summary>このクラスで書いている（追加・上書き）。太字にする。</summary>
        public bool IsOwn { get; private set; }

        /// <summary>基底の実装をそのまま使っている。薄くする。</summary>
        public bool IsInherited { get; private set; }

        /// <summary>派生クラスで上書きしている行。</summary>
        public bool IsOverrider { get; private set; }

        /// <summary>直したほうがよいかもしれない（override の書き忘れ、純粋仮想が実装されていない）。</summary>
        public bool HasProblem { get; private set; }

        public static VirtualRow From(VirtualFunctionInfo info)
        {
            var row = new VirtualRow(info.Name, StateText(info), info.ImplementedIn, info.IntroducedIn, info.Signature, info.Location)
            {
                Slot = info.Slot,
                IsOwn = info.State is VirtualFunctionState.Introduced or VirtualFunctionState.Overridden,
                IsInherited = info.State is VirtualFunctionState.Inherited,
                HasProblem = info.MissingOverrideKeyword || (info.IsPure && info.State == VirtualFunctionState.Inherited),
            };
            return row;
        }

        public static VirtualRow Overrider(OverriderInfo info, string functionName) =>
            new VirtualRow("　└ " + info.ClassName, L("派生クラスで上書き"), info.ClassName, "", F($"{info.ClassName} の {functionName}"), info.Location)
            {
                IsOverrider = true,
            };

        private static string StateText(VirtualFunctionInfo info)
        {
            switch (info.State)
            {
                case VirtualFunctionState.Introduced:
                    return info.IsPure ? L("追加（純粋仮想 = 0）") : L("追加（virtual）");

                case VirtualFunctionState.Overridden:
                    var text = L("上書き");
                    if (info.IsPure)
                    {
                        text += L("（= 0 にし直し）");
                    }

                    if (info.IsFinal)
                    {
                        text += Paren("final");
                    }

                    if (info.MissingOverrideKeyword)
                    {
                        text += L("（override の書き忘れ）");
                    }

                    return text;

                case VirtualFunctionState.ImplicitlyOverridden:
                    return L("上書き（コンパイラが作る）");

                default:
                    return info.IsPure ? L("未実装（純粋仮想のまま）") : L("受け継ぐ");
            }
        }
    }

    /// <summary>「仮想関数・配置」タブのメモリ配置の一覧の 1 行。</summary>
    internal sealed class LayoutRow
    {
        public LayoutRow(LayoutEntry entry)
        {
            Entry = entry;
        }

        public LayoutEntry Entry { get; }

        public string Offset => Entry.BitOffset is { } bit && bit > 0 ? F($"{Entry.Offset} の {bit} ビット目") : Entry.Offset.ToString();

        public string Size => Entry.BitWidth is { } width ? F($"{width} ビット") : Entry.Size.ToString();

        /// <summary>入れ子（基底クラスの中身）は字下げする。</summary>
        public string Name => new string('　', Entry.Depth) + Entry.Name;

        public string TypeName => Entry.TypeName;

        public string Kind => Entry.Kind switch
        {
            LayoutEntryKind.Base => L("基底クラス"),
            LayoutEntryKind.VirtualBase => L("仮想基底クラス"),
            LayoutEntryKind.Field => L("メンバ変数"),
            LayoutEntryKind.BitField => L("ビットフィールド"),
            LayoutEntryKind.AnonymousRecord => L("名前のない入れ子"),
            LayoutEntryKind.VfPtr => L("隠れたポインタ"),
            LayoutEntryKind.VbPtr => L("隠れたポインタ"),
            LayoutEntryKind.Padding => L("隙間"),
            _ => Entry.Kind.ToString(),
        };

        public bool IsPadding => Entry.Kind == LayoutEntryKind.Padding;
        public bool IsHidden => Entry.Kind is LayoutEntryKind.VfPtr or LayoutEntryKind.VbPtr;
        public bool IsContainer => Entry.IsContainer;

        public SourceLocation? Location => Entry.Location;

        public string Tip => F($"{Entry.Offset}〜{Entry.Offset + System.Math.Max(1, Entry.Size) - 1} バイト目（{Entry.Size} バイト、境界 {Entry.Alignment}）{((Location is null ? "" : $"\n{Path.GetFileName(Location.FilePath)}({Location.Line})"))}");
    }
}
