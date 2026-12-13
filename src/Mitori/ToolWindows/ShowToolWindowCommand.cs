using System;
using System.ComponentModel.Design;
using Microsoft.VisualStudio.Shell;
using Task = System.Threading.Tasks.Task;
using static Mitori.Localization.Text;

namespace Mitori.ToolWindows
{
    /// <summary>「表示 > その他のウィンドウ > Mitori」でツールウィンドウを開くコマンド。</summary>
    internal static class ShowToolWindowCommand
    {
        public static async Task InitializeAsync(MitoriPackage package)
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);

            if (await package.GetServiceAsync(typeof(IMenuCommandService)) is not OleMenuCommandService commandService)
            {
                return;
            }

            var id = new CommandID(PackageGuids.CommandSet, PackageIds.ShowMitoriToolWindow);
            commandService.AddCommand(new MenuCommand((_, _) => Execute(package), id));
        }

        private static void Execute(MitoriPackage package)
        {
            package.JoinableTaskFactory.RunAsync(async () =>
            {
                var window = await package.ShowToolWindowAsync(typeof(MitoriToolWindow), 0, create: true, package.DisposalToken);
                if (window?.Frame is null)
                {
                    throw new NotSupportedException(L("Mitori のツールウィンドウを作れませんでした。"));
                }
            }).FileAndForget("Mitori/ShowToolWindow");
        }
    }
}
