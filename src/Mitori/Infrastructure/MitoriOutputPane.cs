using System;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Task = System.Threading.Tasks.Task;
using static Mitori.Localization.Text;

namespace Mitori.Infrastructure
{
    /// <summary>出力ウィンドウの「Mitori」ペイン。どのスレッドから書いてもよい。</summary>
    internal sealed class MitoriOutputPane
    {
        private readonly IVsOutputWindowPane pane;

        private MitoriOutputPane(IVsOutputWindowPane pane)
        {
            this.pane = pane;
        }

        public static async System.Threading.Tasks.Task<MitoriOutputPane> CreateAsync(AsyncPackage package)
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);

            var outputWindow = await package.GetServiceAsync(typeof(SVsOutputWindow)) as IVsOutputWindow
                ?? throw new InvalidOperationException(L("出力ウィンドウを取得できませんでした。"));
            var guid = PackageGuids.OutputPane;
            ErrorHandler.ThrowOnFailure(outputWindow.CreatePane(ref guid, "Mitori", fInitVisible: 1, fClearWithSolution: 0));
            ErrorHandler.ThrowOnFailure(outputWindow.GetPane(ref guid, out var pane));
            return new MitoriOutputPane(pane);
        }

        public void WriteLine(string message)
        {
            // OutputStringThreadSafe は名前のとおりどのスレッドからでも呼べる。
#pragma warning disable VSTHRD010
            pane.OutputStringThreadSafe(message + Environment.NewLine);
#pragma warning restore VSTHRD010
        }

        public async Task ActivateAsync(AsyncPackage package)
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            pane.Activate();
        }
    }
}
