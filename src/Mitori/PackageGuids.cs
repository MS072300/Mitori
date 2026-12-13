using System;

namespace Mitori
{
    /// <summary>MitoriPackage.vsct の Symbols と同じ値にすること。</summary>
    internal static class PackageGuids
    {
        public const string PackageString = "c8a1ebc3-128a-49f7-896b-8fcc8adce3fd";
        public const string CommandSetString = "8425c583-536b-483b-8806-7fedf0ef65d1";
        public const string OutputPaneString = "a71824c5-86d6-42db-8b4f-3c57e47b74a1";
        public const string ToolWindowString = "04971067-bce5-4025-a38b-3166455cdb6d";

        public static readonly Guid CommandSet = new Guid(CommandSetString);
        public static readonly Guid OutputPane = new Guid(OutputPaneString);
    }

    internal static class PackageIds
    {
        public const int ShowMitoriToolWindow = 0x0100;
        public const int TrackSymbol = 0x0101;
        public const int ShowClassDiagram = 0x0102;
        public const int InspectClass = 0x0103;
        public const int ShowCallGraph = 0x0104;
        public const int ShowFlowchart = 0x0105;
        public const int ShowIncludeGraph = 0x0106;
    }
}
