using System.ComponentModel.Composition;
using XrmToolBox.Extensibility;
using XrmToolBox.Extensibility.Interfaces;

namespace XrmMcpBridge.Plugin
{
    [Export(typeof(IXrmToolBoxPlugin)),
    ExportMetadata("Name", "Claude MCP Bridge"),
    ExportMetadata("Description", "Lets Claude query your saved connections through a local, token-protected MCP server. Writes are off by default and guarded."),
    ExportMetadata("SmallImageBase64", PluginIcons.Small),
    ExportMetadata("BigImageBase64", PluginIcons.Big),
    ExportMetadata("BackgroundColor", "#1F6FC8"),
    ExportMetadata("PrimaryFontColor", "White"),
    ExportMetadata("SecondaryFontColor", "LightGray")]
    public class XrmMcpBridgePlugin : PluginBase, INoConnectionRequired
    {
        public override IXrmToolBoxPluginControl GetControl()
        {
            return new XrmMcpBridgeControl();
        }
    }
}
