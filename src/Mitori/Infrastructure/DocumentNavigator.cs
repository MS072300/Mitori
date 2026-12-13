using System;
using Mitori.Protocol;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.TextManager.Interop;

namespace Mitori.Infrastructure
{
    /// <summary>ファイルを開いて指定位置にカーソルを置く。一覧や図のダブルクリックで使う。</summary>
    internal static class DocumentNavigator
    {
        public static void Open(IServiceProvider serviceProvider, SourceLocation location)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            VsShellUtilities.OpenDocument(
                serviceProvider, location.FilePath, Guid.Empty,
                out _, out _, out _, out IVsTextView view);

            if (view is null)
            {
                return;
            }

            // VS の API は行・列とも 0 始まり。SourceLocation は 1 始まり。
            var line = Math.Max(0, location.Line - 1);
            var column = Math.Max(0, location.Column - 1);
            view.SetCaretPos(line, column);
            view.CenterLines(line, 1);
        }
    }
}
