using System.ComponentModel.Composition;
using XrmToolBox.Extensibility;
using XrmToolBox.Extensibility.Interfaces;

namespace DataverseMcpMultiplexer.Plugin
{
    [Export(typeof(IXrmToolBoxPlugin)),
    ExportMetadata("Name", "Dataverse MCP Multiplexer"),
    ExportMetadata("Description", "A local, token-protected MCP gateway to your saved XrmToolBox connections, for any MCP client. Read-only by default; writes need per-connection opt-in and approval."),
    ExportMetadata("SmallImageBase64", PluginIcons.Small),
    ExportMetadata("BigImageBase64", PluginIcons.Big),
    ExportMetadata("BackgroundColor", "#7A2E1C"),
    ExportMetadata("PrimaryFontColor", "White"),
    ExportMetadata("SecondaryFontColor", "LightGray")]
    public class DataverseMcpMultiplexerPlugin : PluginBase, INoConnectionRequired
    {
        public override IXrmToolBoxPluginControl GetControl()
        {
            return new DataverseMcpMultiplexerControl();
        }
    }
}
