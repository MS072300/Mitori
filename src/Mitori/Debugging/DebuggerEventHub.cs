using System;
using EnvDTE;
using EnvDTE80;
using EnvDTE90a;
using Mitori.Protocol;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using static Mitori.Localization.Text;

namespace Mitori.Debugging
{
    public sealed class DebuggerBreakEventArgs : EventArgs
    {
        public DebuggerBreakEventArgs(string reason, SourceLocation? location, string? functionName)
        {
            Reason = reason;
            Location = location;
            FunctionName = functionName;
        }

        /// <summary>止まった理由（ブレークポイント、ステップ実行、例外など）。</summary>
        public string Reason { get; }

        /// <summary>止まった場所。ソースの無いところ（外部 DLL の中など）では null。</summary>
        public SourceLocation? Location { get; }

        public string? FunctionName { get; }
    }

    /// <summary>
    /// デバッガのイベントを 1 か所に集める。段階 0 で決めておく設計の 3 つ目。
    /// </summary>
    /// <remarks>
    /// 値の履歴・条件チェック・フローチャート上の実行位置表示は、どれも「止まったら何かする」機能。
    /// それぞれが個別に VS のイベントを購読すると、止まるたびに同じ値を何度も評価することになるので、
    /// ここで 1 回受け取って配る。
    /// イベントはすべて UI スレッドで発生する。購読側で重い処理をするときは裏のスレッドに逃がすこと。
    /// </remarks>
    internal sealed class DebuggerEventHub : IDisposable
    {
        private readonly DTE2 dte;

        // DTE のイベントオブジェクトは、参照を持っていないとガベージコレクションで消え、イベントが届かなくなる。
        private readonly DebuggerEvents events;

        private DebuggerEventHub(DTE2 dte)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            this.dte = dte;
            events = dte.Events.DebuggerEvents;
            events.OnEnterBreakMode += OnEnterBreakMode;
            events.OnEnterRunMode += OnEnterRunMode;
            events.OnEnterDesignMode += OnEnterDesignMode;
        }

        /// <summary>ブレークポイントやステップ実行で止まった。</summary>
        public event EventHandler<DebuggerBreakEventArgs>? BreakEntered;

        /// <summary>実行を再開した。</summary>
        public event EventHandler? Resumed;

        /// <summary>デバッグを終了した。</summary>
        public event EventHandler? DebuggingEnded;

        /// <summary>最後に止まったときの情報。実行を再開・デバッグを終了したら null。</summary>
        public DebuggerBreakEventArgs? LastBreak { get; private set; }

        /// <summary>ブレークポイントの操作など、イベント以外でデバッガを使う部品向け。</summary>
        public DTE2 Dte => dte;

        public bool IsInBreakMode
        {
            get
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                return dte.Debugger.CurrentMode == dbgDebugMode.dbgBreakMode;
            }
        }

        public static async System.Threading.Tasks.Task<DebuggerEventHub> CreateAsync(AsyncPackage package)
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            var dte = await package.GetServiceAsync(typeof(SDTE)) as DTE2
                ?? throw new InvalidOperationException(L("DTE を取得できませんでした。"));
            return new DebuggerEventHub(dte);
        }

        /// <summary>
        /// 止まっている間に式を評価する（ウォッチウィンドウと同じ）。止まっていないとき・評価できないときは null。
        /// </summary>
        public string? TryEvaluate(string expression)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!IsInBreakMode)
            {
                return null;
            }

            var result = dte.Debugger.GetExpression(expression, UseAutoExpandRules: false, Timeout: 1000);
            return result.IsValidValue ? result.Value : null;
        }

        public void Dispose()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            events.OnEnterBreakMode -= OnEnterBreakMode;
            events.OnEnterRunMode -= OnEnterRunMode;
            events.OnEnterDesignMode -= OnEnterDesignMode;
        }

        private void OnEnterBreakMode(dbgEventReason reason, ref dbgExecutionAction executionAction)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            SourceLocation? location = null;
            string? functionName = null;

            if (dte.Debugger.CurrentStackFrame is StackFrame2 frame)
            {
                functionName = frame.FunctionName;
                if (!string.IsNullOrEmpty(frame.FileName))
                {
                    location = new SourceLocation { FilePath = frame.FileName, Line = (int)frame.LineNumber, Column = 1 };
                }
            }

            LastBreak = new DebuggerBreakEventArgs(ToText(reason), location, functionName);
            BreakEntered?.Invoke(this, LastBreak);
        }

        private void OnEnterRunMode(dbgEventReason reason)
        {
            LastBreak = null;
            Resumed?.Invoke(this, EventArgs.Empty);
        }

        private void OnEnterDesignMode(dbgEventReason reason)
        {
            LastBreak = null;
            DebuggingEnded?.Invoke(this, EventArgs.Empty);
        }

        private static string ToText(dbgEventReason reason) => reason switch
        {
            dbgEventReason.dbgEventReasonBreakpoint => L("ブレークポイント"),
            dbgEventReason.dbgEventReasonStep => L("ステップ"),
            dbgEventReason.dbgEventReasonExceptionThrown => L("例外"),
            dbgEventReason.dbgEventReasonExceptionNotHandled => L("未処理の例外"),
            dbgEventReason.dbgEventReasonUserBreak => L("一時停止"),
            _ => reason.ToString(),
        };
    }
}
