using Mitori.Protocol.Symbols;
using static Mitori.Localization.Text;

namespace Mitori.Analysis
{
    /// <summary>参照の種類の表示名と、絞り込みの分類。</summary>
    internal static class ReferenceKindText
    {
        public static string Get(ReferenceKind kind) => kind switch
        {
            ReferenceKind.Declaration => L("宣言"),
            ReferenceKind.Definition => L("定義"),
            ReferenceKind.Read => L("読み取り"),
            ReferenceKind.Write => L("書き込み"),
            ReferenceKind.ReadWrite => L("読み書き"),
            ReferenceKind.Call => L("呼び出し"),
            ReferenceKind.AddressOf => L("アドレス取得"),
            ReferenceKind.TypeUsage => L("型として使用"),
            ReferenceKind.Override => L("継承"),
            _ => kind.ToString(),
        };

        /// <summary>
        /// 値が変わりうる参照か。書き込み・読み書きに加えて、アドレスや非 const 参照を渡した箇所も含める
        /// （そこから先で書き換えられうるため。「誰がこの変数を変えているか」を調べるときに見落とさないように）。
        /// </summary>
        public static bool IsModification(ReferenceKind kind) =>
            kind == ReferenceKind.Write || kind == ReferenceKind.ReadWrite || kind == ReferenceKind.AddressOf;
    }
}
