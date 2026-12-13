using System.Collections.Generic;

namespace Mitori.Protocol.Numbers
{
    /// <summary>「行列」タブの「NaN の出どころ」: NaN になった変数に値を入れている所と、そこで NaN を作りうる計算を探す。</summary>
    public sealed class NanSourceRequest
    {
        /// <summary>止まっている所（ファイルと行）。</summary>
        public SourceLocation? Location { get; set; }

        /// <summary>止まっている関数（"Player::Update" など。デバッガの表示のまま）。</summary>
        public string FunctionName { get; set; } = "";

        /// <summary>NaN になった式（"this->worldMatrix_"・"wvp"・"transform_.translation" など）。</summary>
        public string Expression { get; set; } = "";
    }

    public sealed class NanSourceRow
    {
        /// <summary>"write"（値を入れている所）・"risk"（そこから呼ぶ関数の中の、NaN を作りうる計算）。</summary>
        public string Kind { get; set; } = "";

        public string FunctionName { get; set; } = "";
        public SourceLocation? Location { get; set; }
        public string Text { get; set; } = "";

        /// <summary>NaN を作りうる計算の説明（無ければ空）。</summary>
        public string Risk { get; set; } = "";
    }

    public sealed class NanSourceResult
    {
        public bool Succeeded { get; set; }
        public string? Message { get; set; }

        /// <summary>探した変数（"worldMatrix_（Player のメンバ）" など）。</summary>
        public string Target { get; set; } = "";

        public List<NanSourceRow> Rows { get; set; } = new List<NanSourceRow>();
    }
}
