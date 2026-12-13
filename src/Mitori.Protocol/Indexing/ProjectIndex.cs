using System.Collections.Generic;

namespace Mitori.Protocol.Indexing
{
    /// <summary>索引に入れる .cpp 1 つと、そのコンパイル設定。</summary>
    public sealed class IndexFile
    {
        public string FilePath { get; set; } = "";
        public CompileArguments Arguments { get; set; } = new CompileArguments();
    }

    /// <summary>
    /// プロジェクト全体の索引を作る（更新する）依頼。Files はソリューションの .cpp すべてで、毎回まるごと送る。
    /// 解析サーバーは、前回から変わったファイル（本体か #include しているヘッダが更新された、設定が変わった、新しく増えた）だけを解析し直す。
    /// </summary>
    public sealed class ProjectIndexRequest
    {
        /// <summary>.sln のパス。索引をディスクに保存するときの名前に使う（ソリューションごとに別の保存先）。</summary>
        public string SolutionPath { get; set; } = "";

        public List<IndexFile> Files { get; set; } = new List<IndexFile>();
    }

    public sealed class IndexStatus
    {
        /// <summary>索引に入れる .cpp の数（0 なら、まだ一覧を受け取っていない）。</summary>
        public int TotalFiles { get; set; }

        /// <summary>最新の状態で索引に入っている .cpp の数。</summary>
        public int IndexedFiles { get; set; }

        /// <summary>解析できなかった .cpp の数（libclang が構文木を作れなかった）。</summary>
        public int FailedFiles { get; set; }

        /// <summary>今解析している .cpp。</summary>
        public string? CurrentFile { get; set; }

        public bool IsRunning { get; set; }

        /// <summary>VS から止められている（デバッグ中など）。</summary>
        public bool IsPaused { get; set; }

        public int ClassCount { get; set; }
        public int ReferenceCount { get; set; }
    }
}
