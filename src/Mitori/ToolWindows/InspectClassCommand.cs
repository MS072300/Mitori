using System.ComponentModel.Design;
using Microsoft.VisualStudio.Shell;
using static Mitori.Localization.Text;
using Task = System.Threading.Tasks.Task;

namespace Mitori.ToolWindows
{
    /// <summary>エディタの右クリック「Mitori: 仮想関数とメモリ配置を表示」。ツールウィンドウを開いて、カーソル位置のクラスを調べる。</summary>
    internal static class InspectClassCommand
    {
        public static async Task InitializeAsync(MitoriPackage package)
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);

            if (await package.GetServiceAsync(typeof(IMenuCommandService)) is not OleMenuCommandService commandService)
            {
                return;
            }

            var id = new CommandID(PackageGuids.CommandSet, PackageIds.InspectClass);
            // メニューの文字は vsct の日本語を鍵にして、選んだ言葉にする（vsct 側に TextChanges）。
            commandService.AddCommand(new OleMenuCommand((_, _) => Execute(package), id) { Text = L("Mitori: 仮想関数とメモリ配置を表示") });
        }

        private static void Execute(MitoriPackage package)
        {
            package.JoinableTaskFactory.RunAsync(async () =>
            {
                var window = await package.ShowToolWindowAsync(typeof(MitoriToolWindow), 0, create: true, package.DisposalToken);
                await package.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);

                if (window?.Content is MitoriToolWindowControl control)
                {
                    await control.InspectClassAsync();
                }
            }).FileAndForget("Mitori/InspectClassCommand");
        }
    }
}
