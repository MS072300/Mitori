using System;
using System.Collections.Generic;
using System.Linq;
using EnvDTE;
using EnvDTE80;
using Mitori.Protocol;
using Microsoft.VisualStudio.Shell;

namespace Mitori.Debugging
{
    /// <summary>ある停止のときの、1 つのオブジェクト（*this）のメンバの値。</summary>
    internal sealed class ObjectSnapshot
    {
        public ObjectSnapshot(string className, string address, int stopNumber, string? function, SourceLocation? location, List<SnapshotValue> values, bool truncated)
        {
            ClassName = className;
            Address = address;
            StopNumber = stopNumber;
            Function = function;
            Location = location;
            Values = values;
            Truncated = truncated;
        }

        public string ClassName { get; }

        /// <summary>this の値（オブジェクトのアドレス）。同じオブジェクトの前回と比べるのに使う。</summary>
        public string Address { get; }

        /// <summary>デバッグを始めてから何回目の停止か。</summary>
        public int StopNumber { get; }

        public string? Function { get; }
        public SourceLocation? Location { get; }
        public List<SnapshotValue> Values { get; }

        /// <summary>上限で読み切れなかったメンバがある。</summary>
        public bool Truncated { get; }
    }

    internal sealed class SnapshotValue
    {
        public SnapshotValue(string path, string type, string value)
        {
            Path = path;
            Type = type;
            Value = value;
        }

        /// <summary>"hp_"、"transform_.translation.x"、"enemies_[2]"。</summary>
        public string Path { get; }
        public string Type { get; }
        public string Value { get; }
    }

    /// <summary>
    /// 止まった関数の *this のメンバを、ウォッチウィンドウと同じしくみ（EnvDTE の式の木）で読む。
    /// </summary>
    /// <remarks>
    /// 1 つ読むごとに VS のデバッガとやり取りするので、数と深さに上限を付ける（止まったときだけ・オンにしたときだけ読む）。
    /// ポインタの先はたどらない（ほかのオブジェクトをたどり始めると終わらないため。ポインタの値＝どれを指しているかは比べる）。
    /// </remarks>
    internal static class ObjectSnapshotReader
    {
        public const int MaxValues = 400;
        private const int MaxDepth = 4;
        private const int MaxChildren = 32;

        public static ObjectSnapshot? Read(DTE2 dte, DebuggerBreakEventArgs stop, int stopNumber)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Expression thisPointer;
            Expression self;
            try
            {
                thisPointer = dte.Debugger.GetExpression("this", UseAutoExpandRules: false, Timeout: 1000);
                if (!thisPointer.IsValidValue)
                {
                    return null;
                }

                self = dte.Debugger.GetExpression("*this", UseAutoExpandRules: false, Timeout: 2000);
                if (!self.IsValidValue)
                {
                    return null;
                }
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                return null;
            }

            var values = new List<SnapshotValue>();
            var truncated = false;
            Walk(self, "", 0, values, ref truncated);

            // "0x000000c3e4bff6a0 {hp_=100 ...}" → アドレスだけ。
            var address = thisPointer.Value.Split(' ')[0];
            var className = self.Type.Replace("class ", "").Replace("struct ", "").Trim();
            return new ObjectSnapshot(className, address, stopNumber, stop.FunctionName, stop.Location, values, truncated);
        }

        private static void Walk(Expression expression, string prefix, int depth, List<SnapshotValue> values, ref bool truncated)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Expressions members;
            try
            {
                members = expression.DataMembers;
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                return;
            }

            var index = 0;
            foreach (Expression member in members)
            {
                if (values.Count >= MaxValues)
                {
                    truncated = true;
                    return;
                }

                if (index++ >= MaxChildren)
                {
                    truncated = true;
                    break;
                }

                string name, type, value;
                int count;
                try
                {
                    name = member.Name;
                    type = member.Type;
                    value = member.Value;
                    count = member.DataMembers.Count;
                }
                catch (System.Runtime.InteropServices.COMException)
                {
                    continue;
                }

                // VS の表示用の子（[Raw View] など）・アロケータは比べない。
                if (name.StartsWith("[Raw", StringComparison.Ordinal) || name is "[allocator]" or "[comparator]" or "[hash_function]" or "[key_eq]")
                {
                    continue;
                }

                // 基底クラスは名前が型の名前になる。中身はそのまま自分のメンバとして並べる。
                var isBase = name == type || type.EndsWith(" " + name, StringComparison.Ordinal) || type == "class " + name || type == "struct " + name;
                var path = isBase ? prefix : prefix.Length == 0 ? name : name.StartsWith("[", StringComparison.Ordinal) ? prefix + name : prefix + "." + name;

                var isPointer = type.EndsWith("*", StringComparison.Ordinal) || type.Contains("* const");
                if (count > 0 && !isPointer && depth < MaxDepth)
                {
                    Walk(member, path, depth + 1, values, ref truncated);
                }
                else
                {
                    values.Add(new SnapshotValue(path.Length == 0 ? name : path, type, Shorten(value)));
                }
            }
        }

        private static string Shorten(string value) => value.Length <= 120 ? value : value.Substring(0, 119) + "…";
    }

    /// <summary>止まるたびのスナップショットを、オブジェクト（クラス + アドレス）ごとに 1 つ前まで覚えておく。</summary>
    internal sealed class ObjectSnapshotStore
    {
        private const int MaxObjects = 64;
        private readonly Dictionary<string, ObjectSnapshot> last = new Dictionary<string, ObjectSnapshot>(StringComparer.Ordinal);
        private readonly LinkedList<string> order = new LinkedList<string>();

        /// <summary>同じオブジェクトの前回のスナップショットを返し、今回のものに置き換える。</summary>
        public ObjectSnapshot? Swap(ObjectSnapshot current)
        {
            var key = current.ClassName + "@" + current.Address;
            last.TryGetValue(key, out var previous);
            last[key] = current;
            order.Remove(key);
            order.AddFirst(key);
            while (order.Count > MaxObjects)
            {
                last.Remove(order.Last!.Value);
                order.RemoveLast();
            }

            return previous;
        }

        /// <summary>同じクラスのほかのオブジェクト（前に止まったときの別のインスタンス）。</summary>
        public IEnumerable<ObjectSnapshot> OthersOf(ObjectSnapshot current) =>
            last.Values.Where(s => s.ClassName == current.ClassName && s.Address != current.Address);

        public void Clear()
        {
            last.Clear();
            order.Clear();
        }
    }
}
