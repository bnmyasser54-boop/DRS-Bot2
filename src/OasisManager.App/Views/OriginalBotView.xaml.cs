using System.Windows.Controls;
using System.Windows.Forms.Integration;

namespace OasisManager.App.Views;

public partial class OriginalBotView : UserControl
{
    public OriginalBotView()
    {
        InitializeComponent();
    }

    public WindowsFormsHost Host => BotHost;
}
