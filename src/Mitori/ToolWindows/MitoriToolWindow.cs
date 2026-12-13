using System.Runtime.InteropServices;
using Microsoft.VisualStudio.Shell;

namespace Mitori.ToolWindows
{
    [Guid(PackageGuids.ToolWindowString)]
    public sealed class MitoriToolWindow : ToolWindowPane
    {
        /// <param name="package">MitoriPackage.InitializeToolWindowAsync が返したもの。</param>
        public MitoriToolWindow(MitoriPackage package) : base(null)
        {
            Caption = "Mitori";
            Content = new MitoriToolWindowControl(package);
        }
    }
}
