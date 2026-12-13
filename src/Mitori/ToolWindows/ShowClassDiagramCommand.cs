using System.ComponentModel.Design;
using Microsoft.VisualStudio.Shell;
using Task = System.Threading.Tasks.Task;

namespace Mitori.ToolWindows
{
    /// <summary>エディタの右クリック「Mitori: クラス図を表示」。ツールウィンドウを開いて、カーソル位置のクラス図を出す。</summary>
    internal static class ShowClassDiagramCommand
    {
        public static async Task InitializeAsync(MitoriPackage package)
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);

            if (await package.GetServiceAsync(typeof(IMenuCommandService)) is not OleMenuCommandService commandService)
            {
                return;
            }

            var id = new CommandID(PackageGuids.CommandSet, PackageIds.ShowClassDiagram);
            commandService.AddCommand(new MenuCommand((_, _) => Execute(package), id));
        }

        private static void Execute(MitoriPackage package)
        {
            package.JoinableTaskFactory.RunAsync(async () =>
            {
                var window = await package.ShowToolWindowAsync(typeof(MitoriToolWindow), 0, create: true, package.DisposalToken);
                await package.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);

                if (window?.Content is MitoriToolWindowControl control)
                {
                    await control.ShowClassDiagramAsync();
                }
            }).FileAndForget("Mitori/ShowClassDiagram");
        }
    }
}
