using System.Collections.Generic;

namespace Mitori.Protocol.Graphs
{
    /// <summary>「変更の図」: git の差分で変えた関数と、それを呼ぶ関数・それが呼ぶ関数を、呼び出しグラフにする。</summary>
    public sealed class ChangeGraphRequest
    {
        /// <summary>.sln のパス（git のリポジトリを探す起点）。</summary>
        public string SolutionFile { get; set; } = "";

        /// <summary>比べる相手。"HEAD" ならコミットしていない変更（add 済み・新しいファイルも）、"HEAD~1" なら直前のコミットから。</summary>
        public string Base { get; set; } = "HEAD";

        /// <summary>変えた関数のまわりを、呼ぶ側・呼ばれる側それぞれ何段まで出すか（0 なら変えた関数だけ）。</summary>
        public int Depth { get; set; } = 1;
    }

    public sealed class ChangeGraphResult
    {
        public bool Succeeded { get; set; }
        public string? Message { get; set; }
        public Graph? Graph { get; set; }

        /// <summary>変えた関数（"Player::Update（Player.cpp:120）  +5 行" など）。</summary>
        public List<string> ChangedFunctions { get; set; } = new List<string>();

        /// <summary>関数の外の変更（"Player.h  3 か所（12, 40, 41 行）" など）。</summary>
        public List<string> OutsideFunctions { get; set; } = new List<string>();

        public double ElapsedMilliseconds { get; set; }
    }
}
