using System.ComponentModel.Design;
using Microsoft.VisualStudio.Shell;
using Task = System.Threading.Tasks.Task;

namespace Mitori.ToolWindows
{
    /// <summary>エディタの右クリック「Mitori: カーソル位置を追跡」。ツールウィンドウを開いて追跡を始める。</summary>
    internal static class TrackSymbolCommand
    {
        public static async Task InitializeAsync(MitoriPackage package)
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);

            if (await package.GetServiceAsync(typeof(IMenuCommandService)) is not OleMenuCommandService commandService)
            {
                return;
            }

            var id = new CommandID(PackageGuids.CommandSet, PackageIds.TrackSymbol);
            commandService.AddCommand(new MenuCommand((_, _) => Execute(package), id));
        }

        private static void Execute(MitoriPackage package)
        {
            package.JoinableTaskFactory.RunAsync(async () =>
            {
                // ツールウィンドウを開いてもエディタの「アクティブなドキュメント」は変わらないので、
                // 開いた後でカーソル位置を読んでよい。
                var window = await package.ShowToolWindowAsync(typeof(MitoriToolWindow), 0, create: true, package.DisposalToken);
                await package.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);

                if (window?.Content is MitoriToolWindowControl control)
                {
                    await control.TrackAsync();
                }
            }).FileAndForget("Mitori/TrackSymbol");
        }
    }
}
